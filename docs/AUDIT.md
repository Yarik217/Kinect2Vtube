# АУДИТ src\ — KinectVTuber

> **ИСТОРИЧЕСКИЙ АУДИТ (16.12.2026).** Многие пункты уже исправлены или относятся к
> удалённому eye pipeline. Актуальный аудит и исправления — 21.12.2026; используйте
> текущий `src` и `README.md` как источник истины.

Дата: 16.12.2026. Агент: auditor (код-ревью). Режим: только чтение; исходники не изменялись.
Охвачено: `src\Program.cs`, `src\Mapping.cs`, `src\capture\{KinectFaceTracker,FaceInput}.cs`,
`src\engine\{BlendshapeEngine,Calibration,Smoothing,FaceChannels}.cs`, `src\vts\{VtsClient,Json}.cs`,
`src\gui\TuneForm.cs`, `build.ps1`. Кросс-проверка: `docs\VTS_PROTOCOL.md`, `tools\GateTest.cs`, `src\config.json`.

Формат пункта: **Файл:строки — суть. Почему это баг/утечка. Фикс.**

---

## КРИТИЧЕСКИЕ

### C-1. Реконнект WebSocket НЕ повторяет аутентификацию — трекing умирает молча
`src\vts\VtsClient.cs:206-241` (ReceiveLoopAsync.finally → ScheduleReconnect → ReconnectLoopAsync),
`src\Program.cs:505` ("авто-реконнект включён").

**Суть.** Аутентификация VTS привязана к WebSocket-сессии (docs\VTS_PROTOCOL.md §3, п.4:
«разрыв соединения = потеря auth»). При обрыве (перезапуск VTS, suspend сети, Wi-Fi роуминг)
`ReconnectLoopAsync` создаёт НОВЫЙ ClientWebSocket и новый receive-loop, но `AuthenticationRequest`
не повторяется. Все последующие `InjectParameterDataRequest` получают errorID 8 (RequestRequiresAuthetication)
до самого конца процесса.

**Почему критично.** Любой сетевой морганий убивает трекер молча: пайплайн продолжает слать 30 Гц,
каждый кадр ловит `InvalidOperationException`/APIError в лог, модель замирает. Пользователь не получит
ни popup, ни сообщения «нужна переавторизация» — только ливень ошибок в консоль.

**Фикс.** Добавить событие успешного реконнекта и переавторизацию по сохранённому токену:

```csharp
// VtsClient.cs
public event Action OnReconnected;   // выстрел после успешного ConnectAsync в ReconnectLoopAsync

// в ReconnectLoopAsync, после "_receiveTask = ReceiveLoopAsync(ws);":
Action h = OnReconnected;
if (h != null) h();

// Program.cs: храните токен в поле RunPipeline/Session и в обработчике:
client.OnReconnected += delegate {
    string tok = TryReadSavedToken();           // vts-token.txt
    if (tok != null)
    {
        Task<string> t = client.AuthenticateAsync(tok, cfg.PluginName, cfg.PluginDeveloper);
        // fire-and-forget с логом; при отказе — STEP 1 popup-флоу (AuthenticateVts)
    }
    Log("VTS: реконнект, повторная аутентификация запущена");
};
```
Плюс в пайплайне: при errorID 8 один раз запустить `AuthenticateVts` (с сохранённым токеном — без popup).

---

### C-2. Режим `--run` игнорирует секцию "eyes" (и "smoothing") config.json
`src\Program.cs:520-533` (RunPipeline: создаёт engine, ставит только `SwapEyeWeights` и загрузку Calib)
против `src\Program.cs:709-714` (StartSession для --gui: ставит `EyeCloseDead/EyeCloseFull/BlinkClosedThreshold/EyeGain`).

**Суть.** `AppConfig` читает `eyes.dead/full/blinkThreshold/gain` (Program.cs:86-94), но `RunPipeline`
никогда не применяет их к движку. В `--run` всегда работают дефолты движка
(EyeCloseDead=0.15, EyeCloseFull=0.55, BlinkClosedThreshold=0.35, EyeGain=1.0). Секция "smoothing"
(α/deadZone) не применяется нигде (помечена RESERVED, Program.cs:48-49) — это задокументировано,
а глаза — нет.

**Почему критично.** юзер настраивает окна глаз ползунками в `--gui`, жмёт «Сохранить в config.json»,
перезапускает в боевом `--run` — и все настройки глаз молча пропадают. Это прямой обман пользовательского
сценария «настроил → сохранил → запускаю боевой режим».

**Фикс.** В `RunPipeline` после `engine.SwapEyeWeights = cfg.SwapEyes;` (строка 521) добавить:

```csharp
engine.EyeCloseDead = cfg.EyeDead;
engine.EyeCloseFull = cfg.EyeFull;
engine.BlinkClosedThreshold = cfg.BlinkThresh;
engine.EyeGain = cfg.EyeGain;
```
(либо удалить дублирование и сделать один общий `ConfigureEngine(BlendshapeEngine, AppConfig)`).

---

### C-3. Потеря лица обрабатывается как «все веса = 0»: фальшивые моргания, скачки головы, засорение baseline в --gui
`src\engine\BlendshapeEngine.cs:143-214` (Process не проверяет `input.FaceTracked`),
`src\capture\KinectFaceTracker.cs:215-260` (при FaceTracked=false все поля нулевые),
`src\engine\Calibration.cs:116-139` (Update без FaceTracked-фильтра).

**Суть.** При потере лица Kinect отдаёт кадр с нулевыми весами. `Process`:
1) глаза «закрыты» (0 < 0.35) → `_eyesClosed=true`, **BlinkFlag-событие на каждый вход/выход из-за потери лица**;
2) `Mapping` по BlinkFlag обнуляет EyeOpenLeft/Right (Mapping.cs:233-234) → модель моргает при потере лица;
3) HeadX/Y/Z = 0 → `FacePositionX/Y/Z = 0` (scale 5) → голова модели дёргается в ноль;
4) в `--gui` `Calib.Update` вызывается из `Process` на ВСЕХ кадрах, включая non-tracked → при нажатии
«Калибровать» baseline усредняется с нулевыми кадрами (в `--calibrate` этот фильтр есть — Program.cs:451,
в движке его нет).

**Почему критично.** Это основной сценарий деградации (отвернулся/встал) — даёт артефакты в самом
заметном канале (моргание) и портит калибровку из GUI.

**Фикс.** В `Process` — ранний выход/удержание последнего кадра:

```csharp
public FaceChannels Process(FaceInput input) {
    FaceChannels ch = new FaceChannels();
    if (input == null) return ch;
    if (!input.FaceTracked) {
        _eyesClosed = false;                 // не копить фальшивый blink
        return ch;                            // пустые каналы; либо вернуть _lastChannels (удержание)
    }
    ...
}
```
и в `Calibration.Update` добавить `if (!input.FaceTracked) return;` (наравне с `_eyeCapturing`).
Плюс в пайплайне: при `!input.FaceTracked` слать `faceFound:false` (уже слать — Program.cs:641) и не слать
parameterValues вовсе (VTS сам сбросит вход).

---

### C-4. Моргание: BlinkFlag живёт 1 кадр, а EMA-закрытие глаза медленное (release α=0.12) — стробоскоп вместо blinked
`src\engine\BlendshapeEngine.cs:84-86` (Asymmetric для MouthOpen/EyeLOpen/EyeROpen),
`src\engine\BlendshapeEngine.cs:205-214`, `src\engine\Smoothing.cs:60` (падающий target → ReleaseAlpha),
`src\Mapping.cs:233-234` (override v=0 только на кадре BlinkFlag).

**Суть.** Когда глаза закрываются, вход EyeLOpen падает с ~1.0 к ~0.05; `Asymmetric` включает
`ReleaseAlpha=0.12` → EMA гаснет ~30 кадров (~1 с). BlinkFlag же выставляется ровно на 1 кадр, и
`Mapping` обнуляет EyeOpenLeft/Right только в этом кадре. Итог на выходе: кадр с v=0 (override),
затем кадр со smoothed ≈0.88, 0.77, … — модель вместо blinked показывает вспыхивание и плавное
«открытие» глаза за секунду. Комментарий «snappy blinks» (BlendshapeEngine.cs:84-85) описывает
противоположное поведение: attack (открытие) быстрый, а закрытие — медленное.
`tools\GateTest.cs` (тесты A/B/E) это не ловит: там движок свежий, первый кадр сидит 0 и тест
проверяет только состояние «от сразу закрытых глаз».

**Почему критично.** Моргание — самый заметный канал лица; текущая связка override+release даёт
стробоскоп и смазанное закрытие.

**Фикс (любой из):**
```csharp
// Вариант 1: override держать всё время закрытия, а не 1 кадр:
// BlendshapeEngine: добавить поле и выдавать флаг пока глаза закрыты
ch.BlinkHold = _eyesClosed;   // новое поле FaceChannels
// Mapping: if (ch.BlinkHold && (param == "EyeOpenLeft" || "EyeOpenRight")) v = 0;

// Вариант 2: для глаз убрать Asymmetric (симметричная быстрая EMA α=0.35):
_smooth[i].Asymmetric = (i == 0);   // только рот
```
Вариант 1 предпочтительнее (быстрое закрытие + мгновенный возврат к smoothed-открытию).

---

### C-5. `SendRaw` блокирует потоку-пайплайну навечно под `_sendLock` (нет таймаута, CancellationToken.None)
`src\vts\VtsClient.cs:276-287`.

**Суть.** `ws.SendAsync(...).GetAwaiter().GetResult()` без таймаута. Если TCP-сессия полуоткрыта
(VTS завис/умер, но OS не отправила RST), `SendAsync` не завершится никогда → поток `PipelineLoop`
виснет внутри `SendRaw`, держa `_sendLock`; HUD жив, лог молчит, приложение «зависло». Это же
единственная синхронная блокировка в горячем пути 30 Гц.

**Почему критично.** Детерминированный deadlock-сценарий при любом зависании сокета — а VTS
перезапускается из UI (VTS_PROTOCOL.md §5: «API может быть перезапущен из UI»).

**Фикс.**
```csharp
private void SendRaw(string json)
{
    ClientWebSocket ws = _ws;
    if (ws == null || ws.State != WebSocketState.Open)
        throw new InvalidOperationException("VTS: сокет не подключён");
    byte[] data = Encoding.UTF8.GetBytes(json);
    lock (_sendLock)
    {
        using (CancellationTokenSource cts = new CancellationTokenSource(2000))
        {
            ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, cts.Token)
              .GetAwaiter().GetResult();
        }
    }
}
```
(при отмене — бросить/пометить сокет Aborted, чтобы сработал реконнект; помнить урок §6.1 протокола:
отмена ReceiveAsync убивает сокет — здесь отменяем только Send).

---

## ВАЖНЫЕ

### W-1. `eye_diag.log`: StreamWriter никогда не освобождается
`src\Program.cs:576-582` (создание), `662-669` (finally — нет Dispose).
AutoFlush спасает данные, но файловый хендл держится до выхода процесса; в `--run` файл заблокирован
для внешних инструментов до закрытия exe. Фикс: в `finally` после `tracker.Stop()`:
```csharp
if (eyeDiag != null) { try { eyeDiag.Flush(); eyeDiag.Dispose(); } catch { } }
```

### W-2. eye_diag.log: в колонку winR печатается `WinFullL` вместо `WinFullR`
`src\Program.cs:608-615`, конкретно строка 612:
`engine.WinDeadL, engine.WinFullL, engine.WinDeadR, engine.WinFullL` — 8-й аргумент дублирует WinFullL.
Диагностика глаз врёт про правый глаз (а это главный объект отладки). Фикс: `engine.WinFullR`.

### W-3. `Environment.TickCount` (int, wrap ~24.9 суток) ломает blink-debounce
`src\capture\KinectFaceTracker.cs:216` (`input.TimestampMs = Environment.TickCount`),
`src\engine\BlendshapeEngine.cs:208` (`now - _lastBlinkMs >= BlinkDebounceMs`).
После wrap `now < _lastBlinkMs` → разница отрицательна → blink подавляется почти сутками.
Стриминг-сессии > 24.9 дней реальны. Фикс: монотонный источник:
```csharp
// KinectFaceTracker:
private static readonly Stopwatch _sw = Stopwatch.StartNew();
... input.TimestampMs = _sw.ElapsedMilliseconds;
```
(long в FaceInput уже подходит; Smoother.Process nowMs не использует — см. W-4.)

### W-4. Гонки состояний Calibration: поток Kinect/пайплайна пишет, UI-поток читает и запускает фазы без lock
`src\engine\Calibration.cs:42-77, 100-139` (`_eyeCapturing`, `_eyeFrames++`, `CollectedFrames++`,
`Offsets[]` — не волатильны, не под замком), вызывается из `BlendshapeEngine.Process` (поток
PipelineLoop) и из обработчиков FaceFrame (поток SDK); `TuneForm.CalibTick` (UI-поток, TuneForm.cs:211-245)
читает `IsCalibrating/CollectedFrames/EyeCapturing` и вызывает `BeginBaseline/BeginEyeCapture/Save`;
`Program.Calibrate` (main-поток) вызывает `BeginEyeCapture` пока SDK-поток делает `UpdateEye`.
Практически — пропущенные/перевоенные кадры этапа 2, рассинхрон фаз, теоретически — неатомарный
`double`-record в Offsets во время записи. Фикс: завести `private readonly object _lock` в Calibration
и обёрнуть `Update/UpdateEye/BeginBaseline/BeginEyeCapture/Load/Save` + геттеры фаз.

### W-5. `--calibrate`: этап 2 учитывается ДВАЖДЫ за кадр
`src\Program.cs:451` (handler `calib.Update(input)`) + `src\Program.cs:468` (handler `calib.UpdateEye(input)`);
`Calibration.Update` при `_eyeCapturing` сам маршрутизирует в `UpdateEye` (Calibration.cs:120).
Итог: `_eyeFrames++` ×2 за кадр → 150-кадровый этап закрывается за 75 кадров, max-значения те же.
Не критично по цифрам, но этап «плывёт» и счётчик в GUI-логе misleading. Фикс: убрать handler на
строке 468 (или не маршрутизировать UpdateEye из Update).

### W-6. Калибровка глаз (этап 2) — мёртвые данные: движок их никогда не использует
`src\engine\Calibration.cs:39-53` (EyeNoise/EyeFull + комментарий «Движок использует их как окно»),
`src\Program.cs:464-481` (лог «окно глаз откалибровано»), `src\engine\BlendshapeEngine.cs:43-49, 192-203`
(движок берёт фиксированные EyeCloseDead/EyeCloseFull; grep подтверждает: Calib.EyeFull* нигде не читается;
GateTest.cs тест G даже закрепляет это как намеренное поведение).
Итог: пользователь 2-3 раза закрывает глаза на этапе 2, получает «WARNING — этап 2 не собрал…»,
но результат всё равно ни на что не влияет; комментарии и логи врут. Фикс — выбрать одно:
(а) реально применить: в Process `double dead = Calib.EyeCalibrationReady ? Calib.EyeNoiseL : EyeCloseDead;`
(с учётом SwapEyeWeights-индексации! сейчас UpdateEye пишет L=weight[11], а движок при swap читает L=weight[12] —
разметка L/R инвертирована относительно друг друга);
(б) удалить этап 2 из --calibrate/GUI и его поля из calibration.json, убрав миф о «калиброванном окне».

### W-7. HeadX/Y/Z — абсолютные camera-space координаты без baseline-коррекции
`src\Mapping.cs:53-55, 165-167` (scale 5 от абсолютных метров), `src\engine\Calibration.cs:10-13`
(в baseline собираются только 17 весов + 3 угла; HeadX/Y/Z — нет), TODO(live) в Mapping.cs:52.
HeadPivotPoint X/Z абсолютны: смещение головы вбок/пересадка = скачок FacePositionX/Y; Z (~0.5-2 м × 5)
упирается в clamp ±10 и никогда не «ноль». GateTest D прямо рекомендует scale=0. Фикс: либо scale=0 в
дефолтной таблице, либо расширить Calibration каналами 20..22 (HeadX/Y/Z baseline) и вычитать их в движке.

### W-8. KinectFaceTracker.Start(): исключение Open() течёт — сенсор не закрыт, обработчик подписан
`src\capture\KinectFaceTracker.cs:48-66`: если `_sensor.Open()` бросит (займающий процесс, питание),
`_sensor` остаётся жив, `IsAvailableChanged` подписан, `_started=false`; повторный Start() создаст
ВТОРОй сенсор/подписку. Фикс:
```csharp
_sensor.IsAvailableChanged += OnIsAvailableChanged;
try { _sensor.Open(); }
catch {
    _sensor.IsAvailableChanged -= OnIsAvailableChanged;
    _sensor = null;
    throw;
}
```

### W-9. `_faceSource`/`_assignedBodyId` пишутся/читаются без `_gate` против Stop()
`src\capture\KinectFaceTracker.cs:185-190` (OnBodyFrameArrived), `198-203` (OnTrackingIdLost),
`130-152` (CloseSources под `_gate` обнуляет `_faceSource`/dispose). In-flight callback после Dispose
источника → `ObjectDisposedException` в потоке SDK → неперехваченное → падение процесса. SDK-ридеры
Dispose обычно ждут in-flight колбэков, но `_assignedBodyId` (ulong, без volatile/lock) и чтение
`_faceSource` вне `_gate` — формальная гонка. Фикс: читать `_faceSource` под `_gate` (или volatile-поле)
и оборачивать `src.TrackingId = bestId` в try/catch(ObjectDisposedException).

### W-10. HandleMessage: fallback «ответ без requestID → единственному ожидающему» чужой ответ
`src\vts\VtsClient.cs:366-375`. Любое сообщение без совпавшего rid (unsolicited APIError, событие)
завершит TCS единственного ожидания ЧУЖИМ текстом; вызывающий код примет его за ответ
(TryGetAuthenticated вернёт false — «auth упал» без причины). VTS всегда шлёт requestID (протокол §1),
евристика не нужна. Фикс: удалить ветку `else if (_pending.Count == 1)`; при отсутствии rid —
просто FireError/игнор.

### W-11. Пайплайн спамит 30 Гц при отключённом VTS (нет проверки IsConnected/backoff)
`src\Program.cs:637-651` + `src\vts\VtsClient.cs:278-280` (throw «сокет не подключён»): после
исчерпания MaxReconnectAttempts (VtsClient.cs:240) каждый кадр ловит исключение и пишет в лог —
тысячи строк/час и лишняя нагрузка. Фикс:
```csharp
if (!client.IsConnected) { Thread.Sleep(1000); continue; }   // в начале итерации
```
плюс лог-дедупликация («VTS disconnected, пропуск кадрa» — один раз).

### W-12. VtsClient.Dispose(): receive-loop не прерывается, сокет не освобождается
`src\vts\VtsClient.cs:519-540`: `CloseAsync(...).Wait(2000)` только если State==Open; если сокет уже
CloseReceived/Aborted — ws не закрыт и не Dispose-нут; pending ReceiveAsync с CancellationToken.None
висянет до конца процесса. Фикс: хранить CTS для receive-loop и Cancel в Dispose; после Wait(2000)
при-State!=Closed вызывать `ws.Abort()`; `ws.Dispose()` в finally.

### W-13. Аллокации в кадровом цикле 30 Гц (GC-давление ~10-20 КБ/с)
- `src\capture\KinectFaceTracker.cs:215, 217, 223`: `new FaceInput()` + `new float[17]` + `new FaceAlignment()`
  на каждый кадр (~30/с × 3 аллокации).
- `src\Mapping.cs:209, 216, 237`: `new List<KeyValuePair<...>>` каждый кадр; `e.Channel.Split(',')`
  для func=max — каждый кадр; каждый `KeyValuePair` — аллокация при добавлении в List (struct, ок)
  но список растёт с capacity-realloc.
- `src\Program.cs:643-645`: `new Dictionary<string,double>` снапшот lastSent на каждый отправленный кадр.
- `src\vts\VtsClient.cs:490-508`: StringBuilder + `Encoding.UTF8.GetBytes` на каждую отправку (неизбежно,
  но StringBuilder можно переиспользовать как поле).
Фикс: (а) в ParameterMapping распарсить `Split` при Load (поле `string[] Names` в Entry);
(б) переиспользовать List (Clear+Add) как поле пайплайна; (в) lastSent — массив значений по фиксированному
индексу записи (Entries статичны) вместо Dictionary; (г) FaceInput — ring-buffer из 2-3 экземпляров
(осторожно: LatestInput читается без копии — сейчас публикуется ссылка, пул требует копии под lock).
Пункт «Производительность»: при 30 Гц и ~25 параметрах это НЕ блокер, но (а)+(б) дают ~90% выигрыша
ценой ~20 строк.

### W-14. `--calibrate`: нет try/finally — исключение между Start() и Stop() течёт трекером
`src\Program.cs:406-488`: любой ex (например `calib.Save` — диск/английские пути, или OutOfMemory в
SDK) оставит сенсор открытым и процесс с живым Kinect-потоком. Фикс: обернуть тело в
`try { ... } finally { tracker.Stop(); }` (как сделано в RunPipeline).

### W-15. `--gui`: исключение в конструкторе TuneForm течёт сессией (client+tracker)
`src\Program.cs:835-837`: `TuneForm form = new TuneForm(cfg, s);` — если конструктор бросит
(например, кривой config → baseScale), ни `s.Client.Dispose()`, ни `s.Tracker.Stop()` не вызываются.
Фикс: `try { form = new TuneForm(...); } catch { s.Stopping.Cancel(); s.Tracker.Stop(); s.Client.Dispose(); throw; }`
или перенести владение сессией в TuneForm.IDisposable.

---

## КОСМЕТИКА

### K-1. `--gui` не описан в PrintHelp
`src\Program.cs:122-141` — флаг существует (строка 169), в справку не выведен. Добавить строку.

### K-2. Хрупкий поиск errorID 51 строкой
`src\Program.cs:306`: `tokenResponse.Contains("\"errorID\":51")` — ломается при любом пробеле/регистре
в JSON сервера. Фикс: парсить `JsonValue.Parse(tokenResponse)["data"]["errorID"].AsDouble() == 51`.

### K-3. TuneForm.SaveAll: две неатомарные перезаписи config.json + сбой отступов
`src\gui\TuneForm.cs:164-184`: сначала `ParameterMapping.Save` (перезапись всего файла), потом
повторное чтение+запись секции eyes; crash между записями = битый config (потом AppConfig.Load
проглотит и уйдёт в дефолты — Program.cs:96-99). Плюс строки 174-175 сбиты по отступу. Фикс: собрать
ambé root один раз и записать атомарно (`File.WriteAllText(tmp)` + `File.Replace`).

### K-4. UI-поток мутирует `Entry.Scale`, пока PipelineLoop их читает
`src\gui\TuneForm.cs:134-151` против `src\Program.cs:769`: формально data race на double
(на x64 practically атомарно, но Best practice — lock или пересчёт scale в движке множителем).
Также `baseScale` снимается один раз в конструкторе — после «Сброса» и ручных правок config не
синхронизируется.

### K-5. Blink-override привязан к точным именам параметров
`src\Mapping.cs:233-234`: если юзер переименует param в config.json (не EyeOpenLeft/EyeOpenRight),
blink-override молча отключится. Фикс: завести в Entry булев флаг `blinkZero` (по умолчанию true для
этих имён при загрузке).

### K-6. Неизвестный канал молча → 0
`src\Mapping.cs:197`: опечатка в имени канала = тихие нули. Фикс: при Loadwarn'нуть (как
ValidateMappingInputs делает для param).

### K-7. Формулы Эйлера/знаки углов — «проверить живьём»
`src\capture\KinectFaceTracker.cs:238-253`: yaw через Asin, pitch/roll через Atan2 с denominators
`ww-xx-yy+zz` / `ww+xx-yy-zz` — нетривиальная combinaison; Asin-аргумент за ClampUnit (ок), но
сопоставление осей Kinect↔VTS FaceAngleX/Y/Z не верифицировано (комментарий признаёт). Добавить
в README/чеклист live-проверки; при инверсии править scale в config.json (уже предусмотрено).

### K-8. build.ps1: `$srcDir` перезаписывается в цикле dataDirs
`build.ps1:165` (`$srcDir = $p[0]`) затирает путь к папке src; сейчас последующего использования нет,
но хрупко. Переименовать в `$dataSrc`. Также `/r:System.Web.Extensions.dll` (строка 90) не нужен
для src\ — лишняя зависимость от сборки.

### K-9. Мелочи потоков/таймеров
- `src\Program.cs:585`: задача `hud` не джоинится — HUD может напечатать строку после «VTS-клиент закрыт».
- `src\Program.cs:830-834`: второй Ctrl+C не canc-елится — принудительное завершение без Stop() трекера.
- `src\vts\VtsClient.cs:312`: `Task.Delay(timeoutMs)` не отменяется — хвост до таймаута после Dispose.
- `src\vts\VtsClient.cs:155-172`: повторный `ConnectAsync` перезапишет `_ws` без закрытия прежнего.
- `src\vts\VtsClient.cs:214`: `Task.Run(new Func<Task>(...))` — unobserved task (исключения реконнекта молчат).
- `src\Program.cs:96`: `catch (Exception)` в AppConfig.Load глотает и StackOverflow/OOM — узко: `catch (FormatException/IOException/UnauthorizedAccessException)`.
- `src\engine\Calibration.cs:277-291`: Load с частичными offset-ключами выставляет IsReady=true —
  допустимо, но стоит логировать «частичная калибровка».

### K-10. C#5-совместимость — проверена, нарушений нет
По всем src\*.cs: нет `$`-интерполяции, `?.`, `nameof`, out-var, expression-bodied членов;
лямбды оформлены анонимными делегатами `delegate(...)`, `out`-параметры объявлены заранее,
`Task.Run(new Action(...))` — всё в рамках C# 5 / csc v4.0.30319. `IReadOnlyDictionary`
(KinectFaceTracker.cs:227) — .NET 4.5, совместимо. Замечание: единая точка риска — build.ps1 не
выставляет `/langversion:5`; при случайном C#6+ синтаксисе ошибкой будет только csc, что нормально.

---

## ЧЕК-ЛИСТ: что фиксить в первую очередь

1. **C-1** — реконнект + повторная аутентификация (иначе любое обрывание сети убивает трекер молча).
2. **C-2** — применить секцию eyes config в `--run` (иначе настройки GUI теряются в бою).
3. **C-3** — FaceTracked-гейт в Process/Calib.Update (фальшивые моргания + засор baseline).
4. **C-4** — blink: hold-флаг вместо 1-кадрового override (или симметричная EMA глаз).
5. **C-5** — таймаут SendAsync под `_sendLock` (иначе вечный stall при зависшем VTS).
6. **W-2** — WinFullR в eye_diag (бесплатно, чинит диагностику глаз).
7. **W-1** — Dispose eyeDiag в finally.
8. **W-3** — монотонный TimestampMs (Stopwatch) вместо TickCount.
9. **W-4/W-5** — lock в Calibration + убрать двойной UpdateEye в --calibrate.
10. **W-6** — решить судьбу этапа 2 глаз: применить или удалить (сейчас — мёртвые данные + врут логи).
11. **W-8/W-9** — leak при исключении Open() и гонки `_faceSource` в трекере.
12. **W-13(а,б)** — убрать `Split(',')` и List-аллокации из горячего пути (дешёвое, заметное).

После фиксов 1-5 прогнать: `build.ps1`, `tools\GateTest.exe` (расширить тестом «открытые глаза →
blink → закрытие < 0.3 за N кадров» — сейчас此类 тест отсутствует), live e2e с обрывом сети на
посредине сессии (проверка C-1).