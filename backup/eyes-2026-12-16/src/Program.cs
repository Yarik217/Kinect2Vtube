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
        // Ползунки глаз по умолчанию (секция "eyes" config.json; GUI --gui пишет сюда же):
        public double EyeDead = 0.15;
        public double EyeFull = 0.55;
        public double BlinkThresh = 0.35;
        public double EyeGain = 1.0;
        // Комбо-детектор эмоций -> хоткеи модели (RESEARCH.md 16.12.2026).
        public bool Emotions = true;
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
                    cfg.EyeDead = eyes.GetDouble("dead", cfg.EyeDead);
                    cfg.EyeFull = eyes.GetDouble("full", cfg.EyeFull);
                    cfg.BlinkThresh = eyes.GetDouble("blinkThreshold", cfg.BlinkThresh);
                    cfg.EyeGain = eyes.GetDouble("gain", cfg.EyeGain);
                    cfg.MirrorLR = eyes.GetBool("mirror", eyes.GetBool("swap", cfg.MirrorLR));
                }
                JsonValue emo = cfg.Root["emotions"];
                if (emo != null) cfg.Emotions = emo.GetBool("enabled", cfg.Emotions);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("WARN: config.json не разобран (" + ex.Message + "), используем дефолты");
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
    }

    static class Program
    {
        static void Log(string msg)
        {
            Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg);
        }

        static void PrintHelp()
        {
            Console.WriteLine();
            Console.WriteLine("KinectVTuber — трекер лица Kinect -> VTube Studio (WebSocket API)");
            Console.WriteLine();
            Console.WriteLine("Использование: KinectVTuber.exe [режим]");
            Console.WriteLine("  --selftest-vts   подключиться к VTS, запросить state (работает");
            Console.WriteLine("                   без авторизации), напечатать ответ, отключиться");
            Console.WriteLine("  --calibrate      запустить трекер, собрать baseline-калибровку,");
            Console.WriteLine("                   сохранить calibration.json рядом с exe");
            Console.WriteLine("  --run            полный конвейер (сначала аутентификация VTS:");
            Console.WriteLine("                   возможно окно подтверждения на экране); Ctrl+C — стоп");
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
            if (mode.Length == 0) { PrintHelp(); return 0; }

            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            AppConfig cfg = AppConfig.Load(configPath);
            cfg.MirrorLR = !noSwap;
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
                Log("state response: " + (stateDone ? SafeResult(stateTask) : "(таймаут)"));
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
            if (tokenResponse != null && tokenResponse.Contains("\"errorID\":51"))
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
            // Пер-модельная миграция бровей: akari слушает только "Brows" (RESEARCH.md).
            if (names.Contains("Brows") && !names.Contains("BrowLeftY"))
            {
                ParameterMapping.MigrateBrowsToSingleInput(mapping);
                Log("inputs: модель не слушает BrowLeftY/R — брови переведены на единый вход Brows (avg)");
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

        // ================= --calibrate =================
        static int Calibrate(AppConfig cfg)
        {
            KinectFaceTracker tracker = new KinectFaceTracker();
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
            bool faceTracked = false;
            tracker.FaceFrame += delegate(FaceInput input) { if (input.FaceTracked) faceTracked = true; };
            Log("calibrate: предфаза — смотрите на сенсор, ждём захват лица...");
            Stopwatch sw0 = Stopwatch.StartNew();
            while (!faceTracked && sw0.ElapsedMilliseconds < 20000)
                Thread.Sleep(100);
            if (!faceTracked)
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

            // Этап 2: калибровка глаз — максимум полного закрытия на каждый глаз.
            // Движок берёт его как «полное закрытие», а нейтральный шум этапа 1 — как мёртвую зону.
            Log("calibrate: ЭТАП 2 — закройте ОБА глаза полностью, держите 3 с, повторите 2-3 раза");
            calib.BeginEyeCapture(150);
            // Отдельный handler на UpdateEye НЕ вешаем: Calibration.Update сам
            // маршрутизирует кадры в UpdateEye во время этапа 2 (иначе двойной учёт).
            Stopwatch sw2 = Stopwatch.StartNew();
            while (calib.EyeCapturing && sw2.ElapsedMilliseconds < 30000)
            {
                Thread.Sleep(500);
                Log("calibrate: сбор глаз... maxL=" + calib.EyeMaxL.ToString("F2") +
                    " maxR=" + calib.EyeMaxR.ToString("F2"));
            }
            if (calib.EyeFullL <= 0.05 || calib.EyeFullR <= 0.05)
                Log("calibrate: WARNING — этап 2 не собрал полное закрытие (максималы ~0); движок будет использовать дефолтное окно глаз");
            else
                Log("calibrate: окно глаз откалибровано: L noise=" + calib.EyeNoiseL.ToString("F2") +
                    " full=" + calib.EyeFullL.ToString("F2") + ", R noise=" + calib.EyeNoiseR.ToString("F2") +
                    " full=" + calib.EyeFullR.ToString("F2"));

            tracker.Stop();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "calibration.json");
            calib.Save(path);
            Log("calibrate: калибровка сохранена: " + path);
            return 0;
        }

        // ================= --run =================
        static int RunPipeline(AppConfig cfg)
        {
            ParameterMapping mapping = ParameterMapping.Load(cfg.ConfigPath);
            Log("run: таблица mapping загружена, записей: " + mapping.Entries.Count);

            VtsClient client = new VtsClient();
            client.OnError += delegate(string err) { Log("VTS: " + err); };
            // Аудит C-1: auth привязан к WS-сессии — после реконнекта аутентифицируемся
            // заново (сохранённый токен валиден между сессиями, без popup).
            client.OnReconnected += delegate {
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
            engine.MirrorLR = cfg.MirrorLR;
            // Аудит C-2: --run обязан читать секцию "eyes" config.json (сохранённую из GUI).
            engine.EyeCloseDead = cfg.EyeDead;
            engine.EyeCloseFull = cfg.EyeFull;
            engine.BlinkClosedThreshold = cfg.BlinkThresh;
            engine.EyeGain = cfg.EyeGain;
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

            RunState state = new RunState();
            tracker.FaceFrame += delegate(FaceInput input)
            {
                lock (state.Sync) { state.LatestInput = input; }
            };

            CancellationTokenSource stopping = new CancellationTokenSource();
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                Log("Ctrl+C: остановка...");
                stopping.Cancel();
            };

            int periodMs = Math.Max(1, 1000 / Math.Max(1, cfg.RateHz));
            Log("отправка в VTS ~" + cfg.RateHz + " Гц (период " + periodMs + " мс)");

            // Диагностика глаз: строка раз в ~с в eye_diag.log (сырые веса -> окно ->
            // открытость -> blink). Позволяет отличить «трекер не видит закрытие»
            // от «окно мимо сигнала» и от «VTS не применяет».
            string eyeDiagPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "eye_diag.log");
            StreamWriter eyeDiag = null;
            try
            {
                eyeDiag = new StreamWriter(eyeDiagPath, false, new UTF8Encoding(false)) { AutoFlush = true };
                eyeDiag.WriteLine("t_s rawL rawR offL offR calL calR winL winR openL openR blink hold gazeX gazeY");
            }
            catch { eyeDiag = null; }
            int diagN = 0;

            Task hud = Task.Run(new Action(delegate { HudLoop(client, state, stopping.Token); }));

            EmotionDetector emotions = cfg.Emotions ? new EmotionDetector() : null;
            // VTS откатывает параметр, если он не пересылался >= 1 раз/сек
            // (RESEARCH.md): принудительный полный resend каждые 900 мс.
            long lastFullMs = 0;
            Dictionary<string, double> lastSent = null;
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    if (!client.IsConnected) { Thread.Sleep(200); continue; }
                    FaceInput input;
                    lock (state.Sync) { input = state.LatestInput; }
                    if (input != null)
                    {
                        FaceChannels channels = engine.Process(input);
                        List<KeyValuePair<string, double>> list = mapping.BuildParameterList(channels, input);
                        if (emotions != null)
                        {
                            string emo = emotions.Update(channels, Environment.TickCount);
                            if (emo != null)
                            {
                                if (emo.Length == 0) client.TriggerHotkey(emotions.ResetHotkey);
                                else client.TriggerHotkey(emo);
                            }
                        }

                        diagN++;
                        if (eyeDiag != null && diagN % 3 == 0 && input.FaceTracked &&
                            input.AnimWeights != null &&
                            input.AnimWeights.Length > 12)
                        {
                            double rwL = input.AnimWeights[11];
                            double rwR = input.AnimWeights[12];
                            double offL = engine.Calib.GetOffset(11);
                            double offR = engine.Calib.GetOffset(12);
                            eyeDiag.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "{0:F1} {1:F2} {2:F2} {3:F2} {4:F2} {5:F2} {6:F2} {7:F2}..{8:F2} {9:F2}..{10:F2} {11:F2} {12:F2} {13} {14:F0} {15:F2} {16:F2}",
                                Environment.TickCount / 1000.0, rwL, rwR, offL, offR,
                                rwL - offL, rwR - offR,
                                engine.WinDeadL, engine.WinFullL, engine.WinDeadR, engine.WinFullR,
                                channels.EyeLOpen, channels.EyeROpen,
                                channels.BlinkFlag ? 1 : 0,
                                engine.IsBlinkHold ? 1 : 0,
                                channels.GazeX, channels.GazeY));
                        }

                        bool changed = true;
                        if (cfg.SkipUnchanged && lastSent != null)
                        {
                            changed = list.Count != lastSent.Count;
                            if (!changed)
                            {
                                foreach (KeyValuePair<string, double> kv in list)
                                {
                                    double oldVal;
                                    if (!lastSent.TryGetValue(kv.Key, out oldVal) ||
                                        Math.Abs(kv.Value - oldVal) > cfg.Epsilon)
                                    {
                                        changed = true;
                                        break;
                                    }
                                }
                            }
                        }
                        long nowMs = Environment.TickCount;
                        if (nowMs - lastFullMs >= 900) changed = true;

                        if (changed)
                        {
                            try
                            {
                                client.SetParameters(list, input.FaceTracked);
                                lock (state.Sync) { state.SentCount++; }
                                Dictionary<string, double> snap = new Dictionary<string, double>();
                                foreach (KeyValuePair<string, double> kv in list) snap[kv.Key] = kv.Value;
                                lastSent = snap;
                                lastFullMs = nowMs;
                            }
                            catch (Exception ex)
                            {
                                Log("ошибка отправки в VTS: " + ex.Message);
                            }
                        }
                        lock (state.Sync)
                        {
                            state.LatestChannels = channels;
                            state.HasChannels = true;
                            state.FrameCount++;
                        }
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
        }

        static Session StartSession(AppConfig cfg)
        {
            Session s = new Session();
            s.Cfg = cfg;
            s.Mapping = ParameterMapping.Load(cfg.ConfigPath);
            Log("gui: таблица mapping загружена, записей: " + s.Mapping.Entries.Count);

            s.Client = new VtsClient();
            s.Client.OnError += delegate(string err) { Log("VTS: " + err); };
            // Аудит C-1: auth привязан к WS-сессии — после реконнекта аутентифицируемся заново.
            s.Client.OnReconnected += delegate {
                Log("VTS: реконнект — повторяю аутентификацию сессии");
                AuthenticateVts(s.Client, cfg);
            };
            bool connected = s.Client.ConnectAsync(cfg.VtsUrl).Wait(4000);
            if (!connected || !s.Client.IsConnected)
            {
                Log("FATAL: не удалось подключиться к VTS (" + cfg.VtsUrl + ")");
                s.Client.Dispose();
                return null;
            }
            Log("VTS подключён: " + cfg.VtsUrl);
            if (!AuthenticateVts(s.Client, cfg))
            {
                Log("FATAL: аутентификация VTS не пройдена — отправка параметров невозможна");
                s.Client.Dispose();
                return null;
            }
            ValidateMappingInputs(s.Client, s.Mapping);

            s.Engine = new BlendshapeEngine();
            s.Engine.MirrorLR = cfg.MirrorLR;
            s.Engine.EyeCloseDead = cfg.EyeDead;
            s.Engine.EyeCloseFull = cfg.EyeFull;
            s.Engine.BlinkClosedThreshold = cfg.BlinkThresh;
            s.Engine.EyeGain = cfg.EyeGain;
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
            try { s.Tracker.Start(); }
            catch (Exception ex)
            {
                Log("FATAL: не удалось запустить трекер Kinect: " + ex.Message);
                s.Client.Dispose();
                return null;
            }
            if (!s.Tracker.WaitForAvailable(10000))
            {
                s.Tracker.Stop();
                Log("FATAL: SensorAvailable=False после ожидания 10 c — Kinect недоступен.");
                s.Client.Dispose();
                return null;
            }
            return s;
        }

        static void PipelineLoop(Session s)
        {
            AppConfig cfg = s.Cfg;
            RunState state = s.State;
            CancellationTokenSource stopping = s.Stopping;

            s.Tracker.FaceFrame += delegate(FaceInput input)
            {
                lock (state.Sync) { state.LatestInput = input; }
            };

            int periodMs = Math.Max(1, 1000 / Math.Max(1, cfg.RateHz));
            Log("отправка в VTS ~" + cfg.RateHz + " Гц (период " + periodMs + " мс)");

            Dictionary<string, double> lastSent = null;
            // VTS откатывает параметр без пересылки >= 1 раз/сек — полный resend 900 мс.
            long lastFullMs = 0;
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    if (!s.Client.IsConnected) { Thread.Sleep(200); continue; }
                    FaceInput input;
                    lock (state.Sync) { input = state.LatestInput; }
                    if (input != null)
                    {
                        FaceChannels channels = s.Engine.Process(input);
                        List<KeyValuePair<string, double>> list = s.Mapping.BuildParameterList(channels, input);
                        if (s.Emotions != null)
                        {
                            string emo = s.Emotions.Update(channels, Environment.TickCount);
                            if (emo != null)
                            {
                                if (emo.Length == 0) s.Client.TriggerHotkey(s.Emotions.ResetHotkey);
                                else s.Client.TriggerHotkey(emo);
                            }
                        }

                        bool changed = true;
                        if (cfg.SkipUnchanged && lastSent != null)
                        {
                            changed = list.Count != lastSent.Count;
                            if (!changed)
                            {
                                foreach (KeyValuePair<string, double> kv in list)
                                {
                                    double oldVal;
                                    if (!lastSent.TryGetValue(kv.Key, out oldVal) ||
                                        Math.Abs(kv.Value - oldVal) > cfg.Epsilon)
                                    {
                                        changed = true;
                                        break;
                                    }
                                }
                            }
                        }
                        long nowMs = Environment.TickCount;
                        if (nowMs - lastFullMs >= 900) changed = true;

                        if (changed)
                        {
                            try
                            {
                                s.Client.SetParameters(list, input.FaceTracked);
                                lock (state.Sync) { state.SentCount++; }
                                Dictionary<string, double> snap = new Dictionary<string, double>();
                                foreach (KeyValuePair<string, double> kv in list) snap[kv.Key] = kv.Value;
                                lastSent = snap;
                                lastFullMs = nowMs;
                            }
                            catch (Exception ex)
                            {
                                Log("ошибка отправки в VTS: " + ex.Message);
                            }
                        }
                        lock (state.Sync)
                        {
                            state.LatestChannels = channels;
                            state.HasChannels = true;
                            state.FrameCount++;
                        }
                    }
                    Thread.Sleep(periodMs);
                }
            }
            finally
            {
                try { stopping.Cancel(); } catch { }
                s.Tracker.Stop();
                Log("трекер остановлен; кадров: " + state.FrameCount + ", отправок: " + state.SentCount);
                s.Client.Dispose();
                Log("VTS-клиент закрыт");
            }
        }

        // ================= --gui =================
        static int RunGui(AppConfig cfg)
        {
            Session s = StartSession(cfg);
            if (s == null) return 1;
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                s.Stopping.Cancel();
            };
            Task loop = Task.Run(new Action(delegate { PipelineLoop(s); }));
            TuneForm form = new TuneForm(cfg, s);
            try { Application.Run(form); }
            finally
            {
                s.Stopping.Cancel();
                try { loop.Wait(3000); } catch { }
            }
            return 0;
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
                lock (state.Sync)
                {
                    ch = state.LatestChannels;
                    hasCh = state.HasChannels;
                    frames = state.FrameCount;
                    sent = state.SentCount;
                    inp = state.LatestInput;
                }
                string vtsStatus = client.IsConnected ? "connected" : "DISCONNECTED";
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
                      .Append(ch.BlinkFlag ? " [BLINK]" : "")
                      .Append(" | frames=").Append(frames)
                      .Append(" sent=").Append(sent);
                }
                else
                {
                    sb.Append("(нет кадров) frames=").Append(frames).Append(" sent=").Append(sent);
                }
                sb.Append(" | VTS: ").Append(vtsStatus);
                Log(sb.ToString());
            }
        }
    }
}
