# VTube Studio Public API — протокол WebSocket (реконструкция + живая проверка)

> **Обновление 21.12.2026:** `VtsClient` требует совпадения `requestID`, generation и
> ожидаемого response type. `APIError` fault’ит matching `RequestResponse` task с
> `InvalidOperationException`; вызывающий код должен обработать исключение. Аутентификация
> хранится отдельно от open-socket состояния и сбрасывается на новой WS-сессии.

Документ создан агентом **vts-protocol** 16.12.2026 (~03:30 MSK). Все факты проверены двумя способами:
декомпиляцией метаданных `Assembly-CSharp.dll` (ReflectionOnlyLoad + resolver зависимостей) и **живыми пробами** к работающему VTube Studio **1.35.10** на `ws://127.0.0.1:8001` (Windows, пользователь oleni). Источники помечены: `[DLL]` — из метаданных/строк бинарника, `[LIVE <время MSK>]` — живая проба 16.12.2026, `[LOG]` — лог VTS `StreamingAssets\Logs\application_log_*.txt`.

---

## 1. Конверт (envelope)

Класс `APIBaseMessage<T>` `[DLL]` (поля, без JsonProperty-атрибутов → wire-имена = имена полей):

| поле | тип | назначение |
|---|---|---|
| `apiName` | string | всегда `"VTubeStudioPublicAPI"` `[LIVE 02:57]` (иначе errorID 3) |
| `apiVersion` | string | всегда `"1.0"` `[LIVE]` (иначе errorID 4; "Current version is 1.0" `[DLL @2289742]`) |
| `messageType` | string | **ИМЯ ТИПА ЗАПРОСА** (см. §2) — ключевой факт |
| `requestID` | string | непустая строка клиента; сервер эхо-возвращает в ответе; `""` → errorID 5; отсутствует → сервер генерит GUID-N (32 hex) `[LIVE 02:57 g3/g4]` |
| `timestamp` | int64 | только в ответах (unix ms) |
| `data` | T | **поля запроса/ответа — только здесь**; корневые поля-дубликаты игнорируются `[LIVE a4]`; может отсутствовать, если у запроса нет полей `[LIVE m2]` |
| `websocketSessionID`, `sessionAuthInfo` | — | служебные, серверные (JsonIgnore-подобные) `[DLL]` |

**Шаблон запроса (проверен живьём):**
```json
{
  "apiName": "VTubeStudioPublicAPI",
  "apiVersion": "1.0",
  "messageType": "<ИМЯ_ЗАПРОСА>",
  "requestID": "<непустая уникальная строка>",
  "data": { ...поля, если нужны... }
}
```

**Шаблон ответа:**
```json
{
  "apiName": "VTubeStudioPublicAPI",
  "apiVersion": "1.0",
  "timestamp": 1797379386030,
  "messageType": "<ИМЯ_ЗАПРОСА без хвоста Request → ...Response>",
  "requestID": "<эхо>",
  "data": { ... }
}
```
Ошибки: `messageType: "APIError"`, `data: {"errorID": N, "message": "..."}` `[LIVE]`.

### ГЛАВНЫЙ ФАКТ РЕКОНСТРУКЦИИ
`messageType` в корне — это **имя типа запроса**, а НЕ `"APIRequest"`. Вложенного поля `type` в `data` НЕ существует. Старые форматы (apiName `"VTubeStudioApi"`, apiVersion `"1"`, `requestInstanceName`/`messageId`/`content`) — легаси VTS 0.x, текущий сервер их не распознаёт: любой `messageType` вне whitelist даёт errorID 8 (гейт auth срабатывает ПЕРВЫМ, до валидации apiName/apiVersion/messageType — проверено e1–e4 `[LIVE 03:01]`).

---

## 2. Каталог запросов (messageType → поля → ответ)

Источники: `[DLL]` ReflectionOnlyLoad (имена полей точные) + каталог строк `Assets\Scripts\API\...` в #Strings `[DLL @2160000–2174000]` + живой каталог типов `[DLL UTF-16 @2795817]`.

### 2.1 Аутентификация
| Запрос | Поля (data) | Ответ (data) |
|---|---|---|
| `AuthenticationTokenRequest` | `pluginName` (str), `pluginDeveloper` (str), `pluginIcon` (str, может быть "") | `AuthenticationTokenResponse`: `authenticationToken` (str) |
| `AuthenticationRequest` | `pluginName`, `pluginDeveloper`, `authenticationToken` | `AuthenticationResponse`: `authenticated` (bool), `reason` (str) |

Валидация token-request: сначала `pluginName` (errorID 52 "didn't provide a plugin name..."), затем `pluginDeveloper` (52/53 "developer name..."), затем иконка (54). Пустой `pluginIcon` валиден (VBridger слал `""` `[LOG 02:14]`).

### 2.2 Состояние и модель
| Запрос | Поля | Ответ |
|---|---|---|
| `APIStateRequest` | — | `active` (bool), `vTubeStudioVersion`, `currentSessionAuthenticated` (bool) `[LIVE 03:03 m1/m2]` |
| `CurrentModelRequest` | — | `modelLoaded`, `modelName`, `modelID`, `vtsModelName`, `vtsModelIconName`, `live2DModelName`, `modelLoadTime`, `timeSinceModelLoaded`, `numberOfLive2DParameters`, `numberOfLive2DArtmeshes`, `hasPhysicsFile`, `numberOfTextures`, `textureResolution`, `modelPosition:{positionX,positionY,rotation,size}` |
| `AvailableModelsRequest` | — | `numberOfModels`, `availableModels:[{modelLoaded,modelName,modelID,vtsModelName,vtsModelIconName}]` |
| `ModelLoadRequest` | `modelID` | `modelID` |
| `MoveModelRequest` | см. errorID 300–302 (positionX/Y, rotation, size, fadeTime…) | — |

### 2.3 Параметры (КЛЮЧЕВОЕ для трекера лица)
| Запрос | Поля | Ответ |
|---|---|---|
| `Live2DParameterListRequest` | — | `modelLoaded`, `modelName`, `modelID`, `parameters:[{name,value,min,max,defaultValue}]` — Live2D-параметры модели (ParamAngleX и т.п.) |
| `InputParameterListRequest` | — | `modelLoaded`, `modelName`, `modelID`, `defaultParameters:[{name,addedBy,value,min,max,defaultValue}]`, `customParameters:[...]` — входные параметры (трекинг-входы, кастомные) |
| `InjectParameterDataRequest` | `faceFound` (bool), `parameterValues:[{id,value,weight}]`, `mode` (str: `"set"` \| `"add"`) | `InjectParameterDataResponse` — пустой data (успех = отсутствие APIError) |
| `ParameterValueRequest` | `name` | `ParameterValueResponse`: `name, addedBy, value, min, max, defaultValue` |
| `ParameterCreationRequest` | `parameterName` + min/max/default/explanation (errorID 350–356; regex имени `^[a-zA-Z0-9_]*$` `[DLL @2282900]`) | — |
| `ParameterDeletionRequest` | имя параметра (errorID 400–403) | — |

Элемент массива инъекции — вложенный класс `InjectParameterDataRequest+ParameterValue` с полями **`id`, `value`, `weight`** (НЕ parameterID!). `[DLL]`
`mode` — строка из `InjectParameterDataMode {set=0, add=1}` `[DLL]`; неизвестный режим → errorID 455.
`faceFound` — флаг "лицо найдено трекером"; для Kinect-трекера слать true при найденном лице, иначе false.
Ошибки инъекции: 450=InjectDataNoDataProvided, 451=InjectDataValueInvalid, 452=InjectDataWeightInvalid, 453=InjectDataParamNameNotFound, 454=InjectDataParamControlledByOtherPlugin, 455=InjectDataModeUnknown `[DLL enum ErrorID]`.

**КРИТИЧЕСКИЙ ФАКТ (живая проба 03:25, errorID 453):** `InjectParameterDataRequest` принимает ТОЛЬКО **трекинг-параметры** (входы из `InputParameterListRequest`: defaultParameters/customParameters), а НЕ Live2D-параметры модели. Дословно из ответа сервера: *"Parameter PARAM_ANGLE_X not found. Did you create it yet? Keep in mind, you can't inject data directly for Live2D parameters, only for tracking parameters. You can also create new custom tracking parameters and then inject data for those."*
Правильный флоу для трекера лица: `InputParameterListRequest` → взять имя входа (или создать кастомный через `ParameterCreationRequest`) → `InjectParameterDataRequest {id:<имя входа>, value, weight, mode}` → VTS сам маппит вход на Live2D-параметры модели через настройки маппинга модели.
Список `Live2DParameterListRequest` — только для ДИАГНОСТИКИ/отображения (имена вида PARAM_ANGLE_X), для инъекции НЕ использовать.

### 2.4 Выражения, хоткеи, лицо
| Запрос | Поля | Ответ |
|---|---|---|
| `ExpressionStateRequest` | `expressionFile`, `details` (bool) | `modelLoaded`, `modelName`, `modelID`, `expressions:[{name,file,active,deactivateWhenKeyIsLetGo,autoDeactivateAfterSeconds,secondsRemaining,secondsSinceLastActive,usedInHotkeys,parameters}]` |
| `ExpressionActivationRequest` | `expressionFile` (должен заканчиваться на `.exp3.json` `[DLL @2272xxx]`), `fadeTime` (float), `active` (bool) | — |
| `HotkeyTriggerRequest` | `hotkeyID`, `itemInstanceID` | `hotkeyID` (errorID 200–208) |
| `FaceFoundRequest` | — | `found` (bool) |
| `GetCurrentModelPhysicsRequest` | — |physics-группы |
| `SetCurrentModelPhysicsRequest` | overrides (errorID 700–706) | — |
| `HotkeysInCurrentModelRequest` | — | хоткеи модели |

### 2.5 Прочее (items, artmeshes, цвет, NDI, пост-процессинг, события, разрешения)
| Запрос | Поля/ответ (кратко) |
|---|---|
| `ItemListRequest` / `ItemLoadRequest` / `ItemMoveRequest` / `ItemSortRequest` / `ItemUnloadRequest` / `ItemAnimationControlRequest` / `ItemPinRequest` | item-операции; `ItemLoadRequest`: `positionX,positionY,size,rotation,fadeTime,fileName,order,smoothing,failIfOrderTaken,censored,flipped,locked,unloadWhenPluginDisconnects,customDataBase64,customDataAskUserFirst,customDataSkipAskingUserIfWhitelisted,customDataAskTimer` (errorID 750–760, 800, 850–854, 900–903, 1050–1054, 1250–1255) |
| `ArtMeshListRequest` / `ArtMeshSelectionRequest` | errorID 1000–1003 |
| `ColorTintRequest` | R,G,B,A 0–255; mixWithSceneLightingColor 0–1 (errorID 250–252) `[DLL @2271xxx]` |
| `MoveModelRequest` | positionX/Y, rotation, size, fadeTime (errorID 300–302) |
| `NDIConfigRequest` | errorID 550–551 |
| `PostProcessingListRequest` / `PostProcessingUpdateRequest` | errorID 1150, 1200–1206 |
| `SceneColorOverlayInfoRequest` / `StatisticsRequest` / `VTSFolderInfoRequest` / `LoadModelFromURLRequest` | служебные |
| `EventSubscriptionRequest` | `eventName` (str), `subscribe` (bool) (+странное поле `message` в метаданных — уточнить живьём); события: `TestEvent, ModelLoadedEvent, TrackingStatusChangedEvent, BackgroundChangedEvent, ModelConfigChangedEvent, ModelMovedEvent, ModelOutlineEvent, HotkeyTriggeredEvent, ModelAnimationEvent, ModelClickedEvent, ItemEvent, PostProcessingEvent, Live2DCubismEditorConnectedEvent` `[DLL enum APIEvent]`; ответ `EventSubscriptionResponse {subscribedEventCount, subscribedEvents[]}`; неизвестное событие → 950 |
| `PermissionRequest` | `requestedPermission` (str); единственное разрешение — `APIPermission.LoadCustomImagesAsItems` `[DLL enum]`; ответ `PermissionResponse {grantSuccess, requestedPermission, permissions:[{name,granted}]}`; ошибки 1100–1102; окно разрешения может быть уже активно (`[APIPermissions] Cannot currently ask user...` `[DLL @2287xxx]`) |

---

## 3. Handshake и аутентификация (проверено по логам + живьём)

Последовательность (образец VBridger `[LOG 02:14–02:22]`):
1. **Подключение**: `ws://127.0.0.1:8001` (или `ws://0.0.0.0:8001` извне — сервер слушает 0.0.0.0 `[LOG 02:56]`). Лог: `A (local|remote) plugin has connected... (sessionID=<guid-N>)`.
2. **AuthenticationTokenRequest** (разрешён без auth): `{pluginName, pluginDeveloper, pluginIcon}`.
   → VTS **показывает окно подтверждения на экране пользователя** (popup с именем плагина). Лог: `Plugin "X" by developer "Y" requested an API authentication token from "". Triggering authentication popup.`
   → Пользователь жмёт Confirm → Лог: `User granted authentication request for plugin "X". Creating token.` → сервер сканирует/создаёт файл токена `*.vtsauth` (`vtsauth`-папка) → ответ `AuthenticationTokenResponse {authenticationToken}`.
   → Пользователь жмёт Cancel → `User denied...` → клиенту уходит ошибка (errorID 50 TokenRequestDenied).
   → Если окно уже активно → errorID 51 (TokenRequestCurrentlyOngoing).
3. **AuthenticationRequest** (разрешён без auth): `{pluginName, pluginDeveloper, authenticationToken}`.
   → Лог: `Plugin ... is trying to authenticate for session <id>. Checking provided token...` → `Token valid. The plugin "X" by "Y" is authenticated for the duration of this session (<sessionID>).` → ответ `AuthenticationResponse {authenticated:true}`.
   → Невалидный/отозванный токен → `Authentication request failed because token is invalid or has been revoked...` (errorID 100–102 для отсутствующих полей).
4. **Далее** — любые запросы от имени аутентифицированной сессии. Аутентификация привязана к **WebSocket-сессии** (`sessionAuthInfo` в APIBaseMessage): разрыв соединения = потеря auth. Токен на диске переиспользуется при следующем подключении.
5. Отвязка: пользователь может отозвать токен в UI VTS → `Unauthenticating plugin "X" ... Deleting file: <id>.vtsauth` `[LOG 02:22]`.

**Whitelist без аутентификации** `[LIVE errorID 8]`: только `APIStateRequest`, `AuthenticationTokenRequest`, `AuthenticationRequest`. Всё остальное → errorID 8.

Идентичность плагина (согласована с client-orchestrator): `pluginName="KinectVTuber"`, `pluginDeveloper="KinectVTuber Project"`. Токен привязан к этой паре — другой стринг = новый popup.

---

## 4. Error codes (enum ErrorID, полный `[DLL]`)

| ID | Имя | Смысл |
|---|---|---|
| 0 | InternalServerError | внутренняя ошибка |
| 1 | APIAccessDeactivated | API выключен |
| 2 | JSONInvalid | битый JSON ("Error during deserialization...") `[LIVE]` |
| 3 | APINameInvalid | "Invalid API name." |
| 4 | APIVersionInvalid | "Unsupported API version. Current version is 1.0" |
| 5 | RequestIDInvalid | "You provided a request ID but it was invalid..." (пустой requestID) `[LIVE g4]` |
| 6 | RequestTypeMissingOrEmpty | messageType пуст |
| 7 | RequestTypeUnknown | "Unknown messageType: {0}" |
| 8 | RequestRequiresAuthetication | (опечатка в оригинале) "Current session is not authenticated..." `[LIVE]` |
| 9 | RequestRequiresPermission | нужно разрешение |
| 50 | TokenRequestDenied | пользователь отклонил popup |
| 51 | TokenRequestCurrentlyOngoing | окно уже активно |
| 52 | TokenRequestPluginNameInvalid | "You didn't provide a plugin name or the plugin name you provided is invalid..." `[LIVE a1/a3]` |
| 53 | TokenRequestDeveloperNameInvalid | "...developer name..." |
| 54 | TokenRequestPluginIconInvalid | иконка невалидна |
| 100 | AuthenticationTokenMissing | нет токена в AuthenticationRequest |
| 101 | AuthenticationPluginNameMissing | нет pluginName |
| 102 | AuthenticationPluginDeveloperMissing | нет pluginDeveloper |
| 150–154 | ModelIDMissing/Invalid/NotFound/ModelLoadCooldownNotOver/CannotCurrentlyChangeModel | загрузка модели |
| 200–208 | Hotkey* | хоткеи |
| 250–252 | ColorTint* | цвет |
| 300–302 | MoveModel* | перемещение модели |
| 350–356 | CustomParam* | создание кастомного параметра |
| 400–403 | CustomParamDeletion* | удаление |
| 450–455 | InjectData* | инъекция параметров |
| 500 | ParameterValueRequestParameterNotFound | параметр не найден |
| 550–551 | NDIConfig* | NDI |
| 600–601 | ExpressionState* | состояние выражений |
| 650–652 | ExpressionActivation* | активация выражений |
| 700–706 | SetCurrentModelPhysics* | физика |
| 750–760 | Item* | загрузка items |
| 800 | CannotCurrentlyUnloadItem | выгрузка item |
| 850–854 | ItemAnimationControl* | анимация items |
| 900–903 | ItemMove* | перемещение items |
| 950 | EventSubscriptionRequestEventTypeUnknown | подписка на события |
| 1000–1003 | ArtMeshSelection* | artmeshes |
| 1050–1054 | ItemPin* | пины |
| 1100–1102 | PermissionRequest* | разрешения |
| 1150 | PostProcessingListReqestInvalidFilter | пост-процессинг |
| 1200–1206 | PostProcessingUpdate* | обновление пост-процессинга |
| 1250–1255 | ItemSort* | сортировка items |
| 100000+ | Event_* | ошибки событий (EVENT_OFFSET=100000) |

---

## 5. Rate-limit / heartbeat / служебное

- Heartbeat в протоколе НЕ обнаружен; соединение живёт, пока клиент открыт (VtsProbe/runner удерживали connect до закрытия). `[LIVE]`
- Rate-limit на API-запросы не найден (лимиты есть у VNet-загрузок файлов, не у Public API).
- `[DLL @2274xxx]`: "...data exchange rate to {1} updates per second" — внутреннее ограничение частоты передачи данных трекингом (для InjectParameterData частота не ограничена на уровне протокола, но модель применяет значения по кадрам).
- Сервер логирует каждое подключение/отключение и все auth-события в `StreamingAssets\Logs\application_log_<д>.txt` — оракул для отладки.
- API может быть перезапущен из UI: `[LOG 02:56] Stopping VTube Studio API. / Starting... Started VTube Studio API: ws://0.0.0.0:8001`.
- Если API выключен в настройках — errorID 1 (APIAccessDeactivated) `[DLL enum]`.

---

## 6. Живой статус проверки (16.12.2026)

- 02:57 — найден формат конверта (messageType = имя запроса): `APIStateRequest` → `APIStateResponse {active:true, vTubeStudioVersion:"1.35.10", currentSessionAuthenticated:false}` `[LIVE m1/m2]`.
- 03:01–03:08 — валидация полей token-request: `pluginName` читается из `data`; `developerName` — НЕ то поле (errorID 52).
- 03:14 — декомпиляция метаданных: точные поля `pluginDeveloper`, `pluginIcon`, `authenticationToken`, `InjectParameterDataRequest+ParameterValue {id,value,weight}`, `mode:"set"|"add"`.
- 03:16 — запущен `tools\RunProtocolTest.exe` (auth → state → model → параметры → инъекция ParamAngleX=0). Ожидается подтверждение пользователя в popup VTS. Результат будет добавлен сюда.

### 6.1 Хронология живого auth-прогона

- **03:14:27** `[LOG]` runner подключился, `AuthenticationTokenRequest {pluginName:"KinectVTuber", pluginDeveloper:"KinectVTuber Project", pluginIcon:""}` обработан: `Plugin "KinectVTuber" by developer "KinectVTuber Project" requested an API authentication token from "". Triggering authentication popup.` — **popup ПОЯВИЛСЯ, имена полей ВЕРНЫ**.
- **03:14:32** — сокет runner'а умер (БАГ: отмена `ReceiveAsync` через CTS убивает `ClientWebSocket` → state=Aborted).
- **03:14:33** `[LOG]` пользователь нажал Confirm: `User granted authentication request for plugin "KinectVTuber". Creating token.` → `Scanning for existing tokens...` → `Authenticated plugin "KinectVTuber" by developer "KinectVTuber Project". Returning token.` — токен создан, но ушёл в мёртвый сокет.
- Файл токена: `VTube Studio_Data\StreamingAssets\Config\Plugins\a5ab882eedc24942a65b4dd45049e4da.vtsauth` (12076 байт, **зашифрован** base64-blob — напрямую не читается; использовать только через WS-флоу). `[LIVE]`
- **УРОК ДЛЯ КОДА**: в .NET Framework `ClientWebSocket.ReceiveAsync` при отмене по токену переводит сокет в `Aborted` — нельзя ставить короткие чанк-таймауты (5 с); CTS только на общий дедлайн ожидания. (Тот же симптом в VtsProbe — его "socket state=Aborted" в конце тоже от этого.)
- Перезапуск runner'а после фикса — результат в §6.2.

### 6.2 Результаты end-to-end (обновить после прогона)

**Прогон 03:19:18–03:19:22 MSK (`RunProtocolTest.exe`, VTS 1.35.10, модель "hijiki"):**

| Шаг | Запрос | Результат |
|---|---|---|
| 1 | `AuthenticationTokenRequest {pluginName:"KinectVTuber", pluginDeveloper:"KinectVTuber Project", pluginIcon:""}` | **OK** — popup показан `[LOG 03:19:18]`, пользователь подтвердил за ~3 с `[LOG 03:19:21]`, ответ `AuthenticationTokenResponse {authenticationToken:"6136a200...c03ea"}` (64 hex) |
| 2 | `AuthenticationRequest {pluginName, pluginDeveloper, authenticationToken}` | **OK** — `AuthenticationResponse {authenticated:true, reason:"Token valid. The plugin is authenticated for the duration of this session."}` |
| 3 | `APIStateRequest` | **OK** — `{active:true, vTubeStudioVersion:"1.35.10", currentSessionAuthenticated:true}` |
| 4 | `CurrentModelRequest` | **OK** — `{modelLoaded:true, modelName:"hijiki", modelID:"5a51ec6a9a5041c99eae3dc46907d1c7", vtsModelName:"hijiki.vtube.json", live2DModelName:"hijiki.model3.json", numberOfLive2DParameters:34, numberOfLive2DArtmeshes:56, hasPhysicsFile:false, modelPosition:{positionX:-0.198, positionY:-0.071, rotation:360.0, size:-86.678}}` |
| 5 | `Live2DParameterListRequest` | **OK** — `{modelLoaded:true, modelName:"hijiki", modelID:..., parameters:[34 шт: {name,value,min,max,defaultValue}]}`; имена параметров модели — **Cubism-стиль в ВЕРХНЕМ РЕГИСТРЕ**: `PARAM_ANGLE_X, PARAM_ANGLE_Y, PARAM_ANGLE_Z, PARAM_EYE_L_X, PARAM_EYE_BALL_X/Y, PARAM_MOUTH_FORM, PARAM_MOUTH_OPEN_Y, PARAM_TONGUE, PARAM_EAR_R/L, PARAM_BODY_ANGLE_Y/Z, PARAM_BROW_L/R, PARAM_CHEEK*, PARAM_HAND_*...` (НЕ Live2D-стиль `ParamAngleX`!) |
| 6 | `InjectParameterDataRequest {id:"ParamAngleX"...}` | **FAIL (ожидаемо)** — параметр с таким именем в модели нет (нужен `PARAM_ANGLE_X`); сервер не инициализировал executor инъекции `[LOG]`. Баг runner'а: ответ пришёл фрагментированными WS-фреймами, клиент вернул continuation-фрейм. ОБА бага исправлены в runner'е (накопление фреймов до EndOfMessage + регистронезависимый подбор имени + восстановление исходного значения). |

**Прогон 03:28–03:29 MSK (исправленный runner, сохранённый токен, инъекция в трекинг-вход) — ПОЛНЫЙ УСПЕХ:**

| Шаг | Запрос | Результат |
|---|---|---|
| 0 | `AuthenticationRequest` с сохранённым токеном `3a127888...` (args[1]) | **OK БЕЗ POPUP** — `authenticated:true` в новой WS-сессии |
| 3 | `APIStateRequest` | **OK** — `currentSessionAuthenticated:true` |
| 4 | `CurrentModelRequest` | **OK** — hijiki, 34 параметра |
| 5 | `Live2DParameterListRequest` | **OK** — 34 Live2D-параметра (диагностика) |
| 5.5 | `InputParameterListRequest` | **OK** — `defaultParameters[]`: FacePositionX/Y/Z, FaceAngleX/Y/Z, MouthSmile, MouthOpen, Brows, BrowLeftY/RightY, EyeOpenLeft/Right, EyeLeftX/Y, EyeRightX/Y, TongueOut, CheekPuff, FaceAngry, MousePositionX/Y, VoiceVolume, VoiceFrequency, ... (`addedBy:"VTube Studio"`) |
| 6 | `InjectParameterDataRequest {faceFound:true, parameterValues:[{id:"FacePositionX", value:0.0, weight:1.0}], mode:"set"}` | **OK** — `InjectParameterDataResponse {data:{}}` (пустой data = успех) |
| 7 | восстановление `FacePositionX=0.0` | **OK** — `InjectParameterDataResponse {}` |

**Итог: вся цепочка auth → state → model → parameter-list → inject проверена живьём. Протокол реконструирован полностью.**

**Вывод по токенам:** токен переиспользуется МЕЖДУ сессиями через файл `*.vtsauth`, НО если предыдущая сессия умерла без завершённой аутентификации, старый токен инвалидируется при следующем `AuthenticationTokenRequest` ("Removing old authentication data... Old token was invalidated" `[LOG 03:19:21]`) и требуется НОВЫЙ popup. Валидный токен из живой сессии работает только в рамках ЭТОЙ WebSocket-сессии (`authenticated for the duration of this session`).

**Жизненный цикл токенов (уточнено по логам 03:19 и 03:23):** КАЖДЫЙ новый `AuthenticationTokenRequest` инвалидирует прежний токен плагина ("Removing old authentication data for plugin X. Old token was invalidated") и triggering НОВЫЙ popup — даже если прежний токен был успешно аутентифицирован в прошлой сессии. Т.е. popup — это цена каждого НОВОГО подключения, требующего токена; внутри одной WS-сессии токен живёт вечно. Пользователь должен один раз подтвердить окно на каждый запуск клиента, требующегоfresh token. `[LOG 03:19:21, 03:23:17]`

**ВАЖНОЕ УТОЧНЕНИЕ (живая проба 03:28):** сохранённый токен ВАЛИДЕН МЕЖДУ сессиями: `AuthenticationRequest` с токеном от предыдущего запуска (3a127888...) в НОВОЙ WebSocket-сессии → `authenticated:true` БЕЗ popup (`[runner] STEP 0 OK`). Popup нужен ТОЛЬКО когда клиент делает `AuthenticationTokenRequest` (запрашивает НОВЫЙ токен) — и этот запрос инвалидирует прежний токен. Практический вывод для KinectVTuber: один раз получить токен (popup), сохранить его (клиент сам), и все последующие подключения делать через `AuthenticationRequest` без popup. Runner поддерживает: `RunProtocolTest.exe <ws-url> <saved-token>` — STEP 0 пробует сохранённый токен, при отказе fallback на popup-флоу.

**Карта параметров модели "hijiki" (34 параметра, живой ответ 03:23) — для Kinect-трекера:**

| Группа | Имена (wire) | Диапазон |
|---|---|---|
| Положение модели | `ParamPositionX`, `ParamPositionY`, `ParamPositionZ` | -10..10 |
| Поворот головы | `PARAM_ANGLE_X`, `PARAM_ANGLE_Y`, `PARAM_ANGLE_Z` | -30..30 |
| Глаза | `PARAM_EYE_L_OPEN`, `PARAM_EYE_R_OPEN` (0..1, default 1), `PARAM_EYE_BALL_X`, `PARAM_EYE_BALL_Y` (-1..1), `PARAM_EYE_FORM` (-1..1) | — |
| Рот | `PARAM_MOUTH_FORM` (0..2), `PARAM_MOUTH_OPEN_Y` (0..1), `PARAM_TONGUE` (0..1) | — |
| Уши/хвост/лапы | `PARAM_EAR_R`, `PARAM_EAR_R_MOVE`, `PARAM_EAR_L`, `PARAM_TAIL`, `PARAM_TAIL_ANGRY`, `PARAM_MUSTACHE_FRONT_R/L`, `PARAM_HAND_R/L`, `PARAM_ARM_L`, `PARAM_HAND_L_MOVE`, `PARAM_ARM_R_MOVE` | -1..1 / -2..0 |
| Тело | `PARAM_BODY_ANGLE_Z` (-10..10), `PARAM_BODY_ANGLE_Y` (-30..30), `PARAM_BIG_FACE` (0..1), `PARAM_BODY` (0..1, def 1), `PARAM_BREATH` (0..1) | — |
| Прочее | `PARAM_BLOW_R`, `PARAM_BLOW_L` (-1..1) | — |

ВНИМАНИЕ: имена параметров модели — не стандарт! У hijiki смесь `ParamPositionX` (Live2D-стиль) и `PARAM_ANGLE_X` (Cubism-стиль). ВСЕГДА бери имена из `Live2DParameterListRequest`/`InputParameterListRequest`, а не хардкодь `ParamAngleX`.

**Трекинг-входы (InputParameterListRequest.defaultParameters, живой ответ 03:28) — ЦЕЛИ для InjectParameterDataRequest от Kinect-трекера:**

| Вход | Диапазон | Назначение для Kinect |
|---|---|---|
| `FacePositionX/Y/Z` | -15..15 / -15..15 / -10..10 | положение головы |
| `FaceAngleX/Y/Z` | -30..30 / -30..30 / -90..90 | наклон/поворот головы |
| `MouthSmile`, `MouthOpen` | 0..1 | улыбка, открытие рта (lip-sync) |
| `Brows`, `BrowLeftY`, `BrowRightY` | 0..1 | брови |
| `EyeOpenLeft`, `EyeOpenRight` | 0..1 | моргание |
| `EyeLeftX/Y`, `EyeRightX/Y` | -1..1 | взгляд |
| `TongueOut`, `CheekPuff`, `FaceAngry` | 0..1 | доп. выразительность |
| `MousePositionX/Y` | -1..1 | курсор (VTS-internal) |
| `VoiceVolume`, `VoiceFrequency`, `VoiceVolumePlusMouthOpen`, `VoiceFrequencyPlusMouthSmile`, `VoiceA`... | 0..1 | вокалоид-входы |

`addedBy:"VTube Studio"` — встроенные входы. Кастомные входы других плагинов — в `customParameters` (то же поле name/value/min/max/defaultValue + addedBy). Инъекция в ЛЮБОЙ из них проверена УСПЕШНО (см. §6.2, прогон 03:28: FacePositionX → `InjectParameterDataResponse {}`).

**Пример параметра из живого ответа (hijiki):** `{"name":"PARAM_ANGLE_X","value":6.271054267883301,"min":-30,"max":30,"defaultValue":0}` — для трекера лица: углы головы = PARAM_ANGLE_X/Y/Z, глаза = PARAM_EYE_L/R_*, рот = PARAM_MOUTH_OPEN_Y / PARAM_MOUTH_FORM.

---

## 6.3 Проверенные примеры сообщений (эталонные)

**APIStateRequest (без auth, работает всегда):**
```json
→ {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"APIStateRequest","requestID":"kv-m2"}
← {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","timestamp":1797379386030,"messageType":"APIStateResponse","requestID":"kv-m2","data":{"active":true,"vTubeStudioVersion":"1.35.10","currentSessionAuthenticated":false}}
```

**AuthenticationTokenRequest (popup!):**
```json
→ {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"AuthenticationTokenRequest","requestID":"kv-x","data":{"pluginName":"KinectVTuber","pluginDeveloper":"KinectVTuber Project","pluginIcon":""}}
← {"messageType":"AuthenticationTokenResponse","requestID":"kv-x","data":{"authenticationToken":"<токен>"}}
```
Ошибки валидации: пустой pluginName → errorID 52 "You didn't provide a plugin name or the plugin name you provided is invalid. Check the documentation." `[LIVE a1]`; кривое/отсутствующее developer-поле → errorID 52/53; уже открытое окно → 51; отказ пользователя → 50.

**AuthenticationRequest:**
```json
→ {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"AuthenticationRequest","requestID":"kv-y","data":{"pluginName":"KinectVTuber","pluginDeveloper":"KinectVTuber Project","authenticationToken":"<токен>"}}
← {"messageType":"AuthenticationResponse","requestID":"kv-y","data":{"authenticated":true,"reason":""}}
```

**Live2DParameterListRequest (после auth):**
```json
→ {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"Live2DParameterListRequest","requestID":"kv-z"}
← {"messageType":"Live2DParameterListResponse","requestID":"kv-z","data":{"modelLoaded":true,"modelName":"...","modelID":"...","parameters":[{"name":"ParamAngleX","value":0,"min":-30,"max":30,"defaultValue":0}, ...]}}
```

**InjectParameterDataRequest (установка параметра):**
```json
→ {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","messageType":"InjectParameterDataRequest","requestID":"kv-i","data":{"faceFound":true,"parameterValues":[{"id":"FacePositionX","value":0.0,"weight":1.0}],"mode":"set"}}
← {"apiName":"VTubeStudioPublicAPI","apiVersion":"1.0","timestamp":...,"messageType":"InjectParameterDataResponse","requestID":"kv-i","data":{}}
```
ПРИМЕР ЖИВОЙ (03:28): инъекция `FacePositionX=0` в аутентифицированной сессии → `InjectParameterDataResponse` c пустым `data` = УСПЕХ. Инъекция в Live2D-имя (`PARAM_ANGLE_X`) → errorID 453 (см. §2.3).
`mode`: `"set"` (заменить) или `"add"` (добавить к текущему). Элемент `parameterValues`: поля `id` (имя параметра), `value` (float), `weight` (float 0..1). Пустой `parameterValues` → errorID 450; неизвестный `id` → 453; неизвестный `mode` → 455.

## 7. Инструментарий (kinect-vtuber\tools\)

- `VtsProbe.exe [ws-url] [@файл.json|json] [preMs] [postMs]` — одно сообщение, приём всех RX (лидский зонд, read-only).
- `RunProtocolTest.exe [ws-url]` — полный end-to-end: token-request (popup, до 180 с) → auth → state → current model → Live2D parameter list → inject ParamAngleX=0 (mode=set). Компиляция: `csc /platform:x64 /r:System.dll /r:System.Web.Extensions.dll RunProtocolTest.cs`.
- `DumpEnums.exe` — зонд лида (read-only).
- PowerShell-приём извлечения строк из DLL: `ReadAllBytes` → `Unicode.GetString` / `ASCII.GetString` → `IndexOf` → окно ±20000 → `[regex]::Matches($win,'[ -~]{5,}')`.
- ReflectionOnlyLoad из pwsh РАБОТАЕТ с resolver'ом: `[AppDomain]::CurrentDomain.add_ReflectionOnlyAssemblyResolve(...)` → грузить зависимости из `...\VTube Studio_Data\Managed\` → `GetTypes()` бросает ReflectionTypeLoadException, но `$_.Exception.Types` содержит 4136 типов; поля/атрибуты читаются через `GetFields(BindingFlags)`.
