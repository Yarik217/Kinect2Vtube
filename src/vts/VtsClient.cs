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
using System.IO;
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
        public const int MaxReconnectAttempts = 10;     // legacy constant; reconnect now continues until cancellation
        public const int ReconnectBackoffMaxMs = 30000;

        private const int SendTimeoutMs = 2000;
        private const int ConnectTimeoutMs = 5000;

        private sealed class SocketContext
        {
            public readonly ClientWebSocket Socket;
            public readonly CancellationTokenSource Cancellation;
            public int Generation;

            public SocketContext(ClientWebSocket socket, CancellationTokenSource cancellation)
            {
                Socket = socket;
                Cancellation = cancellation;
            }
        }

        private sealed class PendingRequest
        {
            public readonly TaskCompletionSource<string> Completion;
            public readonly string ExpectedMessageType;
            public readonly int Generation;

            public PendingRequest(TaskCompletionSource<string> completion, string expectedMessageType, int generation)
            {
                Completion = completion;
                ExpectedMessageType = expectedMessageType;
                Generation = generation;
            }
        }

        private sealed class ReconnectOperation
        {
            public readonly int Generation;
            public readonly string Url;
            public readonly CancellationTokenSource Cancellation;
            public Task RunTask;

            public ReconnectOperation(int generation, string url, CancellationTokenSource cancellation)
            {
                Generation = generation;
                Url = url;
                Cancellation = cancellation;
            }
        }

        private readonly object _sync = new object();
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _connectionGate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, PendingRequest> _pending =
            new Dictionary<string, PendingRequest>();
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private SocketContext _socket;
        private ReconnectOperation _reconnectOperation;
        private int _socketGeneration;
        private int _messageId;
        private string _url;
        private bool _connectInProgress;
        private volatile bool _disposed;
        private volatile bool _autoReconnect;
        private volatile bool _isAuthenticated;
        private Task _receiveTask;

        public event Action<string> OnRawMessage;   // каждая входящая строка (до парсинга)
        public event Action<string> OnError;        // ошибки сокета / APIError / проблемы реконнекта
        // Успешный ВОССТАНОВЛЕННЫЙ коннект: auth привязан к WS-сессии, оркестратор
        // обязан аутентифицироваться заново (аудит C-1, 16.12.2026).
        public event Action OnReconnected;

        // Аутентификация привязана к текущей WS-сессии. Оркестратор устанавливает
        // значение после AuthenticationResponse; новое подключение сбрасывает его.
        public bool IsAuthenticated { get { return _isAuthenticated; } }

        public void SetAuthenticated(bool value)
        {
            _isAuthenticated = value && !_disposed;
        }

        public bool IsConnected
        {
            get
            {
                lock (_sync)
                {
                    if (_disposed || _socket == null || _socket.Socket.State != WebSocketState.Open)
                    {
                        _isAuthenticated = false;
                        return false;
                    }
                    return true;
                }
            }
        }

        // ============ подключение / реконнект ============

        public async Task<bool> ConnectAsync(string url)
        {
            if (_disposed) return false;
            SocketContext candidate = null;
            SocketContext connected = null;
            bool gateTaken = false;
            bool installed = false;
            bool success = false;
            try
            {
                await _connectionGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                gateTaken = true;
                ReconnectOperation oldReconnect;
                SocketContext oldSocket;
                int generation;
                lock (_sync)
                {
                    if (_disposed) return false;
                    _url = url;
                    _autoReconnect = true;
                    _connectInProgress = true;
                    oldReconnect = _reconnectOperation;
                    _reconnectOperation = null;
                    oldSocket = _socket;
                    _socket = null;
                    generation = ++_socketGeneration;
                    _isAuthenticated = false;
                }
                CancelReconnect(oldReconnect);
                if (oldSocket != null) CancelAndAbort(oldSocket);
                // Все запросы старой сессии должны завершиться с ошибкой, а не
                // ждать ответа от новой сессии до собственного таймаута.
                FailAllPending("VTS socket replaced");
                candidate = CreateSocketContext();
                candidate.Generation = generation;
                await ConnectWithTimeoutAsync(candidate.Socket, new Uri(url), candidate.Cancellation.Token).ConfigureAwait(false);
                if (_disposed || !IsGenerationCurrent(generation)) throw new OperationCanceledException();
                lock (_sync)
                {
                    if (_disposed || _socketGeneration != generation) throw new OperationCanceledException();
                    _socket = candidate;
                    _isAuthenticated = false;
                    installed = true;
                    connected = candidate;
                }
                success = true;
            }
            catch (Exception ex)
            {
                if (!_disposed && !(ex is OperationCanceledException))
                    FireError("connect failed: " + ex.GetType().Name + ": " + ex.Message);
                success = false;
            }
            finally
            {
                if (candidate != null && !installed) CancelAndAbort(candidate);
                lock (_sync) { _connectInProgress = false; }
                if (gateTaken) _connectionGate.Release();
            }
            if (success && connected != null && IsCurrent(connected))
            {
                StartReceive(connected);
                return true;
            }
            return false;
        }

        private SocketContext CreateSocketContext()
        {
            ClientWebSocket ws = new ClientWebSocket();
            try
            {
                CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                return new SocketContext(ws, cts);
            }
            catch
            {
                try { ws.Dispose(); } catch { }
                throw;
            }
        }

        private static async Task ConnectWithTimeoutAsync(ClientWebSocket socket, Uri uri, CancellationToken token)
        {
            using (CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeoutCts.CancelAfter(ConnectTimeoutMs);
                try
                {
                    await socket.ConnectAsync(uri, timeoutCts.Token).ConfigureAwait(false);
                    if (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
                        throw new TimeoutException("VTS: connect timeout " + ConnectTimeoutMs + " ms");
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested && timeoutCts.IsCancellationRequested &&
                        !(ex is TimeoutException))
                        throw new TimeoutException("VTS: connect timeout " + ConnectTimeoutMs + " ms", ex);
                    throw;
                }
            }
        }

        private static void CancelReconnect(ReconnectOperation operation)
        {
            if (operation == null) return;
            try { operation.Cancellation.Cancel(); } catch { }
        }

        private static void CancelAndAbort(SocketContext context)
        {
            if (context == null) return;
            try { context.Cancellation.Cancel(); } catch { }
            try { context.Socket.Abort(); } catch { }
            try { context.Socket.Dispose(); } catch { }
        }

        private bool IsGenerationCurrent(int generation)
        {
            lock (_sync) return !_disposed && _socketGeneration == generation;
        }

        private bool IsCurrent(SocketContext context)
        {
            if (context == null || _disposed) return false;
            lock (_sync) return !_disposed && Object.ReferenceEquals(_socket, context);
        }

        private SocketContext GetCurrentSocket()
        {
            lock (_sync)
            {
                if (_disposed) throw new InvalidOperationException("VTS client disposed");
                if (_socket == null || _socket.Socket.State != WebSocketState.Open)
                {
                    _isAuthenticated = false;
                    throw new InvalidOperationException("VTS: сокет не подключён");
                }
                return _socket;
            }
        }

        private void StartReceive(SocketContext context)
        {
            Task task = ReceiveLoopAsync(context);
            lock (_sync)
            {
                if (Object.ReferenceEquals(_socket, context)) _receiveTask = task;
            }
        }

        private async Task ReceiveLoopAsync(SocketContext context)
        {
            byte[] buffer = new byte[65536];
            try
            {
                using (MemoryStream message = new MemoryStream())
                {
                    while (IsCurrent(context) && !context.Cancellation.IsCancellationRequested)
                    {
                        WebSocketReceiveResult r;
                        try
                        {
                            r = await context.Socket.ReceiveAsync(new ArraySegment<byte>(buffer),
                                context.Cancellation.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            if (IsCurrent(context) && !_disposed && !context.Cancellation.IsCancellationRequested)
                                FireError("receive error: " + ex.Message);
                            break;
                        }
                        if (!IsCurrent(context) || _disposed) break;
                        if (r.MessageType == WebSocketMessageType.Close)
                        {
                            FireError("server closed: " + r.CloseStatus + " " + r.CloseStatusDescription);
                            break;
                        }
                        // WebSocket может разбить одну JSON-сущность на произвольные
                        // фрагменты, в т.ч. внутри UTF-8 последовательности. Декодируем
                        // только после EndOfMessage, а не каждый фрагмент отдельно.
                        if (r.Count > 0) message.Write(buffer, 0, r.Count);
                        if (r.EndOfMessage)
                        {
                            string text = Encoding.UTF8.GetString(message.ToArray());
                            message.SetLength(0);
                            if (text.Length > 0) HandleMessage(context, text);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(context) && !_disposed && !context.Cancellation.IsCancellationRequested)
                    FireError("receive loop error: " + ex.Message);
            }
            finally
            {
                HandleSocketDisconnected(context);
            }
        }

        private void HandleSocketDisconnected(SocketContext context)
        {
            InvalidateSocket(context, "VTS socket disconnected", true);
        }

        private void InvalidateSocket(SocketContext context, string reason, bool allowReconnect)
        {
            bool current = false;
            lock (_sync)
            {
                if (Object.ReferenceEquals(_socket, context))
                {
                    _socket = null;
                    _isAuthenticated = false;
                    current = true;
                }
            }
            if (!current) return; // старый receive-loop не трогает новую сессию
            CancelAndAbort(context);
            FailPendingGeneration(context.Generation, reason);
            if (allowReconnect && !_disposed && _autoReconnect) ScheduleReconnect(context.Generation);
        }

        private bool CanReconnectNoLock(int generation)
        {
            return !_disposed && _autoReconnect && !_connectInProgress &&
                   _socket == null && _socketGeneration == generation;
        }

        private bool CanReconnect(int generation)
        {
            lock (_sync) return CanReconnectNoLock(generation);
        }

        private void ScheduleReconnect(int generation)
        {
            lock (_sync)
            {
                if (!CanReconnectNoLock(generation) || _reconnectOperation != null) return;
                CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                ReconnectOperation operation = new ReconnectOperation(generation, _url, cts);
                _reconnectOperation = operation;
                operation.RunTask = Task.Run(new Func<Task>(delegate { return ReconnectLoopAsync(operation); }));
            }
        }

        private async Task ReconnectLoopAsync(ReconnectOperation operation)
        {
            int delayMs = 1000; // экспоненциальный backoff: 1, 2, 4, 8, 16, 30, 30...
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    await Task.Delay(delayMs, operation.Cancellation.Token).ConfigureAwait(false);
                    if (operation.Cancellation.IsCancellationRequested || !CanReconnect(operation.Generation)) return;
                    FireError("reconnect attempt " + attempt + " -> " + operation.Url);
                    SocketContext context = null;
                    try
                    {
                        context = await ConnectReconnectSocketAsync(operation).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (operation.Cancellation.IsCancellationRequested || _disposed) return;
                    }
                    catch (Exception ex)
                    {
                        if (!operation.Cancellation.IsCancellationRequested && !_disposed)
                            FireError("reconnect failed: " + ex.Message);
                    }
                    if (context != null)
                    {
                        // Освобождаем single-flight до запуска receive-loop: если новая
                        // сессия закроется сразу, её отключение сможет запланировать следующий реконнект.
                        lock (_sync)
                        {
                            if (Object.ReferenceEquals(_reconnectOperation, operation))
                                _reconnectOperation = null;
                        }
                        if (IsCurrent(context) && !_disposed)
                        {
                            StartReceive(context);
                            FireReconnected(context);
                        }
                        return;
                    }
                    if (operation.Cancellation.IsCancellationRequested || _disposed ||
                        !CanReconnect(operation.Generation)) return;
                    delayMs = delayMs * 2;
                    if (delayMs > ReconnectBackoffMaxMs) delayMs = ReconnectBackoffMaxMs;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!operation.Cancellation.IsCancellationRequested && !_disposed)
                    FireError("reconnect failed: " + ex.Message);
            }
            finally
            {
                lock (_sync)
                {
                    if (Object.ReferenceEquals(_reconnectOperation, operation))
                        _reconnectOperation = null;
                }
            }
        }

        private async Task<SocketContext> ConnectReconnectSocketAsync(ReconnectOperation operation)
        {
            SocketContext candidate = null;
            bool gateTaken = false;
            bool installed = false;
            try
            {
                await _connectionGate.WaitAsync(operation.Cancellation.Token).ConfigureAwait(false);
                gateTaken = true;
                lock (_sync)
                {
                    if (operation.Cancellation.IsCancellationRequested || !CanReconnectNoLock(operation.Generation))
                        return null;
                }
                candidate = CreateSocketContext();
                using (CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(
                    candidate.Cancellation.Token, operation.Cancellation.Token))
                {
                    await ConnectWithTimeoutAsync(candidate.Socket, new Uri(operation.Url), connectCts.Token).ConfigureAwait(false);
                }
                lock (_sync)
                {
                    if (_disposed || operation.Cancellation.IsCancellationRequested ||
                        !CanReconnectNoLock(operation.Generation)) throw new OperationCanceledException();
                    candidate.Generation = ++_socketGeneration;
                    _socket = candidate;
                    _isAuthenticated = false;
                    installed = true;
                }
                return candidate;
            }
            finally
            {
                if (candidate != null && !installed) CancelAndAbort(candidate);
                if (gateTaken) _connectionGate.Release();
            }
        }

        private void FireReconnected(SocketContext context)
        {
            if (!IsCurrent(context)) return;
            Action rec = OnReconnected;
            if (rec == null) return;
            try { rec(); }
            catch (Exception ex) { FireError("OnReconnected handler failed: " + ex.Message); }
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

        private void SendRaw(string json, SocketContext context)
        {
            SendRawAsync(json, context).GetAwaiter().GetResult();
        }

        private async Task SendRawAsync(string json, SocketContext context)
        {
            byte[] data = Encoding.UTF8.GetBytes(json);
            await _sendGate.WaitAsync(context.Cancellation.Token).ConfigureAwait(false);
            try
            {
                if (_disposed) throw new InvalidOperationException("VTS client disposed");
                if (!IsCurrent(context) || context.Socket.State != WebSocketState.Open)
                    throw new InvalidOperationException("VTS: сокет не подключён");
                using (CancellationTokenSource sendCts = CancellationTokenSource.CreateLinkedTokenSource(
                    context.Cancellation.Token, _lifetime.Token))
                {
                    Task sendTask = context.Socket.SendAsync(new ArraySegment<byte>(data),
                        WebSocketMessageType.Text, true, sendCts.Token);
                    Task delayTask = Task.Delay(SendTimeoutMs, sendCts.Token);
                    Task winner = await Task.WhenAny(sendTask, delayTask).ConfigureAwait(false);
                    if (!sendTask.IsCompleted && winner == delayTask)
                    {
                        bool cancelled = sendCts.IsCancellationRequested;
                        sendCts.Cancel();
                        ObserveFault(sendTask);
                        if (!cancelled && !context.Cancellation.IsCancellationRequested && !_disposed)
                        {
                            FireError("send timeout (socket half-open?)");
                            InvalidateSocket(context, "VTS: send timeout 2000 ms", true);
                            throw new TimeoutException("VTS: send timeout 2000 ms");
                        }
                        if (_disposed) throw new InvalidOperationException("VTS client disposed");
                        throw new OperationCanceledException();
                    }
                    try
                    {
                        // Также наблюдаем ошибку, если sendTask завершился одновременно
                        // с таймаутом/отменой и Task.WhenAny выбрал delayTask.
                        await sendTask.ConfigureAwait(false);
                        if (_disposed) throw new InvalidOperationException("VTS client disposed");
                    }
                    finally
                    {
                        try { sendCts.Cancel(); } catch { }
                    }
                }
            }
            catch (TimeoutException) { throw; }
            catch (OperationCanceledException)
            {
                if (IsCurrent(context) && !_disposed && !context.Cancellation.IsCancellationRequested)
                    InvalidateSocket(context, "VTS: send canceled", true);
                throw;
            }
            catch (Exception ex)
            {
                if (IsCurrent(context) && !_disposed && !context.Cancellation.IsCancellationRequested)
                    InvalidateSocket(context, "VTS: send failed: " + ex.Message, true);
                throw;
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(delegate(Task completed)
            {
                if (completed.IsFaulted && completed.Exception != null)
                    completed.Exception.Handle(delegate(Exception ex) { return true; });
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        // Запрос без ожидания ответа (например, поток параметров ~30 Гц).
        // messageType — имя типа запроса (TState/TInjectParameters/...), dataJson — поля или null/"{}".
        public void SendRequest(string messageType, string dataJson)
        {
            int id = Interlocked.Increment(ref _messageId);
            string requestId = "kv-" + id.ToString(CultureInfo.InvariantCulture);
            string envelope = BuildEnvelope(messageType, dataJson, requestId);
            SocketContext context = GetCurrentSocket();
            SendRaw(envelope, context);
        }

        // Запрос с ожиданием ответа: ждёт сообщение с тем же requestID (эхо гарантировано сервером),
        // по таймауту возвращает null.
        private static string ExpectedResponseType(string messageType)
        {
            const string suffix = "Request";
            if (messageType != null && messageType.EndsWith(suffix, StringComparison.Ordinal))
                return messageType.Substring(0, messageType.Length - suffix.Length) + "Response";
            return (messageType ?? "") + "Response";
        }

        public async Task<string> RequestResponse(string messageType, string dataJson, int timeoutMs)
        {
            SocketContext context = GetCurrentSocket();
            int id = Interlocked.Increment(ref _messageId);
            string requestId = "kv-" + id.ToString(CultureInfo.InvariantCulture);
            TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
            PendingRequest pending = new PendingRequest(tcs, ExpectedResponseType(messageType), context.Generation);
            string envelope = BuildEnvelope(messageType, dataJson, requestId);
            lock (_sync)
            {
                if (_disposed || !Object.ReferenceEquals(_socket, context) ||
                    context.Generation != pending.Generation)
                    throw new InvalidOperationException("VTS: сокет изменился до регистрации запроса");
                _pending.Add(requestId, pending);
            }
            try
            {
                await SendRawAsync(envelope, context).ConfigureAwait(false);
                if (_disposed) throw new InvalidOperationException("VTS client disposed");
                using (CancellationTokenSource timeoutCts = new CancellationTokenSource())
                {
                    try
                    {
                        Task<string> responseTask = tcs.Task;
                        Task delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
                        Task winner = await Task.WhenAny(responseTask, delayTask).ConfigureAwait(false);
                        if (winner == responseTask)
                        {
                            string response = await responseTask.ConfigureAwait(false);
                            if (_disposed) throw new InvalidOperationException("VTS client disposed");
                            return response;
                        }
                        return null; // таймаут
                    }
                    finally
                    {
                        try { timeoutCts.Cancel(); } catch { }
                    }
                }
            }
            finally
            {
                lock (_sync) { _pending.Remove(requestId); }
            }
        }

        private void HandleMessage(SocketContext context, string text)
        {
            if (!IsCurrent(context)) return;
            Action<string> raw = OnRawMessage;
            if (raw != null) raw(text);

            JsonValue j;
            try { j = JsonValue.Parse(text); }
            catch (Exception ex)
            {
                if (IsCurrent(context)) FireError("bad JSON from server: " + ex.Message);
                return;
            }

            string mtype = j.GetString(FMessageType, "");
            string rid = j.GetString(FRequestID, null);
            if (mtype == MessageTypeError)
            {
                string errorText = DescribeApiError(j) + " (requestID=" + (rid ?? "") + ")";
                PendingRequest pending = null;
                if (rid != null)
                {
                    lock (_sync)
                    {
                        PendingRequest candidate;
                        if (_pending.TryGetValue(rid, out candidate) &&
                            candidate.Generation == context.Generation)
                        {
                            pending = candidate;
                            _pending.Remove(rid);
                        }
                    }
                }
                if (pending != null)
                    pending.Completion.TrySetException(new InvalidOperationException(errorText));
                if (IsCurrent(context)) FireError(errorText);
                return;
            }

            if (rid == null) return;
            TaskCompletionSource<string> tcs = null;
            lock (_sync)
            {
                PendingRequest pending;
                if (_pending.TryGetValue(rid, out pending) &&
                    pending.Generation == context.Generation &&
                    string.Equals(mtype, pending.ExpectedMessageType, StringComparison.Ordinal))
                {
                    tcs = pending.Completion;
                    _pending.Remove(rid);
                }
            }
            if (tcs != null) tcs.TrySetResult(text);
        }

        private static string DescribeApiError(JsonValue j)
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
                if (idNode != null && idNode.Kind == JsonValue.ValueKind.Number)
                {
                    errIdNum = (int)idNode.AsDouble();
                    errId = errIdNum.ToString(CultureInfo.InvariantCulture);
                }
            }
            return "APIError " + errId + " (" + DescribeErrorID(errIdNum) + "): " + msg;
        }

        private void FailAllPending(string message)
        {
            FailPending(true, 0, message);
        }

        private void FailPendingGeneration(int generation, string message)
        {
            FailPending(false, generation, message);
        }

        private void FailPending(bool allGenerations, int generation, string message)
        {
            List<TaskCompletionSource<string>> completions = new List<TaskCompletionSource<string>>();
            List<string> keys = new List<string>();
            lock (_sync)
            {
                foreach (KeyValuePair<string, PendingRequest> kv in _pending)
                {
                    if (allGenerations || kv.Value.Generation == generation)
                    {
                        keys.Add(kv.Key);
                        completions.Add(kv.Value.Completion);
                    }
                }
                for (int i = 0; i < keys.Count; i++) _pending.Remove(keys[i]);
            }
            // ТCS-комбинации могут запускать продолжения inline; не держим _sync
            // во время TrySetException, чтобы продолжения могли вызывать клиент.
            for (int i = 0; i < completions.Count; i++)
                completions[i].TrySetException(new InvalidOperationException(message));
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
            SocketContext socket;
            ReconnectOperation reconnect;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _autoReconnect = false;
                _isAuthenticated = false;
                socket = _socket;
                _socket = null;
                _socketGeneration++;
                reconnect = _reconnectOperation;
                _reconnectOperation = null;
            }
            // _lifetime отменяет connect/send/receive, которые ещё не получили
            // собственный SocketContext (в частности, CONNECT в процессе).
            try
            {
                _lifetime.Cancel();
            }
            catch { }
            CancelReconnect(reconnect);
            if (socket != null) CancelAndAbort(socket);
            FailAllPending("VTS client disposed");
        }
    }
}
