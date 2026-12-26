# KinectVTuber — архитектура приложения трекера лица Kinect v2 → VTube Studio

> **ИСТОРИЧЕСКИЙ ДОКУМЕНТ (16.12.2026).** Он содержит устаревшие описания BlinkFlag,
> eye-stage калибровки и Mapping. Актуальное поведение и исправления 21.12.2026 — в `README.md`.
> Не используйте этот файл как актуальную спецификацию без сверки с текущим кодом.

Версия: 0.1 (лид-архитектор, 2026-12-16)
Статус: активная разработка (4 параллельных субагента + интеграция лидом)

---

## 1. Цель

Приложение для Windows захватывает лицо пользователя с **Xbox Kinect v2** (через переходник,
USB 3.0) и в реальном времени транслирует выразительную мимику и повороты головы в
**VTube Studio** по его WebSocket API (`ws://127.0.0.1:8001`), управляя Live2D-параметрами
модели (глаза, брови, рот, щеки, наклон/поворот головы, взгляд).

Требование заказчика: «трекинг идеальный — моргание, взгляд, рот, щёки, максимум эмоций
безошибочно».

---

## 2. Проверенное состояние окружения (факты, а не догадки)

| Факт | Статус |
|---|---|
| Kinect v2 на шине, передний USB через SuperSpeed-хаб Parade | ✅ стабильно (сессия 2026-12-16) |
| Рантайм + драйвер 2.2.1905.16000, службы живы | ✅ |
| `Microphone Array (Xbox NUI Sensor)` **обязательно должен быть включён** — иначе цикл отвалов ~10 с | ⚠️ критично |
| Задний USB-порт ПК — мёртв (аппаратно) | ⚠️ только передний |
| SDK samples (`HDFaceBasics-WPF`, `FaceBasics-D2D`) дают живой трекинг лица | ✅ подтверждено пользователем |
| Собственные минимальные managed-тесты коллеги → `IsAvailable=False` | ⚠️ необъяснённая аномалия (см. §9) |
| **ROOT CAUSE аномалии найден (2026-12-16, ~03:10 МСК):** два независимых триггера | ✅ решено |
| (а) запуск exe из папки под **OneDrive** → рантайм отдаёт `IsAvailable=False`, `UniqueKinectId=''` | та же сборка из `C:\Temp` работает |
| (б) нет подкаталога **`NuiDatabase\`** рядом с exe → `HighDefinitionFaceFrameSource..ctor` → HRESULT `0x80070002` | `Redist\Face\x64\NuiDatabase` решает |
| Живой HD-трекинг подтверждён: `bodyFrames=411, faceFrames=199, faceTrackedFrames=180`, мимика реальная (моргание, улыбка 1.0, щёки 0.5+) | ✅ |
| VTube Studio запущен, порт 8001 открыт | ✅ |
| .NET Framework 4.8, компилятор csc 4.8 (**C# 5 only**), dotnet SDK без пакетов | ✅ |
| `Microsoft.Kinect.dll` 2.2 в GAC; `Microsoft.Kinect.Face.dll` в SDK bin | ✅ |
| `ClientWebSocket` — в `System.dll` .NET Framework | ✅ проверено компиляцией |

Библиотеки для сборки:
- `C:\Windows\Microsoft.NET\assembly\GAC_64\Microsoft.Kinect\v4.0_2.0.0.0__31bf3856ad364e35\Microsoft.Kinect.dll`
- `C:\Program Files\Microsoft SDKs\Kinect\v2.0_1409\bin\Microsoft.Kinect.Face.dll`

---

## 3. Ключевое техническое решение: HD Face API

Из рефлексии `Microsoft.Kinect.Face.dll` и исходников сэмпла `HDFaceBasics-WPF`
подтверждено: Kinect v2 SDK отдаёт **высокоточный HD-фейс-трекинг** без всякой
computer-vision обвязки с нашей стороны:

`HighDefinitionFaceFrameSource` → `HighDefinitionFaceFrameReader` →
`HighDefinitionFaceFrame.IsFaceTracked` → `GetAndRefreshFaceAlignmentResult(FaceAlignment)`

`FaceAlignment` даёт **сразу всё нужное витуберу**:

1. **`AnimationUnits`** — словарь `FaceShapeAnimations → float (0..1)`, 17 весов мимики
   (это blendshape-веса, а не сырые точки):

   | idx | AnimationUnit | Что даёт витуберу |
   |---|---|---|
   | 0 | JawOpen | открытие рта (ParamMouthOpenY) |
   | 1 | LipPucker | «обнимание»/гармошка |
   | 2 | JawSlideRight | боковое смещение челюсти |
   | 3/4 | LipStretcherRight/Left | растяжение губ (улыбка-«уточки») |
   | 5/6 | LipCornerPullerLeft/Right | уголки рта вверх → **улыбка** (ParamMouthForm) |
   | 7/8 | LipCornerDepressorLeft/Right | уголки рта вниз → грусть |
   | 9/10 | LeftcheekPuff/RightcheekPuff | **надувание щёк** |
   | 11/12 | LefteyeClosed/RighteyeClosed | **моргание** (ParamEyeLOpen/ROpen = 1−вес) |
   | 13/14 | Right/LefteyebrowLowerer | опущение бровей (хмурость) |
   | 15/16 | LowerlipDepressorLeft/Right | опущение нижней губы |

2. **`FaceOrientation`** — кватернион поворота головы → yaw/pitch/roll
   (ParamAngleX/Y/Z, ParamBodyAngleX/Y).

3. **`HeadPivotPoint`** — позиция головы в camera space (метры) — для будущего
   «приведения» модели к экрану / neck-параметров.

4. **`Quality`** — High/Low (фильтрация кадров по качеству).

Плюс `HighDetailFacePoints` (35 точек: углы глаз **верх/низ век**, брови inner/center/outer,
щёки, челюсть) — резерв для фазы 2 (улучшенная оценка взгляда по векам).

**Вывод:** вместо «сырых 27 точек + самописная геометрия» берём готовые веса анимаций —
это ровно та система координат, в которой живут Live2D-параметры. Ошибки интерпретации
минимизированы.

---

## 4. Пайплайн данных

```
KinectSensor (30 fps)
   │  BodyFrameSource ── выбор ближайшего tracked body ──► HighDefinitionFaceFrameSource.TrackingId
   │  HighDefinitionFaceFrameReader ── IsFaceTracked ──► FaceAlignment
   ▼
[Capture]  KinectFaceTracker
   │  FaceAlignment.AnimationUnits + FaceOrientation + HeadPivotPoint
   ▼
FaceInput { TimestampMs, FaceTracked, AnimWeights[17], YawDeg, PitchDeg, RollDeg,
            HeadX/Y/Z, AlignmentQuality }        ← общий контрактcapture↔engine
   ▼
[Engine]  BlendshapeEngine.Process(FaceInput)
   │  1. Calibration.Apply  (вычитание нейтральной базы, gain-нормализация амплитуд)
   │  2. Blink-детектор (быстрое закрытие глаз < 200 мс → BlinkFlag)
   │  3. GazeX/GazeY из относительных углов головы (фаза 1; хук SetGazeOverride для фазы 2)
   │  4. Smoothing: асимметричный EMA (быстрая атака / медленный релиз для рта и век),
   │     dead-зоны с перенормализацией, клэмп
   ▼
FaceChannels { HeadYaw/Pitch/RollDeg, EyeLOpen/ROpen, MouthOpen, MouthSmile,
               MouthPucker, MouthStretchL/R, JawSlide, CheekPuffL/R,
               LowerLipDepressorL/R, LipCornerDepressorL/R, BrowLowerL/R,
               GazeX, GazeY, BlinkFlag }
   ▼
[Mapping]  ParameterMapping (config.json: канал → id параметра модели, scale/offset/clamp)
   ▼
[(id, value)…]  — только изменившиеся > epsilon
   ▼
[Vts]  VtsClient (ClientWebSocket, System.dll)
   │  handshake → AuthenticationRequest → APIStateRequest → SetParameters… @ 30 Гц
   │  авто-реконнект (backoff 1..30 с), таймауты, лог ответов
   ▼
VTube Studio (ws://127.0.0.1:8001) → Live2D-модель
```

Каждый этап — отдельный класс в отдельном нейспейсе, связи только через контракты
(`FaceInput`, `FaceChannels`), что позволяет тестировать engine без железа и capture
без VTS.

---

## 5. Протокол VTube Studio API — что уже установлено эмпирически

Пробник: `tools/VtsProbe.exe` (подключение → отправка одного JSON → дамп ответов).

Подтверждено живыми пробами к запущенному VTS:

1. Сервер отвечает конвертом:
   `{"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","timestamp":…,"messageType":"APIError","requestID":"…","data":{"errorID":N,"message":"…"}}`
2. Неаутентифицированной сессии разрешены только типы
   **`[APIStateRequest, AuthenticationTokenRequest, AuthenticationRequest]`** (errorID 8).
3. Битый JSON → errorID 2 «deserialization». Валидный JSON с произвольным типом →
   errorID 8 (тип не распознаётся ⇒ **наш текущий формат конверта ещё не тот**).
4. Конверт `{"messageType":"APIRequest","requestID":"kv-1","data":{…}}` → сервер
   **эхо-возвращает `requestID`** ⇒ поля `messageType`/`requestID`/`data` читаются.
5. Строки в `Assembly-CSharp.dll` игры: «Invalid API name.», «Unsupported API version.
   Current version is **1.0**», «messageType cannot be missing or empty.»,
   «You provided a request ID but it was invalid.», имена типов
   `APIStateRequest` / `AuthenticationRequest` / `AuthenticationTokenRequest`,
   `PermissionRequest`, `ExpressionActivationRequest`, `FaceFoundRequest` и др.;
   ASCII-смещения полей `apiName`, `apiVersion`, `iconFile`, `authToken`,
   `parameterValues`, `requestID`, `timestamp` — задокументированы для субагента.

**Статус:** субагент `vts-protocol` реконструирует точный формат по смещениям в DLL и
проверяет живьём (auth → state → set param). Результат — `docs/VTS_PROTOCOL.md`.
`VtsClient` написан с вынесенными в константы полями конверта и TODO-метками — подстановка
тривиальна, как только протокол подтверждён.

Особенность: VTS может показывать **окно разрешения** (permission) на экране пользователя —
субагент обязан эскалировать это лид-агенту, а не молча ждать.

---

## 6. Качество трекинга: калибровка, сглаживание, эмоции

- **Калибровка нейтрала** (`Calibration`): 90 кадров (~3 с) среднего лица → база
  вычитается из всех каналов; за время baseline фиксируется максимум амплитуды →
  gain-нормализация (у каждого витубера своя мимика). Сохранение в `calibration.json`
  (простой line-based формат, без внешних зависимостей).
- **Сглаживание**: асимметричный EMA — для `MouthOpen` и век **быстрая атака, медленный
  релиз** (моргание и рот должны быть резкими); dead-зоны против дрожания в покое;
  клэмп по каналу.
- **Моргание**: гистерезис-детектор (закрытие < 0.35 длительностью < 200 мс) →
  `BlinkFlag` (для ручных триггеров/автоморгангий VTS и диагностики).
- **Взгляд (фаза 1)**: `GazeX/GazeY` — clamp(относительный yaw/30°), clamp(−pitch/20°).
  Честное ограничение: Kinect v2 не отдаёт направление радужки; взгляд через голову —
  стандартный приём для Live2D-моделей без eye-rig. Хук `SetGazeOverride(x, y)` готов к
  фазе 2 (оценка по векам/цветному кадру — `HighDefinitionFaceFrame` отдаёт ссылки на
  `ColorFrameReference`/`InfraredFrameReference`/`DepthFrameReference`).
- **Эмоции**: 17 SDK-весов покрывают базовый набор витубер-модели. Фаза 2: пресеты
  эмоций (combo-триггеры: «злость» = browLower + lipCornerDepressor + jawSlide и т.п.),
  маппинг на `ExpressionActivationRequest` VTS (.exp3.json) — протокол уже найден в DLL.

---

## 7. Структура проекта и ответственность

```
kinect-vtuber/
├── ARCHITECTURE.md            ← этот файл (лид)
├── build.ps1                  ← сборка всего csc /platform:x64 (client-orchestrator)
├── README.md                  ← инструкция пользователя (client-orchestrator)
├── config.json                ← настройки: VTS, сглаживание, таблица parameters
├── docs/
│   └── VTS_PROTOCOL.md        ← проверенный протокол (vts-protocol)
├── src/
│   ├── Program.cs             ← CLI: --selftest-vts / --calibrate / --run (orchestrator)
│   ├── Mapping.cs             ← FaceChannels → Live2D id + config
│   ├── capture/               ← KinectFaceTracker, FaceInput  (kinect-capture)
│   ├── engine/                ← BlendshapeEngine, FaceChannels, Smoothing, Calibration (face-engine)
│   └── vts/                   ← VtsClient, Json               (client-orchestrator)
└── tools/
    ├── VtsProbe.cs/.exe       ← зонд протокола (лид, готов)
    ├── DumpEnums.cs/.exe      ← рефлексия Face DLL (лид, готов)
    ├── KinectFaceTest.*       ← живой харнесс capture (kinect-capture)
    ├── EngineTest.*           ← синтетический тест engine (face-engine)
    └── msg_*.json             ← тела проб (vts-protocol)
```

Ограничения компиляции (важно для всех): **csc 4.8 = C# 5** (без интерполяции строк,
nameof, expression-bodied, `?.`), всегда `/platform:x64`, ссылки на GAC Microsoft.Kinect
и SDK Microsoft.Kinect.Face.dll, `ClientWebSocket` из `System.dll`.

---

## 8. План верификации (живьём, на этом ПК)

1. `KinectFaceTest.exe` — сенсор IsAvailable, body/face кадры идут, веса мимики меняются
   при мимике пользователя (kinect-capture, уже в работе).
2. `EngineTest.exe` — синтетика: нейтрал после калибровки ≈ 0, улыбка > 0.8, blink-флаг
   срабатывает, EMA устойчив (face-engine).
3. `--selftest-vts` — handshake с VTS, auth, state, установка 1 параметра и откат
   (vts-protocol + orchestrator).
4. `--run` end-to-end — лидер-агент сводит всё, прогоняет полный конвейер, сверяет
   движение модели в VTS глазами пользователя.

---

## 9. Риски и известные аномалии

| Риск | Митигация |
|---|---|
| ~~Аномалия: минимальные managed-тесты коллеги → `IsAvailable=False`~~ | **РАСКРЫТА**: OneDrive-путь exe + отсутствие `NuiDatabase\` (см. §2 и §11). Оба триггера устранены рецептом деплоя |
| Сенсор эксклюзивен: одно приложение держит Kinect | Правило: перед живым тестом закрывать HDFaceBasics-WPF / FaceBasics-D2D / «Камера»; харнесс ≤ 20 с |
| Цикл отвалов USB, если выключить `Microphone Array (Xbox NUI Sensor)` | Зафиксировано в README и KINECT_LOG; проверка при старте |
| Только передний USB 3.0 (задний мёртв) | README: подключать в передний порт |
| Протокол VTS не задокументирован публично (web-поиск недоступен) | Reverse engineering по DLL + живые пробы (в работе); все имена полей — константы с TODO |
| VTS требует окно разрешения на экране пользователя | Субагент эскалирует лид-агенту; пользователь жмёт «Allow» |
| C# 5 compiler — легко написать современный C# и не собраться | Явно в промтах всех субагентов + build.ps1 с внятной ошибкой |

---

## 10. Роадмап

- **Фаза 1 (сейчас):** пайплайн целиком — HD Face веса → каналы → Live2D-параметры,
  калибровка, сглаживание, моргание, взгляд-через-голову, реконнект, CLI-режимы.
- **Фаза 2:** честный взгляд (оценка по векам/зрачкам из color/IR-кадров), пресеты
  эмоций и триггеры, `ExpressionActivationRequest` (.exp3.json), WPF-оверлей-хинт
  (рамка лица, текущие каналы), профили моделей (разные Live2D-таблицы параметров).
- **Фаза 3:** поддержка нескольких лиц (несколько HD face source), экспорт лога трекинга
  для отладки мимики, авто-старт с Windows, индикатор качества (AlignmentQuality).

---

## 11. Деплой и проверенные грабли (живьём, 2026-12-16)

Рецепт рабочего запуска приложения (проверен харнессом `KinectFaceTest.exe`):

1. **Папка вне OneDrive.** Рантайм Kinect для клиентов из облачно-синхронизируемых
   путей системно отдаёт `IsAvailable=False` и пустой `UniqueKinectId` — это и была
   «аномалия» сессии 2 (все минимальные тесты лежали в `OneDrive\Документы\...`,
   все сэмплы — в `Program Files`). Целевая папка: `%LOCALAPPDATA%\KinectVTuber`.
2. **Рядом с exe:** `Microsoft.Kinect.Face.dll`, `Kinect20.Face.dll`,
   `Kinect20.Fusion.dll` и подкаталог **`NuiDatabase\`** (копия из
   `...\v2.0_1409\Redist\Face\x64\NuiDatabase`). Без `NuiDatabase` конструктор HD
   face source падает с `0x80070002` (native-трекер грузит AAM-модели и alignment-
   данные относительно каталога приложения).
3. Сенсор эксклюзивен: перед живым прогоном закрыть HDFaceBasics-WPF / FaceBasics-D2D /
   «Камера»; `Microphone Array (Xbox NUI Sensor)` должен быть включён.
4. Сборка: `build.ps1` (csc 4.8, C# 5, /platform:x64) → деплой-шаг копирует в целевую
   папку exe + config + NuiDatabase + dll-набор; запускать ТОЛЬКО из неё.

---

## 12. Финальная интеграция (16.12.2026, ~03:40 МСК)

Пайплайн: `KinectFaceTracker` (HD Face API) → `BlendshapeEngine` (сглаживание +
калибровка baseline) → `Mapping` (каналы → трекинг-входы VTS) → `VtsClient`
(WebSocket, токен-персистентность) → модель в VTube Studio.

Ключевые факты протокола VTS (проверены живьём, VTS 1.35.10; полный документ —
`docs\VTS_PROTOCOL.md`):

- `InjectParameterDataRequest` принимает **только трекинг-входы** из
  `InputParameterListRequest` (`FacePositionX/Y/Z`, `FaceAngleX/Y/Z`,
  `EyeLeft/RightX/Y`, `EyeOpenLeft/Right`, `BrowLeft/RightY`, `MouthOpen`,
  `MouthSmile`, `CheekPuff`, …); Live2D-имена (`ParamAngleX`…) → errorID 453.
- Элементы `parameterValues`: `{id, value, weight}`; `mode:"set"`; `faceFound` —
  флаг найденного лица.
- Auth двухшаговый; wire-токен (64 hex) хранится в `vts-token.txt` рядом с exe и
  **валиден между WebSocket-сессиями** — popup нужен только при запросе нового
  токена (`AuthenticationTokenRequest` инвалидирует старый).
- Входы «заняты» другим плагином → errorID 454 (только если чужой плагин реально
  слал этот вход недавно; на этом ПК посторонних активных плагинов нет).

Таблица маппинга (секция `parameters` в `config.json`; знаки/scale/clamp правятся
без перекомпиляции):

| Канал Kinect | Трекинг-вход VTS | scale/offset | clamp |
|---|---|---|---|
| HeadPitchDeg | FaceAngleX | 1 / 0 | [-30, 30] |
| HeadYawDeg | FaceAngleY | 1 / 0 | [-30, 30] |
| HeadRollDeg | FaceAngleZ | 1 / 0 | [-90, 90] |
| HeadX/Y/Z | FacePositionX/Y/Z | 10 / 0 | [-15,15]/[-15,15]/[-10,10] |
| GazeX | EyeLeftX + EyeRightX | 1 / 0 | [-1, 1] |
| GazeY | EyeLeftY + EyeRightY | 1 / 0 | [-1, 1] |
| EyeLOpen / EyeROpen | EyeOpenLeft / EyeOpenRight | 1 / 0 | [0, 1] |
| BrowLowerL / R | BrowLeftY / BrowRightY | -1 / 1 | [0, 1] |
| MouthSmile | MouthSmile | 1 / 0 | [0, 1] |
| MouthOpen | MouthOpen | 1 / 0 | [0, 1] |
| max(CheekPuffL, R) | CheekPuff | 1 / 0 | [0, 1] |

Статус живьём: e2e-цепочка проверена эталон-runner'ом (`tools\RunProtocolTest.exe`,
03:28: auth → state → модель hijiki → списки параметров → inject → restore — успех);
калибровка пользователя собрана (03:32); `--run` аутентифицирован (03:39:33).
Визуальный вердикт по модели — на стороне пользователя.
