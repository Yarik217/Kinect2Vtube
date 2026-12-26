# RESEARCH.md — ресёрч для KinectVTuber (брови, эмоции, качество трекинга, полный каталог VTS API)

Агент: **researcher**, 16.12.2026. Методы: официальный GitHub-репозиторий документации VTube Studio
(DenchiSoft/VTubeStudio, MIT, 1345★ — это ПЕРВОИСТОЧНИК, сверен с нашей DLL-реконструкцией в VTS_PROTOCOL.md),
GitHub API search, анализ файлов установленной модели akari на этом ПК, живые факты из VTS_PROTOCOL.md.
Все имена сообщений/полей ниже — из официального README (master, декабрь 2026) и из кода игры на этом ПК.

---

## 1. Аналоги (с ссылками)

Прямого открытого проекта «Kinect v2 HD Face → VTube Studio» в мире НЕТ (поиск GitHub: `kinect vtuber` — 2 repo,
`kinect live2d` — 0). Есть близкие по задаче проекты, у каждого что-то можно借鉴:

### 1.1 Официальная документация VTS API — https://github.com/DenchiSoft/VTubeStudio
- README.md (134 КБ) — полный справочник API; Events/README.md — Event API; Files/ErrorID.cs, Files/HotkeyAction.cs, Files/RestrictedRawKey.cs.
- wiki-руководство пользователя: https://github.com/DenchiSoft/VTubeStudio/wiki (страницы «Parameter-Mapping», «Hotkeys», «Live2D-Items», «Plugins»).
- Что借鉴: см. раздел 2 — это первоисточник, а не аналог.

### 1.2 Pipe2VTube — https://github.com/pgalonza/Pipe2VTube (Python, MediaPipe FaceLandmarker → VTS API, 2026)
Ближайший по духу проект: веб-камера → те же самые дефолтные входы VTS.
- Маппит почти полный набор входов: FacePositionX/Y/Z, FaceAngleX/Y/Z, MouthSmile, MouthOpen, **Brows, BrowLeftY, BrowRightY**, CheekPuff, TongueOut, **MouthX**, EyeOpenL/R, EyeL/R X/Y.
- **Калибровка глаз**: измерение «открыто/закрыто» → персональные порогиblink (сохраняются в файл).
- **Калибровка позиции**: нейтраль позы как ноль; **авто-сброс калибровки при потере лица**.
- Оптимизация: отправка только изменившихся параметров (change detection), батчинг, адаптивный FPS, мониторинг производительности.
-借鉴: порогиblink из двух состояний + авто-сброс нейтрали при потере трекинга + дельта-отправка.

### 1.3 ARVTubeLink — https://github.com/Kalyn-Voris/ARVTubeLink (Android AR Engine → VTS WebSocket, PolyForm NC)
Самый «инженерный» пример внешнего трекера лица в VTS.
- Пайплайн: BlendShapeMapper (калибровка офсетов/чувствительность/шейпинг/клэмп) → **1€ filter** (сглаживание с адаптивной частотой среза: тихо — низкий срез против дрожания, движение — высокий, без «хвостов») → 30 Гц throttle → WS.
- **Backpressure**: не отправлять новый кадр, пока не получен ответ VTS на предыдущий (защита от накопления задержки).
- **Адаптивное определение маппинга модели**: инъекция известной probe-值 → чтение Live2D-параметров → дифференциал → восстановление IN→OUT диапазона для каждой модели. Утилита `tools/probe_mapping_range.py` (то же в приложении).
- Персистентность токена, heartbeat, авто-реконнект; глобальное зеркалирование лица (фронтальная камера) с инверсией горизонтальных компонент.
- Известное ограничение (важно для нас!): **двуполярные каналы типа «брови»** — probe-определяемый центр диапазона ≠ покой модели; нейтральный якорь бровей нужно выставлять вручную/эмпирически.
-借鉴: 1€ filter, backpressure, probe-маппинг, зеркалирование (Kinect-камера смотрит как фронтальная — наша логика взгляда/поворота должна быть зеркальной или нет — проверить empirически).

### 1.4 VR-to-VTuber — https://github.com/fukustarVT/VR-to-VTuber (Python, SteamVR+VRCFaceTracking → VTS plugin API / iFacialMocap)
- VR-шлем как face-трекер: «Eyes, mouth, brows, and neck drive your VTuber model»; выход в VTS по plugin API ИЛИ в iFacialMocap (для VMagicMirror/Warudo).
-借鉴: подтверждение, что брови — стандартный канал любого face-трекера; двойной выход (VTS + iFacialMocap/VMC) как опция на будущее.

### 1.5 AndroidMoCap — https://github.com/guyiome/AndroidMoCap (Kotlin, MediaPipe)
- Android-лицевой мокап → стрим в Blender / Unity / VBridger / **напрямую в VTube Studio** по локальной сети.
-借鉴: паттерн «один трекер → несколько потребителей»; VTS-путь тот же, что у нас.

### 1.6 VBridger и его open-аналоги
- VBridger (https://store.steampowered.com/app/1898830/) — самый популярный face-трекер для VTS (платный, закрытый). Его формат данных — 52 ARKit-подобных blendshape; VTS-приложение iPhone использует тот же набор (см. 1.8).
- Open-аналоги: **rusty-bridge** (https://github.com/ovROG/rusty-bridge, Rust CLI), **SnenkBridge** (https://github.com/FaeyUmbrea/SnenkBridge, Rust), документация VBridger (https://github.com/PiPuProductions/VBridger-Documentation).
-借鉴: VBridger-совместимые наборы каналов (browDownLeft/Right, browInnerUp, browOuterUpLeft/Right, eyeBlinkL/R, mouthSmileL/R, cheekPuffL/R, jawOpen...) — это «лингва франка», к которой привыкли и модели, и плагины; имеет смысл держать внутренний канал-набор в ARKit-совместимых именах.

### 1.7 Kinect-проекты (тело/аватары, не VTS)
- **KinectVTuber (TakenokoTech)** — https://github.com/TakenokoTech/KinectVTuber (Unity C#, 2020): Kinect v2 → VTuber-аватар внутри Unity (README пуст, код в Assets/). Не VTS API;借鉴 — только сам факт работоспособности HD Face в Unity-пайплайнах.
- **exp3/AzureKinect_VT** — https://github.com/exp3/AzureKinect_VT: «Vtuber-система с Azure Kinect», репо пуст (size 0), есть wiki — проверить wiki вручную.
- **KinectV2VRM** (https://github.com/m2wasabi/KinectV2VRM), **360KinectGum** (https://github.com/daifuk-lana/360KinectGum, Kinect v1→VRM, 33★), **Kinect4VRM** (https://github.com/RenmaHirano/Kinect4VRM, Azure→VRM, пустой), **Kinect-IK-Test** (https://github.com/drumath2237/Kinect-IK-Test, тело/IK). Все — тело/руки, лица почти нет;借鉴 — калибровка скелета, не лица.
- Вывод: ниша «Kinect v2 HD Face → VTS» пуста — мы первы; берём приёмы из 1.2/1.3.

### 1.8 VTubeStudioBlendshapeUDPReceiverTest — https://github.com/DenchiSoft/VTubeStudioBlendshapeUDPReceiverTest
Официальный пример приёма трекинга от iPhone-приложения VTS по UDP (порт 21412):
- Пакет: timestamp, faceFound, **все 52 ARKit blendshape**, поза головы, повороты глаз L/R, on-screen hotkey (1..8).
- 52 ARKit-канала включают `browDownLeft/Right`, `browInnerUp`, `browOuterUpLeft/Right` — **подъём и хмурость бровей раздельно**.
- Вывод для нас: VTS-экосистема «ожидает» раздельных browDown/browUp; Kinect v2 даёт только browLowerer → подъём бровей нужно **синтезировать** (см. раздел 4). Этот же UDP-формат — референс именования внутренних каналов.

### 1.9 Прочее из официального списка плагинов (wiki/Plugins + README)
- **VTS Brain** (https://github.com/shayanlatif859/VTS-Brain): EEG-шлем → VTS; настраиваемое влияние на **параметры, хоткеи И выражения** — паттерн «внешний сигнал → эмоция» полностью совпадает с нашей задачей.
- **vts-mouse-fallback** (https://github.com/99oblivius/vts-mouse-fallback): плавный fallback на mouse-параметры при потере лица (VBridger-aware) — паттерн «деградация трекинга» для нашего faceFound.
- Библиотеки-референсы протокола: pyvts (https://github.com/Genteki/pyvts), VTubeStudioJS (https://github.com/Hawkbat/VTubeStudioJS), vtubestudio-rs (https://github.com/walfie/vtubestudio-rs), VTS-Sharp, coovts, VTSGo, Timtaran/vts-api — все независимых реализации подтверждают каталог из раздела 2.

---

## 2. VTS API: что ещё умеем использовать (точные имена сообщений и полей)

Источник: https://github.com/DenchiSoft/VTubeStudio (README.md + Events/README.md + Files/*.cs), сверено с нашей
реконструкцией (VTS_PROTOCOL.md). Конверт тот же: `{apiName:"VTubeStudioPublicAPI", apiVersion:"1.0", messageType:<ИМЯ_ЗАПРОСА>, requestID, data}`.

### 2.1 уже используем
AuthenticationTokenRequest, AuthenticationRequest, APIStateRequest, CurrentModelRequest, AvailableModelsRequest,
ModelLoadRequest, Live2DParameterListRequest, InputParameterListRequest, InjectParameterDataRequest,
ParameterValueRequest, ParameterCreationRequest, ParameterDeletionRequest, FaceFoundRequest.

### 2.2 хоткеи — ВТОРОЙ способ триггерить эмоции (официально рекомендованный)
| Сообщение | Поля запроса | Ответ |
|---|---|---|
| `HotkeysInCurrentModelRequest` | `modelID` (опц., другая модель), `live2DItemFileName` (опц., хоткеи Live2D-item) | `availableHotkeys: [{name, type, description, file, hotkeyID, keyCombination (ВСЕГДА пусто из соображений безопасности), onScreenButtonID (1..8 или -1)}]` |
| `HotkeyTriggerRequest` | `hotkeyID` (**имя тоже принимается, регистронезависимо**; при дублях имён — первое в UI), `itemInstanceID` (опц., хоткеи Live2D-item) | `hotkeyID` |

Правила: один и тот же хоткей — не чаще **1 раз в 5 кадров**; очередь **32** хоткеев (переполнение → ошибка);
разные хоткеи можно слать в потоке. Типы действий — enum `HotkeyAction.cs`:
`TriggerAnimation, ChangeIdleAnimation, ToggleExpression, RemoveAllExpressions, MoveModel, ChangeBackground,
ReloadMicrophone, ReloadTextures, CalibrateCam, ChangeVTSModel, TakeScreenshot, ScreenColorOverlay, RemoveAllItems,
ToggleItemScene, DownloadRandomWorkshopItem, ExecuteItemAction, ArtMeshColorPreset, ToggleTracker,
ToggleTwitchFeature, LoadEffectPreset, ToggleLive2DEditorAPI, WebItemAction, ToggleModelSound`.
**Создания хоткеев через API нет** — хоткеи создаёт пользователь в UI VTS (или они зашиты в .vtube.json модели, как у akari).

### 2.3 выражения — ПРЯМОЙ способ триггерить эмоции
| Сообщение | Поля запроса | Ответ |
|---|---|---|
| `ExpressionStateRequest` | `expressionFile` (опц.; должно заканчиваться на `.exp3.json`), `details` (bool) | `expressions: [{name, file, active, deactivateWhenKeyIsLetGo, autoDeactivateAfterSeconds, secondsRemaining, usedInHotkeys: [{name,id}], parameters: [{name, value}]}]` |
| `ExpressionActivationRequest` | `expressionFile` (`.exp3.json`), `fadeTime` (0..2 с, default 0.25; **применяется только при fade-in** — fade-out всегда использует время fade-in), `active` (bool) | пустой data = успех |

Официальная рекомендация разработчика: «activate expressions via hotkeys, since otherwise users could end up with
activated expressions they can't deactivate» — т.е. предпочтительнее `HotkeyTriggerRequest`, а `ExpressionActivationRequest`
как fallback/прямой контроль. Ошибки: 600–601 (ExpressionState*), 650–652 (ExpressionActivation*).

### 2.4 параметры — критичные правила инъекции (из официального README, у нас в протоколе не зафиксировано!)
- `InjectParameterDataRequest {faceFound, mode:"set"|"add", parameterValues:[{id, value, weight?}]}`:
  - **Данные надо пересылать минимум 1 раз в секунду** для каждого управляемого параметра, иначе VTS считает параметр
    «потерянным» и возвращает его к значению предыдущего контроллера (или default). (Мы шлём 30 Гц — ок, но при обрыве
    реконнекта это важно.)
  - `weight` 0..1 — смешивание нашего значения с текущим (face-tracking): плавный захват контроля без рывка. Без weight = 1 (мгновенно).
  - Один параметр может «set»-ить только ОДИН плагин (иначе errorID 454). Режим `"add"` — можно 여러 плагинов сразу, прибавляет к текущему; weight в add-режиме игнорируется.
  - Значения: float в диапазоне ±1 000 000 (вне — ошибка).
  - Кастомные входы ведут себя как обычные трекинг-входы: их можно выбирать в маппингах модели и сглаживать слайдерами VTS.
- `ParameterCreationRequest {parameterName (4..32 символа, alphanumeric, без пробелов), explanation (<256 симв), min, max, defaultValue (±1e6)}`:
  лимиты — 300 кастомных параметров глобально, **100 на плагин**; хранение — `StreamingAssets\Config\custom_parameters.json`;
  при отзыве токена плагина кастомные параметры плагина удаляются (в маппингах models остаются «красными»).
  Повторное создание тем же плагином — успешно (можно перезаписать min/max/default).
- `InputParameterListRequest` — НЕ слать часто (60+ FPS не рекомендуется, тормозит VTS). Мы делаем это 1 раз на старте — ок.
- `ParameterValueRequest {name}` — точечное чтение значения входа.

### 2.5 события (Event API) — подписка вместо поллинга
`EventSubscriptionRequest {eventName, subscribe, config}` → `EventSubscriptionResponse {subscribedEventCount, subscribedEvents[]}`.
При disconnect сессии подписки сбрасываются. Повторная подписка перезаписывает config. Ошибки config-событий: offset +100000.
Доступные события (имена точно как в enum APIEvent):
`TestEvent` (config `testMessageForEvent` ≤32 симв, слать каждую секунду),
`ModelLoadedEvent` (config `modelID[]` filter; payload `{modelLoaded, modelName, modelID}`) — **перечитать InputParameterList/маппинги при смене модели**,
`TrackingStatusChangedEvent` (`{faceFound, leftHandFound, rightHandFound}`),
`BackgroundChangedEvent`, `ModelConfigChangedEvent` (`{modelID, modelName, hotkeyConfigChanged}` — пользователь менял настройки модели/хоткеи → перечитать хоткеи),
`ModelMovedEvent` (приходит сразу после подписки с текущей позой),
`ModelOutlineEvent` (15 FPS, convexHull модели — для оверлеев),
`HotkeyTriggeredEvent` (config `onlyForAction`, `ignoreHotkeysTriggeredByAPI`; payload `{hotkeyID, hotkeyName, hotkeyAction, hotkeyFile, hotkeyTriggeredByAPI, modelID, modelName, isLive2DItem}`),
`ExpressionToggledEvent` (**только public beta**: config `sendAllActiveStatesOnSubscription`, `ignoreLive2DItems`; payload `{modelID, modelName, isLive2DItem, itemInstanceID, justLoaded, expressionFile, expressionName, active}`),
`ModelAnimationEvent` (Start/End/Custom из .motion3.json, config `ignoreLive2DItems, ignoreIdleAnimations`),
`ModelClickedEvent` (barycentric-координаты клика по artmesh — для привязки items),
`ItemEvent`, `PostProcessingEvent`, `Live2DCubismEditorConnectedEvent`,
`ArtMeshTrackingEvent` и `ArtMeshOutlineEvent` (**beta**, до 500 точек / 100 армешей).

### 2.6 остальное (для полноты)
- Модель: `MoveModelRequest {timeInSeconds, valuesAreRelativeToModel, positionX, positionY, rotation, size}`; `CurrentModelRequest`; `AvailableModelsRequest`; `ModelLoadRequest {modelID}`.
- Физика: `GetCurrentModelPhysicsRequest`, `SetCurrentModelPhysicsRequest` (base strength/wind, multiplier по группам).
- Items: `ItemListRequest {includeAvailableSpots, includeItemInstancesInScene, includeAvailableItemFiles, onlyItemsWithFileName, onlyItemsWithInstanceID}`, `ItemLoadRequest` (в т.ч. `customDataBase64` — требует permission `LoadCustomImagesAsItems` через `PermissionRequest`), `ItemMoveRequest` (fadeMode: linear/easeIn/easeOut/easeBoth/overshoot/zip), `ItemAnimationControlRequest` (framerate/frame/brightness/opacity/autoStopFrames/playState), `ItemUnloadRequest`, `ItemSortRequest`, `ItemPinRequest`.
- Артмеш/цвет: `ArtMeshListRequest`, `ArtMeshSelectionRequest` (пользователь кликает меши в VTS → координаты нам — удобно для оверлеев/привязки), `ColorTintRequest` (R,G,B,A + mixWithSceneLightingColor), `SceneColorOverlayInfoRequest`.
- Пост-обработка: `PostProcessingListRequest`, `PostProcessingUpdateRequest`; `NDIConfigRequest` (кулдаун 3 с); `StatisticsRequest` (размер окна и пр.); `VTSFolderInfoRequest`; `LoadModelFromURLRequest`.
- **UDP-обнаружение сервера**: порт **47779**,广播 каждые 2 с `VTubeStudioAPIStateBroadcast {active, port, instanceID, windowTitle}` — можно найти VTS без хардкода порта (несколько инстансов: заголовок окна `VTube Studio`, `VTube Studio Window 2`, ...).
- Ошибки: полный enum — Files/ErrorID.cs (у нас в VTS_PROTOCOL.md §4 уже есть; новые: 200–208 хоткеи, 750–760 items, 100000+ event config).

### 2.7 ОСОБЫЙ ВОПРОС: как из внешнего приложения триггерить ЭМОЦИИ (EyesLove.exp3.json и т.п.) и брови
Ответ по документации — **три рабочих канала, все три существуют и публичны**:
1. **HotkeyTriggerRequest по имени/ID хоткея** (рекомендованный путь). У модели akari хоткеи УЖЕ есть (раздел 3):
   `Heart Eyes`, `Eyes Cry`, `Angry Sign`, `Shock Sign`, `Remove Expressions`, `Anim Shake` + безымянный (Shock.motion3.json).
   Триггер: `{messageType:"HotkeyTriggerRequest", data:{hotkeyID:"Heart Eyes"}}` (имя регистронезависимо) или по hotkeyID из
   `HotkeysInCurrentModelRequest`. Пользователь может выключить выражение сам (хоткей/кнопка на экране 1..8) — потому
   официальный docs и советует хоткеи.
2. **ExpressionActivationRequest по имени файла**: `{expressionFile:"EyesLove.exp3.json", fadeTime:0.4, active:true}`;
   выключение — `active:false`. Файл должен существовать в папке expressions текущей модели (список — `ExpressionStateRequest`).
   Минус: пользователь может не знать, как выключить (docs прямо предупреждает) — поэтому вариант 1 лучше, а «Remove Expressions» — страховка.
3. **Кастомные параметры** (`ParameterCreationRequest` + инъекция) — для ПРОДОЛЖАЮЩИХСЯ каналов (брови, взгляд), не для разовых эмоций:
   создаём свой вход (напр. `KV_BrowRaiseL`), пользователь один раз биндит его в настройках маппинга модели на нужная Live2D-переменная.
   Для эмоций это избыточно: у akari уже есть готовые .exp3.json + хоткеи.
Для бровей: отдельного «эмо-выражения» бровей нет — брови это НЕпрерывный трекинг-канал (варианты в разделе 4),
а «эмоции»-маркеры (злая/испуганная мордашка) у akari — это отдельный канал SignAngry/SignShock (хоткеи/выражения).

---

## 3. Модель akari на этом ПК (факты из файлов)

Путь: `C:\Program Files (x86)\Steam\steamapps\common\VTube Studio\VTube Studio_Data\StreamingAssets\Live2DModels\akari_vts\`
(VTS установлен в `...\Steam\steamapps\common\VTube Studio`, запущен). В workspace-репо akari-файлов нет — только в папке VTS.

Файлы: `akari.vtube.json` (44 КБ), `akari.model3.json`, `akari.moc3`, `akari.cdi3.json`, `akari.physics3.json`,
`akari.userdata3.json`, `icon.jpg`, `items_pinned_to_model.json`, `akari.4096\texture_00.png`,
`animations\{Idle_2, Love, Shock}.motion3.json`, `expressions\{EyesCry, EyesLove, SignAngry, SignShock}.exp3.json`.
(Также в Items есть «Akari Blanket (@MoshieStudio)» — item-модель со своими выражениями, к нашему пайплайну не относится.)

### 3.1 Маппинги модели (ParameterSettings, 22 шт.) — ЧТО МОДЕЛЬ СЛУШАЕТ
| Вход VTS | Live2D-выход(ы) | Примечание |
|---|---|---|
| FaceAngleX | ParamAngleX + **ParamBodyAngleX** | поворот X ведёт и голову, и тело |
| FaceAngleY | ParamAngleY + ParamBodyAngleY | то же |
| FaceAngleZ | ParamAngleZ + ParamBodyAngleZ | то же |
| MouthOpen | ParamMouthOpen | |
| MouthSmile | ParamMouthForm + **ParamCheek** («Blush when smiling») + ParamEyeLSmile + ParamEyeRSmile | улыбка ведёт румянец И глаза-улыбки |
| EyeOpenLeft / EyeOpenRight | ParamEyeLOpen / ParamEyeROpen | моргание |
| **EyeRightX / EyeRightY** | ParamEyeBallX / ParamEyeBallY | **зрачки водятся ТОЛЬКО правым входом**; EyeLeftX/Y модель игнорирует |
| **Brows** (ОДИН вход) | ParamBrowLY + ParamBrowRY (высота, in 0..1 → out −0.5..0.7) + ParamBrowLForm + ParamBrowRForm (форма, out −0.8..1.0) | **модель akari НЕ слушает BrowLeftY/BrowRightY!** |
| TongueOut | ParamEyeShockVisible (0..1) + ParamEyeNormalVisible (1..0 инверсия) | «высовывание языка» переключает Shock-глаза — готовый эмоциональный канал! |
| MouthX | ParamMouthX (in −1..1 → out −1.5..1.5) | боковое смещение рта |

**ГЛАВНАЯ НАХОДКА (баг бровей №1):** наш пайплайн льёт `BrowLeftY/BrowRightY`, а akari слушает только `Brows`.
Даже browLowerer с Kinect сейчас ни на что не влияет у этой модели. (На моделях с другим маппингом BrowL/RY могут работать —
поэтому таблица маппинга должна быть per-model, читаемой из `InputParameterListRequest`/файла модели.)

**Вторая находка:** `CheekPuff` у akari НЕ замаплен (ParamCheek ведётся от MouthSmile) — наша инъекция CheekPuff для akari no-op.
`EyeLeftX/Y` — no-op. `FaceAngle*` ещё и двигает тело (ParamBodyAngle*) — учитывать при настройке амплитуд.

### 3.2 Expressions и Hotkeys akari (готовые эмоции!)
Выражения (`.exp3.json`, все Blend=Add):
- `EyesLove.exp3.json`: ParamEyeNormalVisible=1, ParamHeartEye=1 (глаза-сердечки)
- `EyesCry.exp3.json`: ParamEyeNormalVisible=−1, ParamEyeShockVisible=1 (шоковые/слезные глаза)
- `SignAngry.exp3.json`: ParamAngrySign=1 (значок злости)
- `SignShock.exp3.json`: ParamShockSign=1 (значок испуга)

Хоткеи модели (секция Hotkeys в akari.vtube.json — **можно триггерить из нашего приложения по имени**):
| Имя (для HotkeyTriggerRequest) | Action | Файл | HotkeyID |
|---|---|---|---|
| `Heart Eyes` | ToggleExpression | EyesLove.exp3.json | 0ee99cbc11ae4759907308fb15c58334 |
| `Eyes Cry` | ToggleExpression | EyesCry.exp3.json | 8274bce732eb45d795f8837c465a7396 |
| `Angry Sign` | ToggleExpression | SignAngry.exp3.json | ffbc873bd33845d9a23a6a0a0666c8a8 |
| `Shock Sign` | ToggleExpression | SignShock.exp3.json | af019ff1c2e34ede828ccfc2e312dec6 |
| `Remove Expressions` | RemoveAllExpressions | — | e867b41b8ecb468882931efabb38392b |
| `Anim Shake` | TriggerAnimation | Love.motion3.json | de5a6204a1fa40fd9c40f155759994d5 |
| (без имени) | TriggerAnimation | Shock.motion3.json | a352e9b12bee422b9872aeac50be8395 |

Правила хоткеев VTS: один хоткей ≤ 1 раз / 5 кадров; очередь 32; имена дубликатов → первый в UI; keyCombination API не отдаёт.

### 3.3 Прочее окружение этого ПК
- В папке VTS установлен плагин-трекер **OpenSeeFaceTracker v1.20.2** (StreamingAssets\OpenSeeFaceTracker_v_1_20_2, bundled mediapipe/onnxruntime).
  Если он активен и льёт те же входы — возможны конфликты (errorID 454 «занят другим плагином») и «двойное» движение. Проверить в UI VTS.
- Токен KinectVTuber уже существует (vts-token.txt рядом с exe, валиден между сессиями — VTS_PROTOCOL.md §6.2).

---

## 4. Брови: варианты решения

Факты: Kinect v2 HD Face даёт только `Right/LefteyebrowLowerer` (AnimUnits 13/14) — **подъёма бровей в SDK нет**
(подтверждено в ARCHITECTURE.md §3 и DumpEnums). ARKit/VTS-экосистема expects раздельные browDown/browUp (см. 1.8).
Модель akari слушает вход `Brows` (0..1) → высота+форма обеих бровей.

**Вариант A (быстрый фикс, recommended первым):** льём в `Brows` то, что есть:
- `Brows = browLowererAvg` (0..1). На akari это сразу оживит ParamBrowL/RY+Form (хоть и только «вниз/хмурость»).
- Одновременно убрать/оставить BrowLeftY/RightY для других моделей (per-model таблица).
- Знак и масштаб проверить эмпирически: у akari input 0..1 → output −0.5..0.7 (высота) и −0.8..1.0 (форма) —
  что означает «0» на входе для VTS (нейтраль или полное опущение) — unknown из файла; определит probe-тест
  (метод ARVTubeLink: инжектим 0 и 1, читаем ParamBrowLY через Live2DParameterListRequest, смотрим дифференциал).

**Вариант B (синтез подъёма бровей из геометрии, recommended как фича):** `HighDefinitionFaceFrame` отдаёт
`HighDetailFacePoints` — 35 точек, включая **brow inner/center/outer** для левой и правой (см. ARCHITECTURE §3).
- Из относительного Y-смещения точек брови относительно орбиты глаза (нормируем на межзрачковое расстояние / высоту лица,
  база = калибровочный нейтрал) получаем `BrowRaiseL/R` (0..1) — это ARKit-эквивалент browOuterUp/browInnerUp.
- Комбинация: `BrowFinal = clamp(BrowRaise − BrowLower)`; для akari → `Brows = max(0, BrowRaise)` + отдельно
  хмурость можно лить в кастомный вход или в эмо-пресеты. Для моделей, слушающих BrowL/RY — лить дифференциально.
- Дёшево по CPU (уже есть в кадре), без ML. Риск: шум точек брови у Kinect v2 — сглаживать 1€-фильтром (см. 1.3) и dead-зоной.

**Вариант C (кастомные параметры):** `ParameterCreationRequest` → `KV_BrowRaiseL/R` (4..32 симв, alphanumeric),
попросить пользователя забиндить их в UI VTS на ParamBrowLY/R (или любые другие). Гибко для ЛЮБОЙ модели, но требует
ручной настройки пользователем один раз; лимит 100 параметров на плагин — не проблема.

**Вариант D (эмо-обходной):** подъём бровей как часть эмо-пресетов (раздел 5): «испуг» = BrowRaise + jawOpen + Shock Sign.
Для большинства стрим-ситуаций этого достаточно; непрерывная выразительность бровей — вариант B.

Рекомендация: A сейчас (фикс баг-маппинга), B-followup (синтез из точек), C как опция «для других моделей».

---

## 5. Эмоции: варианты решения

У akari есть ВСЁ готовое: 4 выражения + 7 хоткеев + 3 анимации (раздел 3.2). Задача — детекторcombo-триггеров из сигналов Kinect.

**Механика (рекомендуемая):**
1. Сигналы: `browLowererL/R`, `lipCornerDepressorL/R`, `lipCornerPullerL/R`, `jawOpen`, `jawSlideL/R`, `cheekPuffL/R`, `eyeClosedL/R`, `lipPucker`, а также синтезированные BrowRaise (4B).
2. Пресеты (примеры, порты — в config.json):
   - **Angry** = browLowerer↑ (>0.5) + lipCornerDepressor↑ → `HotkeyTriggerRequest {hotkeyID:"Angry Sign"}`;
   - **Shock/испуг** = jawOpen↑ (>0.6) + browRaise↑ (или rapid blink) → `"Shock Sign"` (+ опц. анимация Shock.motion3.json);
   - **Love/влюблённость** = MouthSmile↑ (>0.7) + долгий blink/моргание → `"Heart Eyes"`;
   - **Cry/грусть** = lipCornerDepressor↑ + browInner-сход → `"Eyes Cry"`;
   - сброс: `"Remove Expressions"` при выходе из удержания (гистерезис: вход >порог_in, выход <порог_out, удержание ≥300–500 мс, debounce ≥1 с).
3. Транsport: `HotkeyTriggerRequest` (по имени — надёжнее ID при переустановке модели) → fallback `ExpressionActivationRequest {expressionFile, fadeTime:0.3..0.6, active:true}` + авто-деактивация по таймеру (VTS сам не гасит активированные так выражения; наш клиент должен слать `active:false` через N секунд или по условию).
4. Состояние: подписка `HotkeyTriggeredEvent` / (beta) `ExpressionToggledEvent` для точного учёта; либо опрос `ExpressionStateRequest` раз в секунду.
5. учёт правил хоткеев: ≤1 раз/5 кадров на хоткей, очередь 32 — не спамить (наш debounce и так ≤1/с).

**Дополнительные каналы akari, которые уже «эмоциональны»:**
- `TongueOut` → переключает Shock-глаза (ParamEyeShockVisible/NormalVisible) — можно триггерить jawPucker+... или просто как « игривый» пресет.
- `MouthX` → ParamMouthX (кривляние рта) — лить из `JawSlideRight/Left` или `LipStretcherL/R`.
- `MouthSmile` уже тянет за собой румянец (ParamCheek) и глаза-улыбки — ничего额外 не нужно.

**Вариант B (для любых моделей):** кастомные параметры-эмоции (`KV_Angry` 0..1 и т.п.) + пользователь биндит их на параметры модели
(напр. ParamAngrySign напрямую) — работает и на моделях без готовых выражений, но требует ручной настройки.
**Вариант C:** триггерить .motion3.json-анимации (`Love`, `Shock`) через хоткеи `Anim Shake` / безымянный — полноценные
анимационные ролик-реакции, триггерить тоже можно из нашего клиента.

---

## 6. Качество трекинга — что взять из аналогов

1. **1€ filter** (ARVTubeLink) вместо/помимо асимметричного EMA: адаптивный срез — в покое подавляет дрожание, при быстром движении не мылит. Для рта/век оставить быструю атаку (наш EMA-подход), для брови/головы — 1€.
2. **Backpressure** (ARVTubeLink): не накапливать очереди отправок; при пропадании ack — пропускать кадры. У VTS API нет per-frame ack, но есть ответ на InjectParameterDataRequest — использовать его как темп-ограничитель (слать следующий батч только после ответа или по таймеру, но не чаще ~30–60 Гц суммарно).
3. **Калибровка глаз двух-состояния** (Pipe2VTube): пороги «открыто/закрыто» из живых данных + авто-сброс нейтральной позы при потере лица (у нас Calibration есть — добавить авто-reset и порогиblink из Amplitude-записи).
4. **Дельта-отправка** (Pipe2VTube): слать только изменившиеся > epsilon значения (у Mapping.cs уже есть) + батчить все входы в ОДИН InjectParameterDataRequest (мы так и делаем — проверить).
5. **faceFound**: слать `faceFound:true/false` честно (у нас есть) + fallback-поведение как vts-mouse-fallback (плавный возврат к нейтралю при потере лица, weight-фейд).
6. **Зеркалирование**: Kinect-камера фронтальная — проверить empirически, нужны ли инверсия X для взгляда/поворота (ARVTubeLink делает глобальный mirror + инверсию горизонтальных компонент).
7. **Probe-маппинг** (ARVTubeLink): при старте для каждой модели опционально прогонять probe (инжект 0/1 в каждый вход → читать Live2D-параметры → дифференциал) и авто-подбирать scale/offset/знак в нашу таблицу Mapping. Это решит проблему «hijiki vs akari vs другие» без ручных профилей.
8. **События вместо поллинга**: ModelLoadedEvent (перечитать входы/хоткеи при смене модели), ModelConfigChangedEvent (перечитать хоткеи), TrackingStatusChangedEvent (лицо потеряно → мягкий сброс).

---

## 7. Что предложить лид-агенту (конкретный план доработок)

**P0 — починить брови (баг маппинга):**
1. В Mapping.cs / config.json: для модели akari цель бровей = вход **`Brows`** (не BrowLeftY/RightY). Лить `Brows = avg(browLowererL,R)` как временный фикс; проверить направление probe-тестом (инжект 0/1 → Live2DParameterListRequest → ParamBrowLY/R).
2. Сделать целевые имена входов per-model: при старте (и на ModelLoadedEvent) читать `InputParameterListRequest` + (опц.) файл .vtube.json модели из папки Live2DModels и строить таблицу «канал → какой вход модель реально слушает»; fallback — дефолтная таблица hijiki-типа.

**P0 — эмоции через хоткеи akari:**
3. Эмо-модуль: детекторы combo (Angry/Shock/Love/Cry) с гистерезисом и удержанием → `HotkeyTriggerRequest {hotkeyID:"Angry Sign"|"Shock Sign"|"Heart Eyes"|"Eyes Cry"}`; сброс → `"Remove Expressions"`; fallback `ExpressionActivationRequest` по `.exp3.json` с авто-деактивацией по таймеру. Лимиты: ≤1 хоткей/5 кадров, очередь 32, debounce.
4. Подписки: `EventSubscriptionRequest` на `ModelLoadedEvent`, `ModelConfigChangedEvent`, `HotkeyTriggeredEvent` (+ `ExpressionToggledEvent`, если VTS beta).

**P1 — синтез подъёма бровей:**
5. Из `HighDetailFacePoints` (brow inner/center/outer) + нейтральной базы калибровки получить `BrowRaiseL/R`; комбинировать с browLowerer; лить в `Brows` (akari) и/или кастомные `KV_Brow*` параметры.

**P1 — качество:**
6. 1€ filter для брови/головы; авто-сброс калибровки при потере лица; порогиblink из двух-состояния калибровки; честный faceFound + weight-фейд при возврате.
7. Probe-автоопределение маппинга (опционально, при старте по команде `--probe`): инжект→чтение→дифференциал для всех входов, автозапись scale/offset/знак в config.json.

**P2 — доп. каналы akari:**
8. `MouthX` ← JawSlide/LipStretcher; `TongueOut` как игривый пресет; CheekPuff — не мапплен у akari (не тратить на него усилия для этой модели, но оставить для других).
9. Проверить конфликт с OpenSeeFaceTracker-плагином (errorID 454 при пересечении входов).
10. UDP-обнаружение VTS на порту 47779 (`VTubeStudioAPIStateBroadcast`) как опция авто-поиска вместо хардкода 8001.

**Источники (ссылки):**
- Официальный API VTS: https://github.com/DenchiSoft/VTubeStudio (README.md, Events/README.md, Files/ErrorID.cs, Files/HotkeyAction.cs)
- Wiki VTS: https://github.com/DenchiSoft/VTubeStudio/wiki ; список плагинов: .../wiki/Plugins
- UDP iPhone-трекинг (52 ARKit blendshape): https://github.com/DenchiSoft/VTubeStudioBlendshapeUDPReceiverTest
- Pipe2VTube: https://github.com/pgalonza/Pipe2VTube ; ARVTubeLink: https://github.com/Kalyn-Voris/ARVTubeLink
- VR-to-VTuber: https://github.com/fukustarVT/VR-to-VTuber ; AndroidMoCap: https://github.com/guyiome/AndroidMoCap
- rusty-bridge: https://github.com/ovROG/rusty-bridge ; SnenkBridge: https://github.com/FaeyUmbrea/SnenkBridge ; VBridger docs: https://github.com/PiPuProductions/VBridger-Documentation
- Kinect-аналоги: https://github.com/TakenokoTech/KinectVTuber ; https://github.com/exp3/AzureKinect_VT ; https://github.com/m2wasabi/KinectV2VRM ; https://github.com/daifuk-lana/360KinectGum
- VTS Brain: https://github.com/shayanlatif859/VTS-Brain ; vts-mouse-fallback: https://github.com/99oblivius/vts-mouse-fallback
- Библиотеки: pyvts https://github.com/Genteki/pyvts ; VTubeStudioJS https://github.com/Hawkbat/VTubeStudioJS ; vtubestudio-rs https://github.com/walfie/vtubestudio-rs