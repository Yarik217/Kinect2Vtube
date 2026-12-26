# RGB facial matrix tracking

Эта реализация вдохновлена алгоритмами LangCore/banana-live2d-player, но использует
собственный clean-room код. AGPL-код и программы установки из сторонних источников
не копируются.

## Python sidecar

`FaceLandmarker` запускается с `output_facial_transformation_matrixes=True`.
Ответ содержит сырые поля:

- `headMatrixValid`, `headYawDeg`, `headPitchDeg`, `headRollDeg`;
- `headX`, `headY`, `headZ` — translation из матрицы;
- `browL`, `browR`, `browAngleL/R`, `browFormL/R` и исходные scores бровей.

MediaPipe Python возвращает матрицу как `numpy.ndarray (4, 4)`. Парсер также
принимает плоские column-major последовательности и синтетические контейнеры;
NaN/Inf значения не попадают в JSON. Дополнительные поля не затрагивают
Pose/Hand Landmarkers и общий `relativeTicks`-тайминг.

## C# обработка

`RgbTrackingProcessor` выполняет отдельную калибровку головы и позиции:

- первая свежая матрица автоматически становится нейтральной; кнопка
  «Калибровать (бейслайн)» в GUI собирает несколько свежих матриц, усредняет
  offsets и сохраняет их в `rgb-calibration.txt` для следующего запуска;
- yaw/pitch/roll используют gains 1.18/1.28/1.08, sensitivity, mirror и deadzone;
- body X/Y нормализуются по дистанции, Z — логарифмической дистанции с yaw damping;
- нормализованные `BodyPosX/Y/Z` имеют приоритет над метрическими Kinect
  `HeadX/Y/Z` только в существующих `FacePositionX/Y/Z` mapping, когда матрица валидна.

`OneEuroFilter` работает на Kinect ticks. Eyes/mouth используют быстрый режим,
body position — медленный; mouth press/shrug имеют дополнительное heavy
сглаживание, upper/lower mouth — средний режим. Отдельные фильтры существуют
для каждого канала.
Между двумя detections значения интерполируются только при разрыве ≤100 мс.
Сырые blink scores по-прежнему идут через существующий per-eye latch и
RGB/IR nearest-result matching.

## Брови

```text
browY = clamp((outerUp*0.72 + innerUp*0.52 - down*1.15)*1.28, -1, 1)
angle = clamp((innerUp-down)*0.95, -1, 1)
form  = clamp((outerUp+innerUp*0.5-down)*0.85, -1, 1)
```

`BrowYL/BrowYR`, `BrowAngleL/R`, `BrowFormL/R` доступны как каналы для
пользовательских mapping. Стандартная VTS-таблица не добавляет непроверенные
Parameter IDs: сначала нужно проверить фактический `InputParameterListRequest` модели.
`ApplyBrowParameters` переводит signed brow Y в `[0,1]` только для записей,
происходящих из default `BrowLowerL/R` (включая single `Brows`). Custom
`BrowAngleL`/`BrowFormL` и их scale/offset/clamp не перезаписываются.

Дополнительные сырые каналы рта: `mouthPress`, `mouthShrug`, `mouthUpperUp`,
`mouthLowerDown`; в C# им соответствуют `MouthPress`, `MouthShrug`,
`MouthUpperUp`, `MouthLowerDown`.

## Проверка

```powershell
sidecar\.venv\Scripts\python.exe -B sidecar\self_test.py
# синтетические C# тесты: RgbTrackingTest, RgbClientTest, EngineTest,
# GateTest, MappingTest, EmotionTest
```

Для metric arm tracking по-прежнему предпочтительны данные Kinect skeleton;
нормализованные image landmarks не являются метрическими координатами рук.
