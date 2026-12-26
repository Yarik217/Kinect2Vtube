// Program.cs — оркестратор KinectVTuber: аргументы командной строки, конфигурация,
// режимы --selftest-vts / --calibrate / --run, корректный shutdown по Ctrl+C,
// логирование в консоль с таймстампами, HUD 2 Гц.
//
// Пайплайн (--run): KinectFaceTracker.FaceFrame -> BlendshapeEngine.Process ->
// ParameterMapping.BuildParameterList -> VtsClient.SetParameters (частота из config,
// пропуск неизменившихся значений > epsilon).
//
// Примечание: фактический BlendshapeEngine.Process сам вызывает Calib.Update(input)
// и применяет baseline-калибровку; отдельного метода Calibration.Apply в движке нет.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using KinectVTuber.Capture;
using KinectVTuber.Engine;
using KinectVTuber.Vts;

namespace KinectVTuber
{
    // ===== конфигурация (config.json рядом с exe) =====
    public class AppConfig
    {
        public string ConfigPath;
        public JsonValue Root;
        public string VtsUrl = "ws://127.0.0.1:8001";
        public string AppName = "KinectVTuber";
        // Идентичность для аутентификации VTS — ДОЛЖНА точно совпадать с уже подтверждённой
        // (токен привязан к паре pluginName+pluginDeveloper; иначе ВТОРОЕ окно подтверждения):
        public string PluginName = "KinectVTuber";
        public string PluginDeveloper = "KinectVTuber Project";
        public int RateHz = 30;
        public bool SkipUnchanged = true;
        public double Epsilon = 0.002;
        public int CalibFrames = 90;
        // Комбо-детектор эмоций -> хоткеи модели (RESEARCH.md 16.12.2026).
        public bool Emotions = true;
        public bool RgbEnabled = true;
        public string RgbHost = "127.0.0.1";
        public int RgbPort = 47683;
        public bool RgbMatrixHead = true;
        public bool RgbMatrixPosition = true;
        public double RgbHeadSensitivity = 1.0;
        public double RgbSmoothing = 0.35;
        // Полное отзеркаливание L/R (см. BlendshapeEngine.MirrorLR): все парные
        // каналы зеркалятся целиком. Вкл. по умолчанию: live-лог показал
        // зеркальное именование весов HD Face.
        public bool MirrorLR = true;
        public double SmoothAlpha = 0.35;  // RESERVED: для движка (контракт Process не принимает сглаживание)
        public double DeadZone = 0.01;     // RESERVED: для движка

        public static AppConfig Load(string path)
        {
            AppConfig cfg = new AppConfig();
            cfg.ConfigPath = path;
            if (!File.Exists(path)) return cfg; // все дефолты
            try
            {
                cfg.Root = JsonValue.Parse(File.ReadAllText(path));
                JsonValue vts = cfg.Root["vts"];
                if (vts != null)
                {
                    string u = vts.GetString("url", cfg.VtsUrl);
                    if (u.Length > 0) cfg.VtsUrl = u;
                    string a = vts.GetString("appName", cfg.AppName);
                    if (a.Length > 0) cfg.AppName = a;
                    string pn = vts.GetString("pluginName", cfg.PluginName);
                    if (pn.Length > 0) cfg.PluginName = pn;
                    string pd = vts.GetString("pluginDeveloper", cfg.PluginDeveloper);
                    if (pd.Length > 0) cfg.PluginDeveloper = pd;
                }
                JsonValue send = cfg.Root["send"];
                if (send != null)
                {
                    cfg.RateHz = send.GetInt("rateHz", cfg.RateHz);
                    cfg.SkipUnchanged = send.GetBool("skipUnchanged", cfg.SkipUnchanged);
                    cfg.Epsilon = send.GetDouble("epsilon", cfg.Epsilon);
                }
                JsonValue sm = cfg.Root["smoothing"];
                if (sm != null)
                {
                    cfg.SmoothAlpha = sm.GetDouble("alpha", cfg.SmoothAlpha);
                    cfg.DeadZone = sm.GetDouble("deadZone", cfg.DeadZone);
                }
                JsonValue cal = cfg.Root["calibration"];
                if (cal != null) cfg.CalibFrames = cal.GetInt("frames", cfg.CalibFrames);
                JsonValue eyes = cfg.Root["eyes"];
                if (eyes != null)
                {
                    cfg.MirrorLR = eyes.GetBool("mirror", eyes.GetBool("swap", cfg.MirrorLR));
                }
                JsonValue emo = cfg.Root["emotions"];
                if (emo != null) cfg.Emotions = emo.GetBool("enabled", cfg.Emotions);
                JsonValue rgb = cfg.Root["rgb"];
                if (rgb != null)
                {
                    cfg.RgbEnabled = rgb.GetBool("enabled", cfg.RgbEnabled);
                    string rgbHost = rgb.GetString("host", cfg.RgbHost);
                    if (rgbHost.Length > 0) cfg.RgbHost = rgbHost;
                    cfg.RgbPort = rgb.GetInt("port", cfg.RgbPort);
                    cfg.RgbMatrixHead = rgb.GetBool("matrixHead", cfg.RgbMatrixHead);
                    cfg.RgbMatrixPosition = rgb.GetBool("matrixPosition", cfg.RgbMatrixPosition);
                    cfg.RgbHeadSensitivity = rgb.GetDouble("headSensitivity", cfg.RgbHeadSensitivity);
                    cfg.RgbSmoothing = rgb.GetDouble("smoothing", cfg.RgbSmoothing);
                }
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("config.json не разобран: " + path, ex);
            }
            return cfg;
        }
    }

    // ===== общее состояние между потоками в режиме --run =====
    internal class RunState
    {
        public readonly object Sync = new object();
        public FaceInput LatestInput;
        public FaceChannels LatestChannels;
        public bool HasChannels;
        public int FrameCount;
        public int SentCount;
        public readonly Queue<FaceInput> PendingInputs = new Queue<FaceInput>();
        public long LastCaptureMs;
        public bool LossInjected;
        public List<KeyValuePair<string, double>> LastParameterList;
        public bool LastFaceFound;
        public Dictionary<string, double> LastSent;
        public RgbFaceClient Rgb;
        public long LastFullMs;
        public long LastFullResendMs;
    }

    static class PipelineHelpers
    {
        static readonly Stopwatch AppClock = Stopwatch.StartNew();
        public static long NowMs { get { return AppClock.ElapsedMilliseconds; } }

        public static void OnFaceFrame(RunState state, FaceInput input)
    {
        if (input == null) return;
        lock (state.Sync)
        {
            state.LatestInput = input;
            state.LastCaptureMs = NowMs;
            state.LossInjected = false;
            state.PendingInputs.Enqueue(input);
            // Ограниченная очередь: при отставании pipeline не растёт бесконечно.
            while (state.PendingInputs.Count > 8) state.PendingInputs.Dequeue();
        }
    }

        public static FaceInput TakeInput(RunState state)
    {
        long now = NowMs;
        lock (state.Sync)
        {
            if (state.PendingInputs.Count > 0) return state.PendingInputs.Dequeue();
            // Один терминальный untracked-кадр на период потери лица.
            if (state.LastCaptureMs > 0 && !state.LossInjected && now - state.LastCaptureMs > 500)
            {
                state.LossInjected = true;
                FaceInput lost = new FaceInput();
                lost.TimestampMs = now;
                lost.FaceTracked = false;
                lost.AnimWeights = new float[17];
                return lost;
            }
            return null;
        }
    }

        public static List<KeyValuePair<string, double>> ProcessInput(
        VtsClient client, ParameterMapping mapping, BlendshapeEngine engine,
        EmotionDetector emotions, RunState state, FaceInput input)
    {
        FaceChannels channels;
        List<KeyValuePair<string, double>> list;
        try
        {
            channels = engine.Process(input);
            if (state.Rgb != null)
            {
                state.Rgb.TryApply(input, ref channels);
                lock (mapping) { list = mapping.BuildParameterList(channels, input); }
                state.Rgb.ApplyHandParameters(list, input);
                state.Rgb.ApplyBrowParameters(mapping, list, input);
            }
            else
            {
                lock (mapping) { list = mapping.BuildParameterList(channels, input); }
            }
        }
        catch (Exception ex)
        {
            Program.Log("ошибка обработки кадра: " + ex.Message);
            return null;
        }
        if (emotions != null && client.IsAuthenticated)
        {
            try
            {
                string emo = emotions.Update(channels, NowMs);
                if (emo != null)
                {
                    if (emo.Length == 0) client.TriggerHotkey(emotions.ResetHotkey);
                    else client.TriggerHotkey(emo);
                }
            }
            catch (Exception ex)
            {
                // Опциональная эмоция не должна остановить параметрический pipeline.
                Program.Log("ошибка отправки hotkey: " + ex.Message);
            }
        }
        lock (state.Sync)
        {
            state.LatestInput = input;
            state.LatestChannels = channels;
            state.HasChannels = true;
            state.FrameCount++;
            state.LastParameterList = list;
            state.LastFaceFound = input.FaceTracked;
        }
        return list;
    }

        static Dictionary<string, double> Snapshot(List<KeyValuePair<string, double>> list)
    {
        Dictionary<string, double> result = new Dictionary<string, double>();
        foreach (KeyValuePair<string, double> kv in list) result[kv.Key] = kv.Value;
        return result;
    }

        public static void SendIfNeeded(AppConfig cfg, VtsClient client, RunState state,
        List<KeyValuePair<string, double>> list, bool faceFound)
    {
        if (list == null || list.Count == 0 || !client.IsConnected || !client.IsAuthenticated) return;
        long now = NowMs;
        bool fullDue = now - state.LastFullResendMs >= 900;
        bool fullSend = !cfg.SkipUnchanged || state.LastSent == null || fullDue;
        List<KeyValuePair<string, double>> toSend;
        if (fullSend)
        {
            toSend = list;
        }
        else
        {
            toSend = new List<KeyValuePair<string, double>>();
            foreach (KeyValuePair<string, double> kv in list)
            {
                double oldVal;
                if (!state.LastSent.TryGetValue(kv.Key, out oldVal) ||
                    Math.Abs(kv.Value - oldVal) > cfg.Epsilon)
                {
                    toSend.Add(kv);
                }
            }
        }
        if (toSend.Count == 0) return;
        try
        {
            client.SetParameters(toSend, faceFound);
            lock (state.Sync) { state.SentCount++; }
            // Снимок хранит полный текущий список, даже если отправлен только delta.
            state.LastSent = Snapshot(list);
            state.LastFullMs = now;
            if (fullSend) state.LastFullResendMs = now;
        }
        catch (Exception ex)
        {
            Program.Log("ошибка отправки в VTS: " + ex.Message);
        }
    }
    }

    static class Program
    {
        public static void Log(string msg)
        {
            Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg);
        }

        static void PrintHelp()
        {
            Console.WriteLine();
            Console.WriteLine("KinectVTuber — трекер лица Kinect -> VTube Studio (WebSocket API)");
            Console.WriteLine();
            Console.WriteLine("Использование: KinectVTuber.exe [режим]");
            Console.WriteLine("  (без аргументов) режим по умолчанию — GUI (--gui): окно TuneForm");
            Console.WriteLine("                   с ползунками, зеркалом, калибровкой и сохранением");
            Console.WriteLine("  --selftest-vts   подключиться к VTS, запросить state (работает");
            Console.WriteLine("                   без авторизации), напечатать ответ, отключиться");
            Console.WriteLine("  --calibrate      запустить трекер, собрать baseline-калибровку,");
            Console.WriteLine("                   сохранить calibration.json рядом с exe");
            Console.WriteLine("  --run            полный конвейер в консоли (сначала аутентификация");
            Console.WriteLine("                   VTS: возможно окно подтверждения); Ctrl+C — стоп");
            Console.WriteLine("  --gui            то же, что и без аргументов (GUI)");
            Console.WriteLine("  --no-swap        отменить полное отзеркаливание L/R");
            Console.WriteLine("                   (по умолчанию перестановка ВКЛ: имена весов");
            Console.WriteLine("                   HD Face зеркальны относительно субъекта)");
            Console.WriteLine("  --help           эта справка");
            Console.WriteLine();
            Console.WriteLine("Конфигурация: config.json рядом с исполняемым файлом.");
            Console.WriteLine("Остановка: Ctrl+C (корректный shutdown трекера и клиента VTS).");
        }

        [STAThread]
        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; }
            catch { }

            // Деплой-рецепт Kinect (проверено живьём 16.12.2026): из OneDrive-папок
            // рантайм отдаёт IsAvailable=False + пустой UniqueKinectId. Не падаем — warn.
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (exeDir.IndexOf("\\OneDrive\\", StringComparison.Ordinal) >= 0)
            {
                Log("КРИТИЧЕСКОЕ ПРЕДУПРЕЖДЕНИЕ: приложение запущено из OneDrive-папки: " + exeDir);
                Log("Рантайм Kinect для клиентов из облачных папок даёт IsAvailable=False и пустой UniqueKinectId.");
                Log("Запускайте развёрнутую копию: " +
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                 "KinectVTuber", "KinectVTuber.exe"));
            }

            string mode = "";
            bool noSwap = false;
            foreach (string a in args)
            {
                if (a == "--help" || a == "-h" || a == "-?" || a == "/?") { PrintHelp(); return 0; }
                if (a == "--selftest-vts") mode = "selftest";
                else if (a == "--calibrate") mode = "calibrate";
                else if (a == "--run") mode = "run";
                else if (a == "--gui") mode = "gui";
                else if (a == "--no-swap") noSwap = true;
                else
                {
                    Console.Error.WriteLine("Неизвестный аргумент: " + a);
                    PrintHelp();
                    return 2;
                }
            }
            // Запуск по умолчанию (двойной клик, без аргументов) — GUI (запрос
            // юзера 19.12.2026); консольный вариант сохранён как --run.
            if (mode.Length == 0) mode = "gui";

            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            AppConfig cfg = AppConfig.Load(configPath);
            // CLI override действует только при явном --no-swap; иначе сохраняем eyes.mirror из config.
            if (noSwap) cfg.MirrorLR = false;
            Log("config: " + configPath);

            try
            {
                if (mode == "selftest") return SelfTestVts(cfg);
                if (mode == "calibrate") return Calibrate(cfg);
                if (mode == "gui") return RunGui(cfg);
                return RunPipeline(cfg);
            }
            catch (Exception ex)
            {
                Log("FATAL: " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        // ================= --selftest-vts =================
        // Протокол проверен live 16.12.2026 (vts-protocol): APIStateRequest работает БЕЗ
        // аутентификации. Аутентификация (AuthenticationTokenRequest) ПОКАЗЫВАЕТ ОКНО
        // ПОДТВЕРЖДЕНИЯ на экране пользователя — в selftest намеренно не вызывается.
        static int SelfTestVts(AppConfig cfg)
        {
            Log("selftest-vts: подключение к " + cfg.VtsUrl + " (лимит ~5 c, connect/disconnect)");
            VtsClient client = new VtsClient();
            client.OnRawMessage += delegate(string raw) { Log("VTS <- " + raw); };
            client.OnError += delegate(string err) { Log("VTS error: " + err); };
            int code = 0;
            try
            {
                bool ok = client.ConnectAsync(cfg.VtsUrl).Wait(4000);
                if (!ok || !client.IsConnected)
                {
                    Log("FAIL: не удалось подключиться к " + cfg.VtsUrl);
                    return 1;
                }
                Log("connected: " + cfg.VtsUrl);

                Task<string> stateTask = client.RequestStateAsync();
                bool stateDone = stateTask.Wait(2500);
                if (!stateDone)
                {
                    Log("FAIL: таймаут APIStateRequest");
                    code = 1;
                }
                else
                {
                    string response = SafeResult(stateTask);
                    Log("state response: " + response);
                    try
                    {
                        JsonValue j = JsonValue.Parse(response);
                        if (j.GetString("messageType", "") != "APIStateResponse" || j["data"] == null)
                            code = 1;
                    }
                    catch
                    {
                        code = 1;
                    }
                    if (response.StartsWith("(exception:", StringComparison.Ordinal)) code = 1;
                }
            }
            catch (Exception ex)
            {
                Log("FAIL: " + ex.Message);
                code = 1;
            }
            finally
            {
                client.Dispose();
                Log("selftest-vts: отключено");
            }
            return code;
        }

        static string SafeResult(Task<string> t)
        {
            try { return t.Result; }
            catch (Exception ex) { return "(exception: " + ex.Message + ")"; }
        }

        // Аутентификация VTS с токен-персистентностью (протокол проверен live 16.12.2026):
        //   STEP 0: если рядом с exe есть vts-token.txt —AuthenticationRequest со
        //          сохранённым токеном БЕЗ popup (токен валиден МЕЖДУ WS-сессиями до
        //          следующего AuthenticationTokenRequest).
        //   STEP 1: AuthenticationTokenRequest {pluginName, pluginDeveloper, pluginIcon}
        //          -> VTS ПОКАЗЫВАЕТ ОКНО ПОДТВЕРЖДЕНИЯ (до 3 мин) ->
        //          AuthenticationTokenResponse {authenticationToken}; сохраняем токен
        //          в vts-token.txt (значение НЕ логируем).
        //   STEP 2: AuthenticationRequest {pluginName, pluginDeveloper, authenticationToken}
        //          -> AuthenticationResponse {authenticated, reason}.
        // Идентичность строго: pluginName="KinectVTuber", pluginDeveloper="KinectVTuber Project"
        // (токен привязан к паре; иначе ВТОРОЕ окно подтверждения).
        static string TokenFilePath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vts-token.txt");
        }

        static bool AuthenticateVts(VtsClient client, AppConfig cfg)
        {
            try { return AuthenticateVtsCore(client, cfg); }
            catch (Exception ex)
            {
                Log("auth FAIL: " + ex.GetType().Name + ": " + ex.Message);
                client.SetAuthenticated(false);
                return false;
            }
        }

        static bool AuthenticateVtsCore(VtsClient client, AppConfig cfg)
        {
            client.SetAuthenticated(false);
            // STEP 0: сохранённый токен — без popup, если валиден.
            string tokenPath = TokenFilePath();
            try
            {
                if (File.Exists(tokenPath))
                {
                    string savedToken = File.ReadAllText(tokenPath).Trim();
                    if (savedToken.Length > 0)
                    {
                        Log("auth: STEP 0 — пробу сохранённый токен из vts-token.txt (без popup, если валиден)");
                        Task<string> t0 = client.AuthenticateAsync(savedToken, cfg.PluginName, cfg.PluginDeveloper);
                        bool done0 = t0.Wait(VtsClient.DefaultTimeoutMs + 2000);
                        if (done0)
                        {
                            string reason0;
                            if (VtsClient.TryGetAuthenticated(SafeResult(t0), out reason0))
                            {
                                Log("auth: сохранённый токен валиден — сессия аутентифицирована БЕЗ popup");
                                client.SetAuthenticated(true);
                                return true;
                            }
                        }
                        Log("auth: сохранённый токен отклонён — перехожу к popup-флоу");
                    }
                }
            }
            catch (Exception ex)
            {
                Log("auth: не удалось прочитать vts-token.txt: " + ex.Message);
            }

            // STEP 1: AuthenticationTokenRequest — popup на экране пользователя (до 3 мин).
            Log("auth: STEP 1 — запрос нового токена (pluginName=" + cfg.PluginName +
                ", pluginDeveloper=" + cfg.PluginDeveloper + ")");
            Log("auth: если VTS покажет окно подтверждения — нажмите Confirm (ожидание до " +
                (VtsClient.TokenRequestTimeoutMs / 1000) + " c)");
            Task<string> tokenTask = client.RequestAuthTokenAsync(
                cfg.PluginName, cfg.PluginDeveloper, VtsClient.TokenRequestTimeoutMs);
            bool tokenDone = tokenTask.Wait(VtsClient.TokenRequestTimeoutMs + 2000);
            if (!tokenDone)
            {
                Log("auth FAIL: таймаут ожидания окна подтверждения");
                return false;
            }
            string tokenResponse = SafeResult(tokenTask);
            bool tokenOngoing = false;
            if (tokenResponse != null)
            {
                try
                {
                    JsonValue errorRoot = JsonValue.Parse(tokenResponse);
                    JsonValue errorData = errorRoot["data"];
                    if (errorData != null)
                    {
                        JsonValue errorId = errorData["errorID"];
                        if (errorId != null && (int)errorId.AsDouble() == 51) tokenOngoing = true;
                    }
                }
                catch { }
            }
            if (tokenResponse != null &&
                (tokenResponse.Contains("APIError 51") ||
                 tokenResponse.Contains("TokenRequestCurrentlyOngoing") ||
                 tokenResponse.Contains("errorID 51")))
            {
                tokenOngoing = true;
            }
            if (tokenOngoing)
            {
                Log("auth FAIL: errorID 51 — TokenRequestCurrentlyOngoing: другой запрос токена уже идёт, повторите позже");
                return false;
            }
            string token = VtsClient.TryGetAuthToken(tokenResponse);
            if (token == null || token.Length == 0)
            {
                Log("auth FAIL: нет authenticationToken в ответе: " + tokenResponse);
                return false;
            }
            Log("auth: STEP 1 OK — токен получен (длина " + token.Length + "; значение не логируется)");
            try { File.WriteAllText(tokenPath, token); }
            catch (Exception ex) { Log("auth: WARN — токен не сохранён в vts-token.txt: " + ex.Message); }

            // STEP 2: AuthenticationRequest с токеном.
            Log("auth: STEP 2 — AuthenticationRequest");
            Task<string> authTask = client.AuthenticateAsync(token, cfg.PluginName, cfg.PluginDeveloper);
            bool authDone = authTask.Wait(VtsClient.DefaultTimeoutMs + 2000);
            if (!authDone)
            {
                Log("auth FAIL: таймаут AuthenticationRequest");
                return false;
            }
            string authResponse = SafeResult(authTask);
            string reason;
            bool authenticated = VtsClient.TryGetAuthenticated(authResponse, out reason);
            if (!authenticated)
            {
                Log("auth FAIL: authenticated=false или ответ не разобран" +
                    (reason != null ? ", reason=" + reason : "") + ": " + authResponse);
                return false;
            }
            Log("auth: сессия аутентифицирована");
            client.SetAuthenticated(true);
            return true;
        }

        // Валидация таблицы mapping по ТРЕКИНГ-входам (InputParameterListRequest):
        // инъекция принимает ТОЛЬКО имена из defaultParameters/customParameters;
        // Live2D-имена модели -> errorID 453. Неизвестные параметры — предупреждение.
        static void ValidateMappingInputs(VtsClient client, ParameterMapping mapping)
        {
            Task<string> t = client.RequestInputParameterListAsync();
            bool done = t.Wait(VtsClient.DefaultTimeoutMs + 2000);
            if (!done)
            {
                Log("WARN: нет ответа на InputParameterListRequest — валидацию входов пропускаю");
                return;
            }
            string resp = SafeResult(t);
            JsonValue j;
            try { j = JsonValue.Parse(resp); }
            catch
            {
                Log("WARN: InputParameterListResponse не разобран — валидацию входов пропускаю");
                return;
            }
            JsonValue data = j["data"];
            if (data == null)
            {
                Log("WARN: в InputParameterListResponse нет data — валидацию входов пропускаю");
                return;
            }
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            CollectParamNames(data["defaultParameters"], names);
            CollectParamNames(data["customParameters"], names);
            Log("inputs: modelLoaded=" + data.GetBool("modelLoaded", false) +
                ", modelName=" + data.GetString("modelName", "") +
                ", трекинг-входов доступно: " + names.Count);
            if (names.Count == 0)
            {
                Log("WARN: InputParameterList пуст — инъекции будут отклонены (errorID 450/453)");
                return;
            }
            // Пер-модельная миграция бровей по фактическим ParameterSettings модели,
            // а не по глобальному списку трекинг-входов VTS.
            bool? singleBrows = GetSingleBrowsModelMode(
                data.GetString("modelName", ""), data.GetString("modelID", ""));
            if (singleBrows == true)
            {
                ParameterMapping.MigrateBrowsToSingleInput(mapping);
                Log("inputs: модель использует единый Brows — брови переведены на avg");
            }
            else if (singleBrows == false)
            {
                Log("inputs: модель использует per-side брови, миграция не нужна");
            }
            else
            {
                Log("WARN: mapping бровей модели не опознан — автоматическая миграция пропущена");
            }
            int unknown = 0;
            foreach (ParameterMapping.Entry e in mapping.Entries)
            {
                if (!names.Contains(e.Param))
                {
                    Log("WARN: параметр mapping \"" + e.Param + "\" (канал " + e.Channel +
                        ") НЕ найден среди трекинг-входов — при отправке возможен errorID 453");
                    unknown++;
                }
            }
            if (unknown == 0) Log("inputs: таблица mapping полностью совпадает с трекинг-входами");
        }

        static void CollectParamNames(JsonValue arr, HashSet<string> names)
        {
            if (arr == null || arr.Kind != JsonValue.ValueKind.Array) return;
            for (int i = 0; i < arr.Count; i++)
            {
                JsonValue e = arr.ItemAt(i);
                if (e == null) continue;
                string n = e.GetString("name", "");
                if (n.Length > 0) names.Add(n);
            }
        }

        static bool ModelNameMatches(string file, string modelName, string modelID)
        {
            string baseName = Path.GetFileNameWithoutExtension(file);
            if (baseName.EndsWith(".vtube", StringComparison.OrdinalIgnoreCase))
                baseName = baseName.Substring(0, baseName.Length - ".vtube".Length);
            string folder = Path.GetFileName(Path.GetDirectoryName(file));
            return string.Equals(baseName, modelName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(baseName, modelID, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(folder, modelName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(folder, modelID, StringComparison.OrdinalIgnoreCase);
        }

        // true — модель слушает только единый Brows; false — per-side; null — неизвестно.
        static bool? GetSingleBrowsModelMode(string modelName, string modelID)
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Steam\steamapps\common\VTube Studio\VTube Studio_Data\StreamingAssets\Live2DModels");
            if (!Directory.Exists(root)) return null;
            string[] files;
            try { files = Directory.GetFiles(root, "*.vtube.json", SearchOption.AllDirectories); }
            catch { return null; }
            foreach (string file in files)
            {
                if (!ModelNameMatches(file, modelName, modelID)) continue;
                try
                {
                    JsonValue model = JsonValue.Parse(File.ReadAllText(file));
                    JsonValue settings = model["ParameterSettings"];
                    if (settings == null || settings.Kind != JsonValue.ValueKind.Array) continue;
                    bool hasBrows = false, hasSide = false;
                    for (int i = 0; i < settings.Count; i++)
                    {
                        JsonValue item = settings.ItemAt(i);
                        if (item == null) continue;
                        string input = item.GetString("Input", "");
                        if (input == "Brows") hasBrows = true;
                        else if (input == "BrowLeftY" || input == "BrowRightY") hasSide = true;
                    }
                    if (hasSide) return false;
                    if (hasBrows) return true;
                }
                catch { }
            }
            return null;
        }

        // ================= --calibrate =================
        static int Calibrate(AppConfig cfg)
        {
            KinectFaceTracker tracker = new KinectFaceTracker();
            try
            {
            BlendshapeEngine engine = new BlendshapeEngine();
            Calibration calib = engine.Calib;

            // Реальный трекер: SensorAvailable выставляется только в Start(),
            // при отсутствии сенсора Start() бросает InvalidOperationException.
            try { tracker.Start(); }
            catch (Exception ex)
            {
                Log("FATAL: не удалось запустить трекер Kinect: " + ex.Message);
                return 1;
            }
            // Open() не ждёт готовности сенсора (IsAvailable приходит event'ом через ~1-2 c),
            // поэтому даём трекеру время перед FATAL.
            if (!tracker.WaitForAvailable(10000))
            {
                tracker.Stop();
                Log("FATAL: SensorAvailable=False после ожидания 10 c — Kinect недоступен. Проверьте USB 3.0, драйвер 2.2, что сенсор не занят другим приложением.");
                return 1;
            }

            // Предфаза: ждём захват лица HD-трекингом. До захвата веса мимики нулевые
            // и этапы калибровки собирали бы пустышку (live-фидбек юзера 16.12.2026).
            int faceTracked = 0;
            tracker.FaceFrame += delegate(FaceInput input) { if (input.FaceTracked) Interlocked.Exchange(ref faceTracked, 1); };
            Log("calibrate: предфаза — смотрите на сенсор, ждём захват лица...");
            Stopwatch sw0 = Stopwatch.StartNew();
            while (Interlocked.CompareExchange(ref faceTracked, 0, 0) == 0 && sw0.ElapsedMilliseconds < 20000)
                Thread.Sleep(100);
            if (Interlocked.CompareExchange(ref faceTracked, 0, 0) == 0)
            {
                tracker.Stop();
                Log("FATAL: лицо не захвачено за 20 c — сядьте ближе/прямее к сенсору и повторите");
                return 1;
            }
            Log("calibrate: лицо захвачено — стартует baseline");

            int frames = cfg.CalibFrames;
            Log("calibrate: сбор baseline, " + frames + " кадров (смотрите прямо в камеру)");
            calib.BeginBaseline(frames);
            // BlendshapeEngine.Process сам вызывает Calib.Update; в этом режиме Process
            // не крутим, поэтому обновляем калибровку напрямую из события кадра.
            // Кадры без захвата лица (нулевые веса) в baseline не считаем.
            tracker.FaceFrame += delegate(FaceInput input) { if (input.FaceTracked) calib.Update(input); };

            Stopwatch sw = Stopwatch.StartNew();
            while (!calib.IsReady && sw.ElapsedMilliseconds < 60000)
                Thread.Sleep(100);

            if (!calib.IsReady)
            {
                tracker.Stop();
                Log("FAIL: baseline не собран за 60 c (лицо не отслеживается?)");
                return 1;
            }

            tracker.Stop();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
            calib.Save(path);
            Log("calibrate: калибровка сохранена: " + path);
            return 0;
            }
            finally { tracker.Stop(); }
        }

        // ================= --run =================
        static int RunPipeline(AppConfig cfg)
        {
            ParameterMapping mapping = ParameterMapping.Load(cfg.ConfigPath);
            Log("run: таблица mapping загружена, записей: " + mapping.Entries.Count);
            RunState state = new RunState();
            RgbFaceClient rgb = cfg.RgbEnabled ? new RgbFaceClient() : null;
            if (rgb != null)
            {
                rgb.Host = cfg.RgbHost;
                rgb.Port = cfg.RgbPort;
                rgb.MirrorLR = cfg.MirrorLR;
                rgb.MatrixHeadEnabled = cfg.RgbMatrixHead;
                rgb.MatrixPositionEnabled = cfg.RgbMatrixPosition;
                rgb.HeadSensitivity = cfg.RgbHeadSensitivity;
                rgb.RgbSmoothing = cfg.RgbSmoothing;
                string rgbCalibPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rgb-calibration.txt");
                if (File.Exists(rgbCalibPath))
                {
                    if (rgb.LoadCalibration(rgbCalibPath)) Log("RGB neutral calibration loaded: " + rgbCalibPath);
                    else Log("WARN: RGB calibration file is invalid: " + rgbCalibPath);
                }
                state.Rgb = rgb;
            }

            VtsClient client = new VtsClient();
            client.OnError += delegate(string err) { Log("VTS: " + err); };
            // Аудит C-1: auth привязан к WS-сессии — после реконнекта аутентифицируемся
            // заново (сохранённый токен валиден между сессиями, без popup).
            client.OnReconnected += delegate {
                lock (state.Sync) { state.LastSent = null; state.LastFullMs = 0; state.LastFullResendMs = 0; }
                Log("VTS: реконнект — повторяю аутентификацию сессии");
                AuthenticateVts(client, cfg);
            };
            bool connected = client.ConnectAsync(cfg.VtsUrl).Wait(4000);
            if (!connected || !client.IsConnected)
            {
                Log("FATAL: не удалось подключиться к VTS (" + cfg.VtsUrl + ")");
                client.Dispose();
                return 1;
            }
            Log("VTS подключён: " + cfg.VtsUrl + " (авто-реконнект включён)");

            // Двухшаговая аутентификация (гейт сервера ПЕРВЫЙ; без auth InjectParameterDataRequest
            // даёт errorID 8). Идентичность строго: pluginName="KinectVTuber",
            // pluginDeveloper="KinectVTuber Project" — иначе ВТОРОЕ окно подтверждения.
            if (!AuthenticateVts(client, cfg))
            {
                Log("FATAL: аутентификация VTS не пройдена — отправка параметров невозможна");
                client.Dispose();
                return 1;
            }

            // Валидация таблицы mapping по трекинг-входам (иначе errorID 453 на Live2D-именах).
            ValidateMappingInputs(client, mapping);

            BlendshapeEngine engine = new BlendshapeEngine();
            engine.SetSmoothing(cfg.SmoothAlpha, engine.SmoothingReleaseAlpha, cfg.DeadZone);
            engine.MirrorLR = cfg.MirrorLR;
            if (!cfg.MirrorLR) Log("run: --no-swap — отзеркаливание L/R ОТКЛЮЧЕНО");
            string calibPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
            if (File.Exists(calibPath))
            {
                bool loaded = engine.Calib.Load(calibPath);
                if (loaded) Log("калибровка загружена: " + calibPath);
                else Log("WARN: calibration.json не разобран — работаем без калибровки");
            }
            else
            {
                Log("NOTE: calibration.json не найден — выполните --calibrate");
            }

            KinectFaceTracker tracker = new KinectFaceTracker();
            if (rgb != null) tracker.RgbFrameArrived += rgb.Enqueue;
            // Реальный трекер: SensorAvailable выставляется только в Start(),
            // при отсутствии сенсора Start() бросает InvalidOperationException.
            try { tracker.Start(); }
            catch (Exception ex)
            {
                Log("FATAL: не удалось запустить трекер Kinect: " + ex.Message);
                client.Dispose();
                return 1;
            }
            // Тот же race-фикс, что и в --calibrate (лид, 16.12.2026): Open() не ждёт
            // готовности сенсора (IsAvailable приходит event'ом через ~1-2 c).
            if (!tracker.WaitForAvailable(10000))
            {
                tracker.Stop();
                Log("FATAL: SensorAvailable=False после ожидания 10 c — Kinect недоступен. Проверьте USB 3.0, драйвер 2.2, что сенсор не занят другим приложением.");
                client.Dispose();
                return 1;
            }

            if (rgb != null) rgb.Start();
            tracker.FaceFrame += delegate(FaceInput input) { PipelineHelpers.OnFaceFrame(state, input); };

            CancellationTokenSource stopping = new CancellationTokenSource();
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                Log("Ctrl+C: остановка...");
                stopping.Cancel();
            };

            int periodMs = Math.Max(1, 1000 / Math.Max(1, cfg.RateHz));
            Log("отправка в VTS ~" + cfg.RateHz + " Гц (период " + periodMs + " мс)");

            string eyeDiagPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "eye_diag.log");
            StreamWriter eyeDiag = null;
            try
            {
                eyeDiag = new StreamWriter(eyeDiagPath, false, new UTF8Encoding(false)) { AutoFlush = true };
                eyeDiag.WriteLine("t_s rawL rawR openL openR gazeX gazeY");
            }
            catch { eyeDiag = null; }
            int diagN = 0;

            Task hud = Task.Run(new Action(delegate { HudLoop(client, state, stopping.Token); }));
            EmotionDetector emotions = cfg.Emotions ? new EmotionDetector() : null;
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    FaceInput input = PipelineHelpers.TakeInput(state);
                    if (input != null)
                    {
                        List<KeyValuePair<string, double>> list = PipelineHelpers.ProcessInput(
                            client, mapping, engine, emotions, state, input);
                        if (list == null) { Thread.Sleep(periodMs); continue; }
                        FaceChannels channels;
                        lock (state.Sync) { channels = state.LatestChannels; }
                        diagN++;
                        if (eyeDiag != null && diagN % 3 == 0 && input.FaceTracked &&
                            input.AnimWeights != null && input.AnimWeights.Length > 12)
                        {
                            eyeDiag.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "{0:F1} {1:F2} {2:F2} {3:F2} {4:F2} {5:F2} {6:F2}",
                                PipelineHelpers.NowMs / 1000.0,
                                input.AnimWeights[11], input.AnimWeights[12],
                                channels.EyeLOpen, channels.EyeROpen, channels.GazeX, channels.GazeY));
                        }
                        PipelineHelpers.SendIfNeeded(cfg, client, state, list, input.FaceTracked);
                    }
                    else
                    {
                        List<KeyValuePair<string, double>> cached;
                        bool faceFound;
                        lock (state.Sync)
                        {
                            cached = state.LastParameterList;
                            faceFound = state.LastFaceFound;
                        }
                        PipelineHelpers.SendIfNeeded(cfg, client, state, cached, faceFound);
                    }
                    Thread.Sleep(periodMs);
                }
            }
            finally
            {
                try { stopping.Cancel(); } catch { }
                // Дождаться HUD-потока, чтобы он не трогал уже освобождённый клиент.
                try { hud.Wait(1000); } catch { }
                // Закрыть diag-лог (AutoFlush, но dispose обязателен — иначе ручка утекает).
                try { if (eyeDiag != null) eyeDiag.Dispose(); } catch { }
                tracker.Stop();
                if (rgb != null) rgb.Dispose();
                Log("трекер остановлен; кадров: " + state.FrameCount + ", отправок: " + state.SentCount);
                client.Dispose();
                Log("VTS-клиент закрыт");
            }
            return 0;
        }

        // ================= сессия пайплайна (общая для --gui; --run пока с собственным циклом) =================
        internal class Session {
            public AppConfig Cfg;
            public ParameterMapping Mapping;
            public VtsClient Client;
            public BlendshapeEngine Engine;
            public KinectFaceTracker Tracker;
            public EmotionDetector Emotions;
            public RunState State = new RunState();
            public CancellationTokenSource Stopping = new CancellationTokenSource();
            public Task VtsTask;
        }

        static void AbortSession(Session s)
        {
            if (s == null) return;
            try { s.Stopping.Cancel(); } catch { }
            if (s.VtsTask != null)
            {
                try { s.VtsTask.Wait(1000); } catch { }
            }
            if (s.Tracker != null)
            {
                try { s.Tracker.Stop(); } catch { }
            }
            if (s.State.Rgb != null)
            {
                try { s.State.Rgb.Dispose(); } catch { }
            }
            if (s.Client != null)
            {
                try { s.Client.Dispose(); } catch { }
            }
        }

        static Session StartSession(AppConfig cfg)
        {
            Session s = new Session();
            try
            {
            if (cfg.RgbEnabled)
            {
                s.State.Rgb = new RgbFaceClient();
                s.State.Rgb.Host = cfg.RgbHost;
                s.State.Rgb.Port = cfg.RgbPort;
                s.State.Rgb.MirrorLR = cfg.MirrorLR;
                s.State.Rgb.MatrixHeadEnabled = cfg.RgbMatrixHead;
                s.State.Rgb.MatrixPositionEnabled = cfg.RgbMatrixPosition;
                s.State.Rgb.HeadSensitivity = cfg.RgbHeadSensitivity;
                s.State.Rgb.RgbSmoothing = cfg.RgbSmoothing;
                string rgbCalibPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rgb-calibration.txt");
                if (File.Exists(rgbCalibPath))
                {
                    if (s.State.Rgb.LoadCalibration(rgbCalibPath)) Log("RGB neutral calibration loaded: " + rgbCalibPath);
                    else Log("WARN: RGB calibration file is invalid: " + rgbCalibPath);
                }
                s.State.Rgb.Start();
            }
            s.Cfg = cfg;
            s.Mapping = ParameterMapping.Load(cfg.ConfigPath);
            Log("gui: таблица mapping загружена, записей: " + s.Mapping.Entries.Count);

            s.Client = new VtsClient();
            s.Client.OnError += delegate(string err) { Log("VTS: " + err); };
            // Аудит C-1: auth привязан к WS-сессии — после реконнекта аутентифицируемся заново.
            s.Client.OnReconnected += delegate {
                lock (s.State.Sync) { s.State.LastSent = null; s.State.LastFullMs = 0; s.State.LastFullResendMs = 0; }
                Log("VTS: реконнект — повторяю аутентификацию сессии");
                AuthenticateVts(s.Client, cfg);
            };
            bool connected = s.Client.ConnectAsync(cfg.VtsUrl).Wait(4000);
            if (connected && s.Client.IsConnected)
            {
                Log("VTS подключён: " + cfg.VtsUrl);
                if (!AuthenticateVts(s.Client, cfg))
                    Log("WARN: аутентификация VTS не пройдена — отправка параметров заблокирована");
                else
                    ValidateMappingInputs(s.Client, s.Mapping);
            }
            if (!s.Client.IsAuthenticated)
            {
                //GUI не падает при офлайн VTS. Retry выполняет только connect/auth;
                // валидация mapping уже выполнена до запуска pipeline, чтобы не мутировать список во время итерации.
                Log("VTS не аутентифицирован (" + cfg.VtsUrl + ") — ретрай connect/auth в фоне каждые 5 с");
                s.VtsTask = Task.Run(new Action(delegate {
                    Session rs = s;
                    while (!rs.Stopping.IsCancellationRequested && !rs.Client.IsAuthenticated)
                    {
                        Thread.Sleep(5000);
                        if (rs.Stopping.IsCancellationRequested) break;
                        try
                        {
                            if (!rs.Client.IsConnected) rs.Client.ConnectAsync(rs.Cfg.VtsUrl).Wait(4000);
                            if (rs.Client.IsConnected && !rs.Client.IsAuthenticated)
                            {
                                if (AuthenticateVts(rs.Client, rs.Cfg))
                                    Log("VTS подключён и аутентифицирован (ретрай)");
                                else
                                    Log("WARN: аутентификация VTS не пройдена, повтор через 5 с");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log("WARN: ошибка retry VTS: " + ex.Message);
                        }
                    }
                }));
            }

            s.Engine = new BlendshapeEngine();
            s.Engine.SetSmoothing(cfg.SmoothAlpha, s.Engine.SmoothingReleaseAlpha, cfg.DeadZone);
            s.Engine.MirrorLR = cfg.MirrorLR;
            s.Emotions = cfg.Emotions ? new EmotionDetector() : null;
            string calibPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
            if (File.Exists(calibPath))
            {
                bool loaded = s.Engine.Calib.Load(calibPath);
                if (loaded) Log("калибровка загружена: " + calibPath);
                else Log("WARN: calibration.json не разобран — работаем без калибровки");
            }
            else
            {
                Log("NOTE: calibration.json не найден — кнопка «Калибровать» в окне");
            }

            s.Tracker = new KinectFaceTracker();
            if (s.State.Rgb != null) s.Tracker.RgbFrameArrived += s.State.Rgb.Enqueue;
            try { s.Tracker.Start(); }
            catch (Exception ex)
            {
                Log("FATAL: не удалось запустить трекер Kinect: " + ex.Message);
                AbortSession(s);
                return null;
            }
            if (!s.Tracker.WaitForAvailable(10000))
            {
                Log("FATAL: SensorAvailable=False после ожидания 10 c — Kinect недоступен.");
                AbortSession(s);
                return null;
            }
            return s;
            }
            catch
            {
                AbortSession(s);
                throw;
            }
        }

        static void PipelineLoop(Session s)
        {
            AppConfig cfg = s.Cfg;
            RunState state = s.State;
            CancellationTokenSource stopping = s.Stopping;

            s.Tracker.FaceFrame += delegate(FaceInput input) { PipelineHelpers.OnFaceFrame(state, input); };

            int periodMs = Math.Max(1, 1000 / Math.Max(1, cfg.RateHz));
            Log("отправка в VTS ~" + cfg.RateHz + " Гц (период " + periodMs + " мс)");
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    FaceInput input = PipelineHelpers.TakeInput(state);
                    if (input != null)
                    {
                        List<KeyValuePair<string, double>> list = PipelineHelpers.ProcessInput(
                            s.Client, s.Mapping, s.Engine, s.Emotions, state, input);
                        if (list == null) { Thread.Sleep(periodMs); continue; }
                        PipelineHelpers.SendIfNeeded(cfg, s.Client, state, list, input.FaceTracked);
                    }
                    else
                    {
                        List<KeyValuePair<string, double>> cached;
                        bool faceFound;
                        lock (state.Sync)
                        {
                            cached = state.LastParameterList;
                            faceFound = state.LastFaceFound;
                        }
                        PipelineHelpers.SendIfNeeded(cfg, s.Client, state, cached, faceFound);
                    }
                    Thread.Sleep(periodMs);
                }
            }
            finally
            {
                try { stopping.Cancel(); } catch { }
                s.Tracker.Stop();
                if (state.Rgb != null) state.Rgb.Dispose();
                Log("трекер остановлен; кадров: " + state.FrameCount + ", отправок: " + state.SentCount);
                s.Client.Dispose();
                Log("VTS-клиент закрыт");
            }
        }

        // ================= --gui =================
        static int RunGui(AppConfig cfg)
        {
            Session s = null;
            Task<Session> init = null;
            Task loop = null;
            TuneForm form = null;
            Form splash = null;
            bool startupCancelled = false;
            try
            {
                splash = new Form();
                splash.Text = "KinectVTuber — запуск";
                splash.FormBorderStyle = FormBorderStyle.FixedDialog;
                splash.Width = 420;
                splash.Height = 120;
                splash.StartPosition = FormStartPosition.CenterScreen;
                Label label = new Label();
                label.Text = "Инициализация Kinect и VTube Studio...";
                label.Dock = DockStyle.Fill;
                splash.Controls.Add(label);
                splash.FormClosing += delegate(object sender, FormClosingEventArgs e) { startupCancelled = true; };
                splash.Show();

                Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    if (form != null)
                    {
                        s.Stopping.Cancel();
                        try { form.BeginInvoke(new Action(delegate { form.Close(); })); }
                        catch { Application.Exit(); }
                    }
                    else
                    {
                        startupCancelled = true;
                        if (splash != null && splash.IsHandleCreated)
                        {
                            try { splash.BeginInvoke(new Action(delegate { splash.Close(); })); }
                            catch { Application.Exit(); }
                        }
                        else Application.Exit();
                    }
                };

                init = Task.Run(new Func<Session>(delegate { return StartSession(cfg); }));
                while (!init.IsCompleted)
                {
                    if (startupCancelled)
                    {
                        splash.Close();
                        return 1;
                    }
                    Application.DoEvents();
                    Thread.Sleep(50);
                }
                splash.Close();
                s = init.Result;
                if (s == null) return 1;

                loop = Task.Run(new Action(delegate { PipelineLoop(s); }));
                form = new TuneForm(cfg, s);
                Application.Run(form);
                return 0;
            }
            catch (Exception ex)
            {
                Log("FATAL GUI: " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
            finally
            {
                if (startupCancelled && init != null && !init.IsCompleted)
                {
                    try { init.Wait(1000); } catch { }
                }
                if (s != null)
                {
                    s.Stopping.Cancel();
                    if (loop != null)
                    {
                        try { loop.Wait(3000); } catch { }
                    }
                    AbortSession(s);
                }
                if (splash != null && !splash.IsDisposed) splash.Close();
            }
        }

        // HUD: ключевые каналы + статус VTS, 2 Гц
        static void HudLoop(VtsClient client, RunState state, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try { token.WaitHandle.WaitOne(500); }
                catch { break; }
                if (token.IsCancellationRequested) break;
                FaceChannels ch;
                bool hasCh;
                int frames, sent;
                FaceInput inp;
                int parameterCount;
                lock (state.Sync)
                {
                    ch = state.LatestChannels;
                    hasCh = state.HasChannels;
                    frames = state.FrameCount;
                    sent = state.SentCount;
                    inp = state.LatestInput;
                    parameterCount = state.LastParameterList == null ? 0 : state.LastParameterList.Count;
                }
                string vtsStatus = !client.IsConnected ? "DISCONNECTED" :
                    (client.IsAuthenticated ? "authenticated" : "CONNECTING/AUTH");
                StringBuilder sb = new StringBuilder();
                sb.Append("[HUD] ");
                if (hasCh)
                {
                    sb.Append("yaw=").Append(ch.HeadYawDeg.ToString("F1"))
                      .Append(" pitch=").Append(ch.HeadPitchDeg.ToString("F1"))
                      .Append(" roll=").Append(ch.HeadRollDeg.ToString("F1"))
                      .Append(" z=").Append((inp != null ? inp.HeadZ : 0.0).ToString("F2"))
                      .Append(" | eyeL=").Append(ch.EyeLOpen.ToString("F2"))
                      .Append(" eyeR=").Append(ch.EyeROpen.ToString("F2"))
                      .Append(" mouth=").Append(ch.MouthOpen.ToString("F2"))
                      .Append(" smile=").Append(ch.MouthSmile.ToString("F2"))
                      .Append(" | frames=").Append(frames)
                      .Append(" sent=").Append(sent);
                }
                else
                {
                    sb.Append("(нет кадров) frames=").Append(frames).Append(" sent=").Append(sent);
                }
                sb.Append(" | VTS: ").Append(vtsStatus);
                if (state.Rgb != null)
                    sb.Append(" | RGB results=").Append(state.Rgb.ResultCount)
                      .Append(" applied=").Append(state.Rgb.ApplyCount)
                      .Append(" blinkL=").Append(state.Rgb.LastBlinkL.ToString("F2"))
                      .Append(" blinkR=").Append(state.Rgb.LastBlinkR.ToString("F2"))
                      .Append(" face=").Append(state.Rgb.LastFaceFound ? "1" : "0")
                      .Append(" latchL=").Append(state.Rgb.LastLatchedL ? "1" : "0")
                      .Append(" latchR=").Append(state.Rgb.LastLatchedR ? "1" : "0")
                      .Append(" pose=").Append(state.Rgb.LastPoseFound ? "1" : "0")
                      .Append(" hands=").Append(state.Rgb.LastHandFoundL ? "L" : "-")
                      .Append(state.Rgb.LastHandFoundR ? "R" : "-")
                      .Append(" open=").Append(state.Rgb.LastHandLeftOpen.ToString("F2"))
                      .Append(" arm=").Append(state.Rgb.LastArmUpperLeftY.ToString("F1"))
                      .Append(" rgbCal=").Append(state.Rgb.CalibrationReady ? "1" : "0")
                      .Append(" interp=").Append(state.Rgb.InterpolatedCount)
                      .Append(" dup=").Append(state.Rgb.DuplicateCount)
                      .Append(" params=").Append(parameterCount);
                Log(sb.ToString());
            }
        }
    }
}
