# KinectVTuber — трекер лица Kinect для VTube Studio

Приложение захватывает лицо оператора через Kinect, пересчитывает его в каналы
blendshape-выражений и отправляет параметры Live2D-модели в VTube Studio по
WebSocket API (локальный сервер `ws://127.0.0.1:8001`). Аватар повторяет голову,
глаза, брови и рот в реальном времени.

## Архитектура

Один проход на кадр: трекер лица даёт «сырой» вход, движок превращает его в
каналы выражений (с калибровкой нейтрального положения), таблица соответствия
перекладывает каналы в id параметров Live2D (с масштабом, смещением и клампом),
а WebSocket-клиент отправляет пачку параметров в VTube Studio с частотой из
конфигурации, пропуская неизменившиеся значения.

```
Kinect (FaceFrame) ──> FaceInput ──> BlendshapeEngine.Process ──> FaceChannels
                                          │  (Calibration: baseline нейтрального лица)
                                          ▼
                            ParameterMapping.BuildParameterList
                            (channel -> FaceAngleX/Y/Z, FacePositionX/Y/Z, глаза, рот...
                             scale/offset/clamp; цели — ТРЕКИНГ-входы VTS, не Live2D-имена)
                                          ▼
                            VtsClient.SetParameters  ──WebSocket──>  VTube Studio (Live2D)
```

Модули:

| Путь | Namespace | Назначение |
|---|---|---|
| `src\capture\` | `KinectVTuber.Capture` | Kinect-сенсор, `FaceInput`, `KinectFaceTracker` |
| `src\engine\` | `KinectVTuber.Engine` | `FaceChannels`, `BlendshapeEngine`, `Calibration` |
| `src\Mapping.cs` | `KinectVTuber` | таблица каналов → параметров Live2D, config.json |
| `src\vts\Json.cs` | `KinectVTuber.Vts` | минимальный JSON writer/parser |
| `src\vts\VtsClient.cs` | `KinectVTuber.Vts` | WebSocket-клиент VTS (реконнект, requestID) |
| `src\Program.cs` | `KinectVTuber` | оркестратор: аргументы, режимы, HUD, shutdown |
| `src\config.json` | — | конфигурация (копируется в `bin\` при сборке) |

## Требования

- **Kinect for Windows Runtime 2.2** + **драйвер 2.2** (Kinect v1, sensors 1414/1475).
- SDK-библиотеки: `Microsoft.Kinect.dll` (GAC) и `Microsoft.Kinect.Face.dll`
  (`C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\`).
- **VTube Studio** с включённым WebSocket API (Settings → Hotkeys → WebSocket,
  порт 8001). Для от параметров модель должна быть загружена.
- Kinect подключён к **переднему порту USB 3.0** (адаптер питания обязателен).
- **Микрофон Kinect (Xbox NUI Sensor) НЕ отключать** — при отключении устройства
  в диспетчере устройств сенсор отваливается/не инициализируется.

## Сборка

```powershell
cd kinect-vtuber
.\build.ps1            # финальная сборка (нужны реальные src\capture и src\engine)
.\build.ps1 -WithStubs # compile-only проверка по заглушкам; деплой запрещён
.\build.ps1 -NoDeploy  # собрать bin\ без деплоя в %LOCALAPPDATA%\KinectVTuber
.\build.ps1 -Clean     # очистить bin\ перед сборкой
```

Если политика выполнения PowerShell блокирует неподписанные скрипты:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

Скрипт собирает все `src\**\*.cs` через `csc.exe` (.NET Framework 4.0.30319,
**только C# 5**, `/platform:x64`), печатает полную команду и код возврата,
копирует `config.json` в `bin\`, а затем выполняет **деплой-шаг** в
`%LOCALAPPDATA%\KinectVTuber` (exe + config.json + NuiDatabase + dll-набор —
подробнее в разделе «Деплой и запуск»). Если `src\capture`/`src\engine` ещё пусты
и не указан `-WithStubs`, сборка падает с внятной ошибкой. Результат:
`bin\KinectVTuber.exe` + развёрнутая копия в `%LOCALAPPDATA%\KinectVTuber`.

## Деплой и запуск

`build.ps1` после компиляции автоматически деплоит приложение в папку
**вне OneDrive**: `%LOCALAPPDATA%\KinectVTuber`
(= `C:\Users\<user>\AppData\Local\KinectVTuber`).

В папке деплоя лежат:

- `KinectVTuber.exe` + `config.json`;
- `NuiDatabase\` — зеркало `C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\Redist\Face\x64\NuiDatabase`
  (**обязателен**: без него `HighDefinitionFaceFrameSource..ctor` падает с HRESULT
  `0x80070002` / FileNotFoundException);
- `Database\` и `vgbtechs\` — зеркала одноимённых подкаталогов рабочей папки SDK
  `...\v2.0_1409\bin` (оттуда работают официальные сэмплы); копируются на всякий
  случай, чтобы исключить неизвестный фактор в e2e;
- `Microsoft.Kinect.Face.dll`, `Kinect20.Face.dll`, `Kinect20.Fusion.dll`
  (x64-редистрибутивы SDK).

**Запускать ТОЛЬКО из этой папки.** Из OneDrive-папок рантайм Kinect возвращает
`IsAvailable=False` и пустой `UniqueKinectId` (проверено живьём: та же сборка из
`C:\Temp` и `%LOCALAPPDATA%` работает, из OneDrive — нет). `Program.cs` при старте
печатать предупреждение, если путь exe содержит `\OneDrive\`.

## Запуск

```powershell
cd "$env:LOCALAPPDATA\KinectVTuber"
.\KinectVTuber.exe                  # по умолчанию (двойной клик) — GUI: TuneForm
.\KinectVTuber.exe --selftest-vts   # connect -> state (без авторизации) -> печать ответа -> disconnect
.\KinectVTuber.exe --calibrate      # baseline нейтрального лица -> calibration.json (90 кадров, ~3 c)
.\KinectVTuber.exe --run            # консольный конвейер (с auth-цепочкой); остановка Ctrl+C
.\KinectVTuber.exe --help           # справка
```

- `--selftest-vts` — быстрая проверка связи с VTS: подключается, отправляет
  `APIStateRequest` (работает без аутентификации), печатает сырой ответ,
  отключается. Аутентификация намеренно не вызывается: `AuthenticationTokenRequest`
  показывает окно подтверждения на экране пользователя.
- `--calibrate` — смотрите прямо в камеру; программа соберёт baseline (число
  кадров из `config.json → calibration.frames`, по умолчанию 90) и сохранит
  `calibration.json` рядом с exe.
- `--run` — пайплайн целиком: **сначала аутентификация VTS с токен-персистентностью**:
  если рядом с exe есть `vts-token.txt` — пробует сохранённый токен через
  `AuthenticationRequest` **без popup** (токен валиден между WS-сессиями); иначе
  `AuthenticationTokenRequest` → окно подтверждения на экране пользователя (ожидание
  до 3 мин) → токен сохраняется в `vts-token.txt`. Идентичность
  `pluginName="KinectVTuber"`, `pluginDeveloper="KinectVTuber Project"` — менять
  нельзя (токен привязан к паре). Затем `InputParameterListRequest` — валидация
  таблицы mapping по трекинг-входам, затем Kinect → Engine → Mapping →
  `InjectParameterDataRequest` (`{faceFound, parameterValues:[{id,value,weight}], mode:"set"}`).
  Частота отправки `send.rateHz` (30 Гц), при `send.skipUnchanged=true`
  неизменившиеся значения (разница < `send.epsilon`) не отправляются.
  HUD в консоль 2 Гц: ключевые каналы + статус VTS.
  Авто-реконнект к VTS с экспоненциальным backoff (1…30 с, до 10 попыток).

## Конфигурация (`config.json`)

```jsonc
{
  "vts":   { "url": "ws://127.0.0.1:8001", "appName": "KinectVTuber",
             "pluginName": "KinectVTuber", "pluginDeveloper": "KinectVTuber Project" },
  "send":  { "rateHz": 30, "skipUnchanged": true, "epsilon": 0.002 },
  "smoothing": { "alpha": 0.35, "deadZone": 0.01 }   // применяется к движку
  "calibration": { "frames": 90 },
  "parameters": [
    { "channel": "HeadPitchDeg", "param": "FaceAngleY", "scale": 1, "offset": 0, "clamp": [-20, 20] },
    { "channel": "CheekPuffL,CheekPuffR", "param": "CheekPuff", "func": "max", "scale": 3, "offset": 0, "clamp": [0, 1] }
  ]
}
```

Формат записи `parameters`: `channel` — канал `FaceChannels` (или `HeadX/HeadY/HeadZ`
из `FaceInput`; два через запятую при `"func": "max"`/`"avg"`), `param` — **имя трекинг-входа**
VTube Studio. Значение = `clamp(channel * scale + offset)`. GUI дополнительно сохраняет
`baseScale` и `uiPercent`, чтобы не накапливать множители после перезапуска. При
`skipUnchanged=true` отправляются только изменённые пары; полный resend независимо выполняется
каждые 900 мс.

**ВАЖНО:** инъекция (`InjectParameterDataRequest`) принимает ТОЛЬКО трекинг-входы,
НЕ Live2D-имена модели — Live2D-имя даёт errorID 453. Дефолтная таблица (сверена
с живым `InputParameterListRequest`, модель "hijiki", 16.12.2026):

| Канал Kinect | Трекинг-вход VTS | Диапазон |
|---|---|---|
| HeadYawDeg | FaceAngleX | -30..30 (VTS-конвенция: FaceAngleX = поворот влево-вправо) |
| HeadPitchDeg | FaceAngleY | -20..20 (FaceAngleY = подъём-опускание) |
| HeadRollDeg | FaceAngleZ | -90..90 |
| HeadX / HeadY / HeadZ (FaceInput) | FacePositionX / Y / Z | -15..15 / -15..15 / -10..10; **scale 5** (половинная интенсивность по просьбе юзера; scale 0 давал «плоскую» модель) |
| GazeX | EyeLeftX, EyeRightX | -1..1 |
| GazeY | EyeLeftY, EyeRightY | -1..1 |
| EyeLOpen / EyeROpen | EyeOpenLeft / EyeOpenRight | 0..1 |
| BrowLowerL / BrowLowerR | BrowLeftY / BrowRightY | 0..1; **scale −1, offset 0.25** (покой = спокойная приподнятость, хмурь = опускание к нейтрали) |
| MouthSmile | MouthSmile | 0..1; **scale 2.5** |
| MouthOpen | MouthOpen | 0..1; **scale 2.5** |
| max(CheekPuffL, CheekPuffR) | CheekPuff | 0..1; **scale 3** (сырые веса щёк слабые; probe-проверка: inject CheekPuff=1 → ParamCheek модели 0.50→1.00) |

Брови определяются per-model по `ParameterSettings` в `.vtube.json`: если модель
слушает только единый `Brows`, старые per-side записи автоматически заменяются одной avg-записью;
иначе остаются `BrowLeftY/BrowRightY`. Не полагайтесь только на глобальный список входов VTS.
Подъём бровей Kinect v2 не отдаёт: доступны только `Left/Right eyebrow Lowerer`.

Живой e2e (16.12.2026): yaw-повороты головы проверены пользователем — работают.
Глаза: без валидной калибровки оба глаза принудительно остаются открытыми — нейтральный
шум сенсора не может вызвать ложное закрытие. После baseline используется объединённый
сигнал `max(w11,w12)` -> насыщение `EyeSatSpanW12` -> интегратор удержания
(gate 0.12, ~0.5 с, release в 2 раза быстрее, заморозка по угловой скорости головы).
При потере лица последняя поза держится до 3 с, затем возвращается нейтраль с открытыми
глазами без циклика default/closed snapshot.
Ползунков глаз нет (старый конвейер в `backup\eyes-2026-12-16`); зеркалирование
— чекбокс «Отзеркалить L/R». При инверсиях правьте `scale`/`offset` в config.json
(перезапуск приложения, без перекомпиляции).
Прочие доступные входы:
`Brows`, `TongueOut`, `FaceAngry`, `MousePositionX/Y`, `VoiceVolume`,
`VoiceFrequency` — добавляйте строками в таблицу.

## GUI-настройка (`--gui`)

Окно с ползунками, применяется сразу, поверх работающего пайплайна:

- **Брови / Щеки / Рот (open) / Рот (smile)** — множитель силы (0..300%) к
  `scale` записей mapping;
- **«Отзеркалить L/R»** — полное зеркалирование всех парных каналов (брови,
  щёки, рот; глаза объединены и зеркалу не подлежат): именование HD Face
  зеркально субъекту (live-лог 16.12.2026). Откат — галка или `--no-swap`;
- **«Калибровать»** — только бейслайн нейтрального лица; во время сбора кнопка
  становится «Отменить калибровку», есть таймаут 60 с. Сохраняет `calibration.json`;
- **Ползунки и Reset** хранят `baseScale`/`uiPercent` per entry: после перезапуска
  процент восстановлен, а Reset возвращает значения из `DefaultTable`;
- **«Сохранить в config.json»** — пишет scale-множители и зеркало; при
  следующем запуске ползунки стартуют с сохранённых значений. build.ps1
  **не перезатирает** config.json в деплое.
- Режим по умолчанию (без аргументов / двойной клик) — этот GUI (запрос юзера
  19.12.2026); консольный конвейер — `--run`.

CLI-режимы `--run` и `--calibrate` остались как были.

## Эмоции, брови per-model, надёжность (16.12.2026, RESEARCH.md)

- **Эмоции** (`EmotionDetector`): комбо-детекторы поверх каналов с гистерезисом
  300 мс: хмурь+уголки рта = «Angry Sign», широкая улыбка = «Heart Eyes»,
  широкий рот = «Shock Sign»; по окончании комбо — «Remove Expressions».
  Триггер — `HotkeyTriggerRequest` по имени хоткея модели (официальный API).
  Отключить: `config.json` → `emotions: {enabled: false}`.
- **Брови per-model**: режим определяется по `ParameterSettings` конкретной модели;
  для единого `Brows` используется avg-миграция, для per-side входов — исходная таблица.
- **Реконнект VTS**: у каждой WS-сессии отдельный authenticated-flag; pipeline
  не отправляет параметры до успешной auth. После reconnect выполняется reauth.
- **Пересылка ≥1 раз/сек**: при `skipUnchanged=true` отправляются только delta,
  а независимый полный resend выполняется каждые 900 мс.
- **Потеря лица**: последняя поза держится до 3 с, затем нейтраль с открытыми
  глазами; повторного цикла closed/default snapshot нет.

- **Заимствования из MC Skin VTuber Studio 1.1.0** (Electron + MediaPipe
  Tasks Vision, разбор 19.12.2026, исходники приложения распакованы в
  `C:\Temp\mcskin`): (1) remap века «откалиброванный rest → насыщение» →
  интегратор удержания глаз; (2) frame-rate-independent сглаживание
  (`a = 1 - pow(sm, dt*60/2)`) в `Smoother`; (3) jump-guard углов головы
  (>25° за <400 мс отклоняется до подтверждения 3 кадрами); (4) hold позы при
  потере лица (3 с, включая позицию головы через `FaceChannels.HeadX/Y/Z`);
  (5) reset-first при прямом переходе между toggle-выражениями эмоций.

## Калибровка

1. `--calibrate` (или кнопка «Калибровать» в `--gui`): смотрите прямо в камеру
   с нейтральным выражением. Собирается только нейтральный baseline.
2. Дождитесь сообщения «калибровка сохранена» (`calibration.json` рядом с exe).
   Во время сбора доступна отмена и таймаут 60 с.
3. `--run`/`--gui` подхватят файл автоматически. Если лицо «уехало» — перекалибруйтесь.

Отдельного этапа захвата глаз, p90-шума и `EyeCloseDead/EyeCloseFull` больше нет.

## Troubleshooting

- **`IsAvailable=False` / Kinect не видно**:
  (а) проверьте, что exe **НЕ в OneDrive** — запускайте из `%LOCALAPPDATA%\KinectVTuber`;
  (б) проверьте, что рядом с exe есть подкаталог **`NuiDatabase\`**;
  (в) закройте другие приложения, занимающие сенсор (`HDFaceBasics-WPF`,
  `FaceBasics-D2D`, приложение «Камера», второй экземпляр KinectVTuber) — сенсор
  может быть занят только одним процессом.
- **`0x80070002` при старте / падение `HighDefinitionFaceFrameSource..ctor`**:
  нет `NuiDatabase\` рядом с exe — пересоберите (`build.ps1` скопирует его из SDK
  `Redist\Face\x64`) или скопируйте вручную.
- **Цикл отвалов USB**: проверьте, что в диспетчере устройств устройство
  **Microphone Array (Xbox NUI Sensor)** включено; отключённый микрофон NUI —
  типичная причина циклов переподключения. Также используйте передний USB 3.0
  и запитанный адаптер.
- **VTS не отвечает / selftest FAIL**: проверьте, что VTube Studio запущен и
  WebSocket API включён (порт **8001**, `netstat -ano | findstr 8001`); сверьте
  `vts.url` в config.json. Ошибки аутентификации: errorID 52/53/54 — невалидные
  pluginName/pluginDeveloper/pluginIcon (используйте ТОЧНО `KinectVTuber` /
  `KinectVTuber Project`); 8 — запрос без аутентификации; 100/101/102 — не переданы
  токен/pluginName/pluginDeveloper.
- **Аватар дёргается**: измените `smoothing.deadZone`/`alpha` — секция применяется
  к движку в обоих режимах — или подберите `scale`/`clamp` в таблице `parameters`.
- **Протокол VTS**: подтверждён живьём 16.12.2026 (VTS 1.35.10) + декомпиляцией
  метаданных Assembly-CSharp.dll:
  `{"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"<ТИП>_Request","requestID":"...","data":{...}}`
  — имя типа запроса в корневом `messageType`, поля — в `data`; auth двухшаговый
  (`pluginName`/`pluginDeveloper`/`pluginIcon` → `authenticationToken`);
  параметры — `InjectParameterDataRequest` `{faceFound, parameterValues:[{id,value,weight}], mode}`.
  Полный enum ErrorID и все типы запросов — в `docs\VTS_PROTOCOL.md`.

## RGB + MediaPipe sidecar (per-eye tracking)

`sidecar/server.py` runs MediaPipe FaceLandmarker on the Kinect color stream via
JPEG frames over `127.0.0.1:47683`. Start it from the project directory:

```powershell
sidecar\.venv\Scripts\python.exe -B sidecar\server.py
```

The C# `RgbFaceClient` matches results to IR frames by Kinect `relativeTicks`.
Per-eye `eyeBlinkLeft/Right` drives independent lid closure; brow values use the
donor app's `0.5 - brow * 2.5` mapping. RGB result gaps do not fall back to the IR
combined-eye pipeline; after three seconds without a good RGB result, eyes return
to neutral open. If the sidecar is unavailable, IR tracking remains the fallback.
See `sidecar/README.md` for protocol and self-test instructions.

## Сборка и структура репозитория

- `stubs\` — приватные заглушки контрактов capture/engine для проверки
  компиляции каркаса; в финальную сборку не входят (`-WithStubs` подключает их
  только при пустых `src\capture`/`src\engine`).
- `tools\` — утилиты исследования протокола (агент vts-protocol).
- `docs\` — документация протокола VTS (появится от агента vts-protocol).
