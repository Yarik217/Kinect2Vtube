# KinectVTuber Python sidecar

`server.py` is a local TCP server that runs MediaPipe Tasks Vision FaceLandmarker
on the CPU, with optional PoseLandmarker and HandLandmarker tracking on the same
decoded JPEG frames. It uses the virtual environment already installed in
`sidecar/.venv`; no Kinect, VTS, or other live injection is needed by the server
or its synthetic tests.

## Start

From the `kinect-vtuber` project directory in PowerShell:

```powershell
sidecar\.venv\Scripts\python.exe -B sidecar\server.py
```

The default listener is `127.0.0.1:47683`. The face model is
`sidecar/models/face_landmarker.task`; pose and hand models default to
`sidecar/models/pose_landmarker_full.task` and
`sidecar/models/hand_landmarker.task`. FaceLandmarker retains face blendshapes
and facial transformation matrices enabled. The command-line `--arms` and
`--hands` switches default to true for
this test; use `--no-arms` and/or `--no-hands` for face-only operation.

The pose model was copied from the donor
`C:\Temp\mc-skin-installed\models\pose_landmarker_full.task`. The hand model was
downloaded from the official MediaPipe URL:
<https://storage.googleapis.com/mediapipe-models/hand_landmarker/hand_landmarker/float16/1/hand_landmarker.task>

Optional arguments:

```powershell
# Face only, another port, and resize every decoded frame to 640x480.
sidecar\.venv\Scripts\python.exe -B sidecar\server.py --port 47684 --resize --no-arms --no-hands

# Explicit models, payload limit, and reduced-rate body/hand inference.
sidecar\.venv\Scripts\python.exe -B sidecar\server.py `
  --model sidecar\models\face_landmarker.task `
  --pose-model sidecar\models\pose_landmarker_full.task `
  --hand-model sidecar\models\hand_landmarker.task `
  --arms-every 3 --hands-every 2 `
  --max-payload-bytes 16777216
```

`--host` changes the bind address, `--model`/`--model-path` changes the model,
and `--resize` (also `--resize-640x480`) enables the optional 640x480 resize.
`--pose-model` and `--hand-model` select the other models. `--arms` and
`--hands` explicitly enable their detectors; `--no-arms` and `--no-hands`
disable them. Pose runs every `--arms-every` frames (default 3), and hands every
`--hands-every` frames (default 2); the latest fields are reused between runs.
Press Ctrl+C or send SIGTERM for graceful shutdown. Connections are handled one
at a time, and a connection may contain multiple requests.

## Wire protocol

Each request is:

1. One UTF-8 JSON object followed by `\n` (a preceding `\r` is also accepted).
2. Exactly `length` bytes of JPEG payload, with no additional delimiter.

The required header fields are all integers:

```json
{"sequence":1,"relativeTicks":10000000,"length":12345}
```

`relativeTicks` is the Kinect `TimeSpan` tick count. The payload length is a byte
count, not a character count. A client can pipeline another header immediately
after the payload; the server retains those bytes in its input buffer.

Each request produces exactly one newline-delimited JSON response. A no-face
response has neutral expression values:

```json
{"sequence":1,"relativeTicks":10000000,"faceFound":false,"blinkL":0.0,"blinkR":0.0,"browL":0.0,"browR":0.0,"gazeX":0.0,"gazeY":0.0,"jaw":0.0,"smile":0.0}
```

When a face is found, the response contains these values, calculated from the
MediaPipe blendshape category scores:

```text
blinkL = eyeBlinkLeft
blinkR = eyeBlinkRight
browL  = clamp((browOuterUpLeft * 0.72 + browInnerUp * 0.52
               - browDownLeft * 1.15) * 1.28, -1, 1)
browR  = clamp((browOuterUpRight * 0.72 + browInnerUp * 0.52
               - browDownRight * 1.15) * 1.28, -1, 1)
browAngleL = clamp((browInnerUp - browDownLeft) * 0.95, -1, 1)
browAngleR = clamp((browInnerUp - browDownRight) * 0.95, -1, 1)
browFormL = clamp((browOuterUpLeft + browInnerUp * 0.5
                   - browDownLeft) * 0.85, -1, 1)
browFormR = clamp((browOuterUpRight + browInnerUp * 0.5
                   - browDownRight) * 0.85, -1, 1)
gazeX  = (eyeLookOutLeft + eyeLookInRight
          - eyeLookInLeft - eyeLookOutRight) / 2
gazeY  = (eyeLookUpLeft + eyeLookUpRight
          - eyeLookDownLeft - eyeLookDownRight) / 2
jaw    = jawOpen
smile  = (mouthSmileLeft + mouthSmileRight
          - mouthFrownLeft - mouthFrownRight) / 2
mouthPress    = clamp01((mouthPressLeft + mouthPressRight) / 2)
mouthShrug    = clamp01((mouthShrugLower + mouthShrugUpper) / 2)
mouthUpperUp  = clamp01((mouthUpperUpLeft + mouthUpperUpRight) / 2)
mouthLowerDown = clamp01((mouthLowerDownLeft + mouthLowerDownRight) / 2)
```

`clamp(value, -1, 1)` means `max(-1, min(1, value))`. The diagnostic score
fields are `browOuterUpL = browOuterUpLeft`,
`browOuterUpR = browOuterUpRight`, `browInnerUp = browInnerUp`,
`browDownL = browDownLeft`, and `browDownR = browDownRight`. They are finite
floats and allow custom client mappings without another inference pass.
The four mouth channels above are raw averages, clamped only to the ARKit
`[0, 1]` score range (`clamp01(value) = max(0, min(1, value))`), with neutral
`0.0` defaults; no Python temporal filtering is applied. In particular, the
C# client applies its Heavy filtering to `mouthPress` and `mouthShrug`.

### Facial transformation matrices

Every response also contains `headMatrixValid` (a boolean), `headYawDeg`,
`headPitchDeg`, `headRollDeg`, `headX`, `headY`, and `headZ` (floats). With no
matrix, or with an invalid matrix, `headMatrixValid` is `false` and all six
numeric values are `0.0`:

```json
{"headMatrixValid":false,"headYawDeg":0.0,"headPitchDeg":0.0,"headRollDeg":0.0,"headX":0.0,"headY":0.0,"headZ":0.0}
```

MediaPipe's actual `facial_transformation_matrixes[0]` is a two-dimensional
numpy array with shape `(4, 4)`. It is read as `m[row, column]`; translation is
`m[0,3]`, `m[1,3]`, and `m[2,3]`. Nested mathematical row lists use the same
convention. A genuinely flat numeric sequence of 16 values is instead interpreted
as column-major, with translation at `flat[12]`, `flat[13]`, and `flat[14]`.
The parser does not use an ndarray's `.data` memoryview as a flat array.

For canonical rotation elements `r00`, `r10`, `r20`, `r21`, `r22`, `r11`, and
`r12`, the tracker-compatible camera-axis angles are:

```text
headYawDeg   = degrees(atan2(-r20, hypot(r00, r10)))  # camera Y
headPitchDeg = degrees(atan2(r21, r22))               # camera X
headRollDeg  = degrees(atan2(r10, r00))               # camera Z
```

At camera-Y gimbal lock, the finite fallback sets camera roll to zero and uses
`headPitchDeg = degrees(atan2(-r12, r11))`. No calibration or temporal filtering
is performed in Python; the C# client owns that processing.

Missing blendshape categories are treated as zero. If image decoding or
inference fails, the response retains `sequence` and `relativeTicks`, sets
`faceFound` to `false`, returns neutral expression values, and adds an `error`
string. Malformed headers, negative/oversized lengths, and truncated payloads
also produce an error response when possible; the affected connection is then
closed because its framing cannot be resynchronized safely. The listening
server remains available for later connections. Responses are sent with
`sendall`, without a buffered writer that could delay a response.

MediaPipe video timestamps are derived from `relativeTicks // 10000` (100 ns
Kinect ticks to milliseconds). The server keeps the timestamp strictly
increasing across requests and connections, even if a client reuses or decreases
the supplied tick count.

## Pose and hand fields

Every response also contains the additive pose/arm and hand fields below. When a
detector is disabled or has no result, `poseFound`/`handFoundL`/`handFoundR` are
false, landmark lists are empty, and numeric measurements are `0.0`; existing
face fields and framing are unchanged.

- `poseLandmarks` contains 33 normalized landmark objects with `x`, `y`, `z`,
  and `visibility`. `poseWorldLandmarks` contains the corresponding 33 world
  landmark objects when supplied by the model.
- `armUpperLeftY`, `armLowerLeftX`, `armUpperRightY`, and `armLowerRightX` are
  approximate angles in degrees, computed from pose landmarks 11/12 (shoulders),
  13/14 (elbows), and 15/16 (wrists). World landmarks are preferred, with
  normalized landmarks as a fallback. Upper-arm Y is the frontal angle from the
  downward vertical; lower-arm X is signed flexion in the Y/Z plane relative to
  the upper arm.
- `handFoundL` and `handFoundR` use MediaPipe's subject-handedness categories.
  `bothHandsFound` is true only when both valid 21-point hands are present.
  `handDistance` is the normalized image-plane Euclidean distance between the
  two wrist landmarks (landmark 0), not a measurement in metres.
- `handLeftOpen` and `handRightOpen` are in `[0, 1]`. Each is the average of
  five finger openness values, where a straight joint chain maps to 1 and a
  folded chain maps to 0. `handFingerOpenL` and `handFingerOpenR` contain those
  five values in thumb, index, middle, ring, pinky order. `handLandmarksL` and
  `handLandmarksR` contain the 21 normalized landmark objects when found.
- `handLeftAngleX/Z` and `handRightAngleX/Z` are approximate palm tilt angles
  in degrees derived from the wrist-to-middle-MCP direction; they are not a full
  hand-pose estimator.

Face, pose, and hand inference share the same decoded `mp.Image` and video
timestamp. Pose and hand results are sampled at their reduced rates and cached;
an optional detector failure produces neutral fields for that detector without
discarding a valid face result.

## Synthetic self-test

From the project directory, run:

```powershell
sidecar\.venv\Scripts\python.exe -B sidecar\self_test.py
```

The test generates a JPEG with OpenCV and checks blendshape and brow formulas,
both Category container forms, finite JSON serialization, flat and 2D numpy
facial matrices, camera-axis Euler angles (including zero translation and
gimbal lock), translation, pose/hand parsing and formulas, CLI defaults,
monotonic timestamps, blank/no-face responses, persistent requests, invalid
image and malformed-header errors, sequential reconnections, and graceful
shutdown. It uses an ephemeral local port and does not contact Kinect or VTS. A
successful run ends with `SELF-TEST OK`.

## Per-eye behavior and IR synchronization

Python MediaPipe may return `face_blendshapes[0]` either as an object with
`categories` or directly as a list of `Category` objects. `server.py` supports both.
The C# client matches RGB results to IR frames by Kinect `relativeTicks`, not by
wall-clock time. RGB lid remap uses open `0.30`, closure threshold `0.45`, and a
per-eye latch with release threshold `0.25` for `120 ms`; short score dips do not
reopen an eye. RGB result gaps do not fall back to the IR combined-eye pipeline.
After three seconds without a good RGB result, eyes return to neutral open and
latches are reset. Brow values use the donor app's `0.5 - brow * 2.5` mapping.
