// VtsClient.cs — WebSocket-клиент VTube Studio API (C# 5, ClientWebSocket из System.dll).
//
// ПРОТОКОЛ ПОДТВЕРЖДЁН ЖИВЬЁМ 16.12.2026 (агент vts-protocol) + декомпиляцией
// метаданных Assembly-CSharp.dll (имена полей wire = имена полей C#, без атрибутов).
//
// Конверт (APIBaseMessage<T>): поля apiName, apiVersion, timestamp, messageType,
// requestID, data. Поля запроса ТОЛЬКО внутри "data" (корневые игнорируются);
// "data" может отсутствовать, если у запроса нет полей. ИМЯ ТИПА ЗАПРОСА — в
// корневом "messageType" (НЕ "APIRequest").
//
//   Запрос:  {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0",
//             "messageType":"<ИМЯ_ТИПА>_Request","requestID":"<непустая_уникальная_строка>"
//             [,"data":{<поля>}}]}
//   Ответ:   {...,"messageType":"<ИМЯ_ТИПА>_Response","requestID":"<эхо>","data":{...}}
//   Ошибка:  messageType "APIError", data: {errorID, message}
//
// Аутентификация (гейт ПЕРВЫЙ; без auth разрешены только APIStateRequest,
// AuthenticationTokenRequest, AuthenticationRequest):
//   AuthenticationTokenRequest data: {pluginName, pluginDeveloper, pluginIcon}
//     -> VTS ПОКАЗЫВАЕТ ОКНО ПОДТВЕРЖДЕНИЯ -> AuthenticationTokenResponse
//     data: {authenticationToken}; токен сохраняется в файлах *.vtsauth.
//   AuthenticationRequest data: {pluginName, pluginDeveloper, authenticationToken}
//     -> AuthenticationResponse data: {authenticated, reason}.
//
// Установка параметров:
//   InjectParameterDataRequest data: {faceFound, parameterValues:[{id, value, weight}],
//     mode:"set"|"add"} (элемент массива — вложенный класс ParameterValue).
//
// Идентичность этого клиента (НЕ МЕНЯТЬ — иначе ВТОРОЕ окно подтверждения и
// отдельный токен; согласовано с runner'ом vts-protocol):
//   pluginName = "KinectVTuber", pluginDeveloper = "KinectVTuber Project".
//
// Токен-персистентность (проверено live 03:28): сохранённый токен ВАЛИДЕН МЕЖДУ
// WS-сессиями — AuthenticationRequest со старым токеном в новой сессии даёт
// authenticated:true БЕЗ popup. Popup только на AuthenticationTokenRequest (он
// инвалидирует старый токен). Токен хранит оркестратор (vts-token.txt рядом с exe);
// файл *.vtsauth на диске VTS зашифрован — не парсить.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KinectVTuber.Vts
{
    public class VtsClient : IDisposable
    {
        // ============ константы протокола (проверено live + декомпиляция, 16.12.2026) ============
        public const string FApiName = "apiName";
        public const string FApiVersion = "apiVersion";
        public const string FMessageType = "messageType";
        public const string FRequestID = "requestID";   // любая непустая строка; "" -> errorID 5
        public const string FData = "data";             // поля запроса/ответа; может отсутствовать
        public const string FTimestamp = "timestamp";
        public const string ApiNameValue = "VTubeStudioPublicAPI";
        public const string ApiVersionValue = "1.0";
        public const string MessageTypeError = "APIError";

        // Типы запросов (значение messageType). Полный список — в docs\VTS_PROTOCOL.md.
        public const string TState = "APIStateRequest";
        public const string TAuthToken = "AuthenticationTokenRequest";  // шаг 1: окно подтверждения
        public const string TAuth = "AuthenticationRequest";            // шаг 2: вход с токеном
        public const string TInjectParameters = "InjectParameterDataRequest"; // установка параметров
        public const string TInputParameterList = "InputParameterListRequest";
        public const string TLive2DParameterList = "Live2DParameterListRequest";
        public const string TCurrentModel = "CurrentModelRequest";
        public const string TAvailableModels = "AvailableModelsRequest";
        public const string TModelLoad = "ModelLoadRequest";
        public const string TFaceFound = "FaceFoundRequest";
        public const string TExpressionActivation = "ExpressionActivationRequest";
        public const string THotkeyTrigger = "HotkeyTriggerRequest";   // триггер хоткея модели по имени/ID
        public const string TPermission = "PermissionRequest";

        // Идентичность клиента (согласовано с vts-protocol; менять нельзя — второе окно):
        public const string DefaultPluginName = "KinectVTuber";
        public const string DefaultPluginDeveloper = "KinectVTuber Project";

        // Поля аутентификации (внутри data) — ТОЧНЫЕ имена из метаданных:
        public const string FPluginName = "pluginName";
        public const string FPluginDeveloper = "pluginDeveloper";  // НЕ developerName!
        public const string FPluginIcon = "pluginIcon";            // НЕ iconFile; "" валиден
        public const string FAuthenticationToken = "authenticationToken"; // НЕ authToken
        public const string FAuthenticated = "authenticated";
        public const string FReason = "reason";

        // Поля InjectParameterDataRequest (data) — ТОЧНЫЕ имена из метаданных:
        public const string FFaceFound = "faceFound";
        public const string FParameterValues = "parameterValues";
        public const string FValueId = "id";        // НЕ parameterID!
        public const string FValueValue = "value";
        public const string FValueWeight = "weight";
        public const string FMode = "mode";         // "set" | "add"
        public const string ModeSet = "set";
        public const string ModeAdd = "add";

        // Тело ошибки:
        public const string FMessage = "message";
        public const string FErrorID = "errorID";

        // ErrorID (enum из бинарника; опечатка RequestRequiresAuthetication — в оригинале):
        public const int ErrorInternalServerError = 0;
        public const int ErrorAPIAccessDeactivated = 1;
        public const int ErrorJSONInvalid = 2;
        public const int ErrorAPINameInvalid = 3;
        public const int ErrorAPIVersionInvalid = 4;
        public const int ErrorRequestIDInvalid = 5;
        public const int ErrorRequestTypeMissingOrEmpty = 6;
        public const int ErrorRequestTypeUnknown = 7;
        public const int ErrorRequestRequiresAuthentication = 8;   // оригинал: RequestRequiresAuthetication
        public const int ErrorRequestRequiresPermission = 9;
        public const int ErrorTokenRequestDenied = 50;
        public const int ErrorTokenRequestCurrentlyOngoing = 51;
        public const int ErrorTokenRequestPluginNameInvalid = 52;
        public const int ErrorTokenRequestDeveloperNameInvalid = 53;
        public const int ErrorTokenRequestPluginIconInvalid = 54;
        public const int ErrorAuthTokenMissing = 100;
        public const int ErrorAuthPluginNameMissing = 101;
        public const int ErrorAuthPluginDeveloperMissing = 102;
        public const int ErrorInjectDataNoDataProvided = 450;
        public const int ErrorInjectDataValueInvalid = 451;
        public const int ErrorInjectDataWeightInvalid = 452;
        public const int ErrorInjectDataParamNameNotFound = 453;
        public const int ErrorInjectDataModeUnknown = 455;
        public const int ErrorParamValueNotFound = 500;
        // ===============================================================================

        public const int DefaultTimeoutMs = 3000;
        // Окно подтверждения может ждать долго (эталон-runner ждёт 180 c):
        public const int TokenRequestTimeoutMs = 180000;
        public const int MaxReconnectAttempts = 10;     // лимит авто-реконнекта
        public const int ReconnectBackoffMaxMs = 30000;

        private ClientWebSocket _ws;
        private readonly object _sendLock = new object();
        private readonly object _pendingLock = new object();
        private readonly Dictionary<string, TaskCompletionSource<string>> _pending =
            new Dictionary<string, TaskCompletionSource<string>>();
        private int _messageId;
        private string _url;
        private volatile bool _disposed;
        private volatile bool _autoReconnect;
        private Task _receiveTask;

        public event Action<string> OnRawMessage;   // каждая входящая строка (до парсинга)
        public event Action<string> OnError;        // ошибки сокета / APIError / проблемы реконнекта
        // Успешный ВОССТАНОВЛЕННЫЙ коннект: auth привязан к WS-сессии, оркестратор
        // обязан аутентифицироваться заново (аудит C-1, 16.12.2026).
        public event Action OnReconnected;

        public bool IsConnected
        {
            get { return _ws != null && _ws.State == WebSocketState.Open; }
        }

        // ============ подключение / реконнект ============

        public async Task<bool> ConnectAsync(string url)
        {
            _url = url;
            _autoReconnect = true;
            try
            {
                ClientWebSocket ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(url), CancellationToken.None);
                _ws = ws;
                _receiveTask = ReceiveLoopAsync(ws);
                return true;
            }
            catch (Exception ex)
            {
                FireError("connect failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws)
        {
            byte[] buffer = new byte[65536];
            StringBuilder acc = new StringBuilder();
            try
            {
                while (ws.State == WebSocketState.Open && !_disposed)
                {
                    WebSocketReceiveResult r;
                    try
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        if (!_disposed) FireError("receive error: " + ex.Message);
                        break;
                    }
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        if (!_disposed) FireError("server closed: " + r.CloseStatus + " " + r.CloseStatusDescription);
                        break;
                    }
                    if (r.Count > 0) acc.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                    if (r.EndOfMessage)
                    {
                        string text = acc.ToString();
                        acc.Length = 0;
                        if (text.Length > 0) HandleMessage(text);
                    }
                }
            }
            finally
            {
                if (!_disposed && _autoReconnect) ScheduleReconnect();
            }
        }

        private void ScheduleReconnect()
        {
            Task.Run(new Func<Task>(ReconnectLoopAsync));
        }

        private async Task ReconnectLoopAsync()
        {
            int delayMs = 1000; // экспоненциальный backoff: 1, 2, 4, 8, 16, 30, 30...
            for (int attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
            {
                await Task.Delay(delayMs);
                if (_disposed || !_autoReconnect) return;
                FireError("reconnect attempt " + attempt + "/" + MaxReconnectAttempts + " -> " + _url);
                try
                {
                    ClientWebSocket ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(_url), CancellationToken.None);
                    _ws = ws;
                    _receiveTask = ReceiveLoopAsync(ws);
                    Action rec = OnReconnected;
                    if (rec != null) rec();
                    return; // новый receive-loop сам управляет дальнейшим реконнектом
                }
                catch (Exception ex)
                {
                    FireError("reconnect failed: " + ex.Message);
                }
                delayMs = delayMs * 2;
                if (delayMs > ReconnectBackoffMaxMs) delayMs = ReconnectBackoffMaxMs;
            }
            FireError("reconnect limit reached (" + MaxReconnectAttempts + " attempts), giving up");
        }

        // ============ отправка ============

        // Проверенный шаблон конверта (см. заголовок файла).
        private string BuildEnvelope(string messageType, string dataJson, string requestId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('{');
            sb.Append(Json.Quote(FApiName)).Append(':').Append(Json.Quote(ApiNameValue)).Append(',');
            sb.Append(Json.Quote(FApiVersion)).Append(':').Append(Json.Quote(ApiVersionValue)).Append(',');
            sb.Append(Json.Quote(FMessageType)).Append(':').Append(Json.Quote(messageType)).Append(',');
            sb.Append(Json.Quote(FRequestID)).Append(':').Append(Json.Quote(requestId));
            string data = NormalizeData(dataJson);
            if (data.Length > 0)
            {
                sb.Append(',').Append(Json.Quote(FData)).Append(':').Append(data);
            }
            sb.Append('}');
            return sb.ToString();
        }

        // "{}"/null/"" -> "" (узел data опускаем, как в проверенном шаблоне);
        // иначе строка должна быть JSON-объектом.
        private static string NormalizeData(string dataJson)
        {
            if (dataJson == null) return "";
            string s = dataJson.Trim();
            if (s.Length == 0) return "";
            if (s == "{}") return "";
            if (!s.StartsWith("{") || !s.EndsWith("}"))
                throw new FormatException("VTS: data должен быть JSON-объектом: " + s);
            return s;
        }

        private void SendRaw(string json)
        {
            ClientWebSocket ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open)
                throw new InvalidOperationException("VTS: сокет не подключён");
            byte[] data = Encoding.UTF8.GetBytes(json);
            lock (_sendLock)
            {
                // Таймаут отправки (аудит C-5): полуоткрытый сокет не должен вешать
                // поток пайплайна намертво — 2 c и фолл через exception.
                Task send = ws.SendAsync(new ArraySegment<byte>(data),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                if (!send.Wait(2000))
                {
                    FireError("send timeout (socket half-open?)");
                    throw new TimeoutException("VTS: send timeout 2000 ms");
                }
                send.GetAwaiter().GetResult();
            }
        }

        // Запрос без ожидания ответа (например, поток параметров ~30 Гц).
        // messageType — имя типа запроса (TState/TInjectParameters/...), dataJson — поля или null/"{}".
        public void SendRequest(string messageType, string dataJson)
        {
            int id = Interlocked.Increment(ref _messageId);
            string requestId = "kv-" + id.ToString(CultureInfo.InvariantCulture);
            string envelope = BuildEnvelope(messageType, dataJson, requestId);
            SendRaw(envelope);
        }

        // Запрос с ожиданием ответа: ждёт сообщение с тем же requestID (эхо гарантировано сервером),
        // по таймауту возвращает null.
        public async Task<string> RequestResponse(string messageType, string dataJson, int timeoutMs)
        {
            int id = Interlocked.Increment(ref _messageId);
            string requestId = "kv-" + id.ToString(CultureInfo.InvariantCulture);
            TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
            lock (_pendingLock) { _pending[requestId] = tcs; }
            try
            {
                string envelope = BuildEnvelope(messageType, dataJson, requestId);
                SendRaw(envelope);
                Task<string> t = tcs.Task;
                Task winner = await Task.WhenAny(t, Task.Delay(timeoutMs));
                if (winner == t) return await t;
                return null; // таймаут
            }
            finally
            {
                lock (_pendingLock) { _pending.Remove(requestId); }
            }
        }

        private void HandleMessage(string text)
        {
            Action<string> raw = OnRawMessage;
            if (raw != null) raw(text);

            JsonValue j;
            try { j = JsonValue.Parse(text); }
            catch (Exception ex)
            {
                FireError("bad JSON from server: " + ex.Message);
                return;
            }

            string mtype = j.GetString(FMessageType, "");
            if (mtype == MessageTypeError)
            {
                JsonValue data = j[FData];
                string msg = "";
                string errId = "";
                int errIdNum = -1;
                if (data != null)
                {
                    JsonValue msgNode = data[FMessage];
                    if (msgNode != null) msg = msgNode.AsString();
                    JsonValue idNode = data[FErrorID];
                    if (idNode != null)
                    {
                        errIdNum = (int)idNode.AsDouble();
                        errId = errIdNum.ToString(CultureInfo.InvariantCulture);
                    }
                }
                FireError("APIError " + errId + " (" + DescribeErrorID(errIdNum) + "): " + msg +
                          " (requestID=" + j.GetString(FRequestID, "") + ")");
            }

            string rid = j.GetString(FRequestID, null);
            TaskCompletionSource<string> tcs = null;
            lock (_pendingLock)
            {
                if (rid != null && _pending.ContainsKey(rid))
                {
                    tcs = _pending[rid];
                    _pending.Remove(rid);
                }
                else if (_pending.Count == 1)
                {
                    // ответ без requestID — отдаём единственному ожидающему
                    foreach (KeyValuePair<string, TaskCompletionSource<string>> kv in _pending)
                    {
                        tcs = kv.Value;
                        _pending.Remove(kv.Key);
                        break;
                    }
                }
            }
            if (tcs != null) tcs.TrySetResult(text);
        }

        // Имя errorID из enum бинарника (для логов); неизвестный -> "Error<code>".
        public static string DescribeErrorID(int code)
        {
            switch (code)
            {
                case ErrorInternalServerError: return "InternalServerError";
                case ErrorAPIAccessDeactivated: return "APIAccessDeactivated";
                case ErrorJSONInvalid: return "JSONInvalid";
                case ErrorAPINameInvalid: return "APINameInvalid";
                case ErrorAPIVersionInvalid: return "APIVersionInvalid";
                case ErrorRequestIDInvalid: return "RequestIDInvalid";
                case ErrorRequestTypeMissingOrEmpty: return "RequestTypeMissingOrEmpty";
                case ErrorRequestTypeUnknown: return "RequestTypeUnknown";
                case ErrorRequestRequiresAuthentication: return "RequestRequiresAuthetication"; // опечатка оригинала
                case ErrorRequestRequiresPermission: return "RequestRequiresPermission";
                case ErrorTokenRequestDenied: return "TokenRequestDenied";
                case ErrorTokenRequestCurrentlyOngoing: return "TokenRequestCurrentlyOngoing";
                case ErrorTokenRequestPluginNameInvalid: return "TokenRequestPluginNameInvalid";
                case ErrorTokenRequestDeveloperNameInvalid: return "TokenRequestDeveloperNameInvalid";
                case ErrorTokenRequestPluginIconInvalid: return "TokenRequestPluginIconInvalid";
                case ErrorAuthTokenMissing: return "AuthenticationTokenMissing";
                case ErrorAuthPluginNameMissing: return "AuthenticationPluginNameMissing";
                case ErrorAuthPluginDeveloperMissing: return "AuthenticationPluginDeveloperMissing";
                case ErrorInjectDataNoDataProvided: return "InjectDataNoDataProvided";
                case ErrorInjectDataValueInvalid: return "InjectDataValueInvalid";
                case ErrorInjectDataWeightInvalid: return "InjectDataWeightInvalid";
                case ErrorInjectDataParamNameNotFound: return "InjectDataParamNameNotFound";
                case ErrorInjectDataModeUnknown: return "InjectDataModeUnknown";
                case ErrorParamValueNotFound: return "ParamValueNotFound";
                default: return "Error" + code.ToString(CultureInfo.InvariantCulture);
            }
        }

        // ============ обёртки-запросы ============

        // Состояние VTS — работает БЕЗ аутентификации.
        public Task<string> RequestStateAsync()
        {
            return RequestResponse(TState, null, DefaultTimeoutMs);
        }

        // Список ТРЕКИНГ-входов (цели для InjectParameterDataRequest):
        // data: {modelLoaded, modelName, modelID, defaultParameters:[{name,addedBy,value,min,max,defaultValue}],
        //        customParameters:[...]}. Инъекция в Live2D-имена модели -> errorID 453.
        public Task<string> RequestInputParameterListAsync()
        {
            return RequestResponse(TInputParameterList, null, DefaultTimeoutMs);
        }

        // Аутентификация, шаг 1: VTS ПОКАЗЫВАЕТ ОКНО ПОДТВЕРЖДЕНИЯ на экране пользователя;
        // после подтверждения приходит AuthenticationTokenResponse с authenticationToken.
        // Токен сохраняется в файлах *.vtsauth. Идентичность (pluginName/pluginDeveloper)
        // должна совпадать с уже подтверждённой, иначе ВТОРОЕ окно.
        public Task<string> RequestAuthTokenAsync(string pluginName, string pluginDeveloper, int timeoutMs)
        {
            string data = "{" + Json.Quote(FPluginName) + ":" + Json.Quote(pluginName)
                        + "," + Json.Quote(FPluginDeveloper) + ":" + Json.Quote(pluginDeveloper)
                        + "," + Json.Quote(FPluginIcon) + ":" + Json.Quote("") + "}";
            return RequestResponse(TAuthToken, data, timeoutMs);
        }

        // Аутентификация, шаг 2: вход в сессию с полученным токеном.
        public Task<string> AuthenticateAsync(string authToken, string pluginName, string pluginDeveloper)
        {
            string data = "{" + Json.Quote(FPluginName) + ":" + Json.Quote(pluginName)
                        + "," + Json.Quote(FPluginDeveloper) + ":" + Json.Quote(pluginDeveloper)
                        + "," + Json.Quote(FAuthenticationToken) + ":" + Json.Quote(authToken) + "}";
            return RequestResponse(TAuth, data, DefaultTimeoutMs);
        }

        // Извлечь authenticationToken из ответа AuthenticationTokenResponse; null если не нашли.
        public static string TryGetAuthToken(string responseJson)
        {
            JsonValue data = TryGetData(responseJson);
            if (data == null) return null;
            JsonValue tok = data[FAuthenticationToken];
            if (tok != null && tok.Kind == JsonValue.ValueKind.String) return tok.AsString();
            return null;
        }

        // Из ответа AuthenticationResponse: authenticated (bool) и reason (string).
        // Возвращает false, если разбор не удался; в этом случае reason может быть null.
        public static bool TryGetAuthenticated(string responseJson, out string reason)
        {
            reason = null;
            JsonValue data = TryGetData(responseJson);
            if (data == null) return false;
            JsonValue auth = data[FAuthenticated];
            if (auth == null || auth.Kind != JsonValue.ValueKind.Boolean) return false;
            JsonValue r = data[FReason];
            if (r != null) reason = r.AsString();
            return auth.AsBool();
        }

        private static JsonValue TryGetData(string responseJson)
        {
            if (responseJson == null) return null;
            try
            {
                JsonValue j = JsonValue.Parse(responseJson);
                return j[FData];
            }
            catch { return null; }
        }

        // Установка параметров Live2D (основной поток данных, ~30 Гц).
        // faceFound — лицо найдено на текущем кадре (FaceInput.FaceTracked).
        // Точная структура подтверждена декомпиляцией: parameterValues:[{id, value, weight}], mode "set".
        public void SetParameters(IEnumerable<KeyValuePair<string, double>> parameters, bool faceFound)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('{');
            sb.Append(Json.Quote(FFaceFound)).Append(':').Append(faceFound ? "true" : "false").Append(',');
            sb.Append(Json.Quote(FParameterValues)).Append(":[");
            bool first = true;
            foreach (KeyValuePair<string, double> kv in parameters)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('{');
                sb.Append(Json.Quote(FValueId)).Append(':').Append(Json.Quote(kv.Key)).Append(',');
                sb.Append(Json.Quote(FValueValue)).Append(':').Append(Json.Num(kv.Value)).Append(',');
                sb.Append(Json.Quote(FValueWeight)).Append(":1");
                sb.Append('}');
            }
            sb.Append("],");
            sb.Append(Json.Quote(FMode)).Append(':').Append(Json.Quote(ModeSet));
            sb.Append('}');
            SendRequest(TInjectParameters, sb.ToString());
        }

        // Триггер хоткея модели по имени (регистронезависимо) или hotkeyID —
        // официальный путь для эмоций/выражений из внешнего приложения
        // (RESEARCH.md 16.12.2026: лимит 1 хоткей/5 кадров, очередь 32).
        public void TriggerHotkey(string hotkeyName)
        {
            string data = "{" + Json.Quote("hotkeyID") + ":" + Json.Quote(hotkeyName) + "}";
            SendRequest(THotkeyTrigger, data);
        }

        // ============ события / утилиты ============

        private void FireError(string msg)
        {
            Action<string> h = OnError;
            if (h != null) h(msg);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _autoReconnect = false;
            try
            {
                ClientWebSocket ws = _ws;
                if (ws != null && ws.State == WebSocketState.Open)
                {
                    ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None)
                        .Wait(2000);
                }
            }
            catch { }
            lock (_pendingLock)
            {
                foreach (KeyValuePair<string, TaskCompletionSource<string>> kv in _pending)
                    kv.Value.TrySetException(new InvalidOperationException("VTS client disposed"));
                _pending.Clear();
            }
        }
    }
}
