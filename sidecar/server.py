"""Local TCP sidecar for MediaPipe Face, Pose, and Hand Landmarkers.

The wire protocol is deliberately small: one UTF-8 JSON header line followed by
 exactly ``length`` bytes of JPEG data.  Responses are one JSON line each.
"""

from __future__ import annotations

import argparse
import json
import math
import signal
import socket
import sys
import threading
from pathlib import Path
from typing import Any

import cv2
import mediapipe as mp
import numpy as np
from mediapipe.tasks.python import vision


DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 47683
DEFAULT_MODEL_PATH = Path(__file__).resolve().parent / "models" / "face_landmarker.task"
DEFAULT_POSE_MODEL_PATH = (
    Path(__file__).resolve().parent / "models" / "pose_landmarker_full.task"
)
DEFAULT_HAND_MODEL_PATH = (
    Path(__file__).resolve().parent / "models" / "hand_landmarker.task"
)
DEFAULT_MAX_PAYLOAD_BYTES = 16 * 1024 * 1024
MAX_HEADER_BYTES = 64 * 1024
DEFAULT_ARMS_EVERY = 3
DEFAULT_HANDS_EVERY = 2
EXPRESSION_NAMES = (
    "blinkL",
    "blinkR",
    "browL",
    "browR",
    "gazeX",
    "gazeY",
    "jaw",
    "smile",
    "browAngleL",
    "browAngleR",
    "browFormL",
    "browFormR",
    "browOuterUpL",
    "browOuterUpR",
    "browInnerUp",
    "browDownL",
    "browDownR",
    "mouthPress",
    "mouthShrug",
    "mouthUpperUp",
    "mouthLowerDown",
)
HEAD_MATRIX_NUMERIC_NAMES = (
    "headYawDeg",
    "headPitchDeg",
    "headRollDeg",
    "headX",
    "headY",
    "headZ",
)


def neutral_pose_fields() -> dict[str, Any]:
    """Return fresh neutral pose/arm fields for every response."""
    return {
        "poseFound": False,
        "poseLandmarks": [],
        "poseWorldLandmarks": [],
        "armUpperLeftY": 0.0,
        "armLowerLeftX": 0.0,
        "armUpperRightY": 0.0,
        "armLowerRightX": 0.0,
    }


def neutral_hand_fields() -> dict[str, Any]:
    """Return fresh neutral hand fields for every response."""
    return {
        "handFoundL": False,
        "handFoundR": False,
        "bothHandsFound": False,
        "handDistance": 0.0,
        "handLeftOpen": 0.0,
        "handRightOpen": 0.0,
        "handLeftAngleX": 0.0,
        "handLeftAngleZ": 0.0,
        "handRightAngleX": 0.0,
        "handRightAngleZ": 0.0,
        # The optional extra fields contain 21 landmarks and five finger
        # openness values (thumb, index, middle, ring, pinky), respectively.
        "handLandmarksL": [],
        "handLandmarksR": [],
        "handFingerOpenL": [],
        "handFingerOpenR": [],
    }


def neutral_head_fields() -> dict[str, Any]:
    """Return fresh neutral facial-transformation matrix fields."""
    fields: dict[str, Any] = {"headMatrixValid": False}
    fields.update({name: 0.0 for name in HEAD_MATRIX_NUMERIC_NAMES})
    return fields


def empty_response(sequence: int | None, relative_ticks: int | None) -> dict[str, Any]:
    """Create a response with the required fields and neutral expressions."""
    response: dict[str, Any] = {
        "sequence": sequence,
        "relativeTicks": relative_ticks,
        "faceFound": False,
    }
    response.update({name: 0.0 for name in EXPRESSION_NAMES})
    response.update(neutral_head_fields())
    response.update(neutral_pose_fields())
    response.update(neutral_hand_fields())
    return response


def error_response(header: dict[str, Any] | None, message: str) -> dict[str, Any]:
    """Create an error response while preserving ids when they are known."""
    sequence = header.get("sequence") if isinstance(header, dict) else None
    relative_ticks = header.get("relativeTicks") if isinstance(header, dict) else None
    if type(sequence) is not int:
        sequence = None
    if type(relative_ticks) is not int:
        relative_ticks = None
    response = empty_response(sequence, relative_ticks)
    response["error"] = str(message)
    return response


def response_from_result(
    sequence: int, relative_ticks: int, result: Any
) -> dict[str, Any]:
    """Convert a FaceLandmarker result to the sidecar's JSON response."""
    response = empty_response(sequence, relative_ticks)
    response.update(head_fields_from_result(result))
    landmarks = _field(result, "face_landmarks")
    blendshapes = _field(result, "face_blendshapes")
    response["faceFound"] = _has_entries(landmarks) or _has_entries(blendshapes)
    if not response["faceFound"] or not _has_entries(blendshapes):
        return response

    try:
        first = blendshapes[0]
    except (IndexError, KeyError, TypeError):
        first = blendshapes
    scores = _category_scores(first)

    def score(name: str) -> float:
        # A missing category is treated as neutral, just like a score of zero.
        return scores.get(name, 0.0)

    values = {
        "blinkL": score("eyeBlinkLeft"),
        "blinkR": score("eyeBlinkRight"),
        "gazeX": (
            score("eyeLookOutLeft")
            + score("eyeLookInRight")
            - score("eyeLookInLeft")
            - score("eyeLookOutRight")
        )
        / 2.0,
        "gazeY": (
            score("eyeLookUpLeft")
            + score("eyeLookUpRight")
            - score("eyeLookDownLeft")
            - score("eyeLookDownRight")
        )
        / 2.0,
        "jaw": score("jawOpen"),
        "smile": (
            score("mouthSmileLeft")
            + score("mouthSmileRight")
            - score("mouthFrownLeft")
            - score("mouthFrownRight")
        )
        / 2.0,
        "mouthPress": _clamp_score((
            score("mouthPressLeft") + score("mouthPressRight")
        ) / 2.0),
        "mouthShrug": _clamp_score((
            score("mouthShrugLower") + score("mouthShrugUpper")
        ) / 2.0),
        "mouthUpperUp": _clamp_score((
            score("mouthUpperUpLeft") + score("mouthUpperUpRight")
        ) / 2.0),
        "mouthLowerDown": _clamp_score((
            score("mouthLowerDownLeft") + score("mouthLowerDownRight")
        ) / 2.0),
    }
    values.update(brow_fields_from_scores(scores))
    for name, value in values.items():
        # MediaPipe scores are normally finite and in [0, 1].  Treat malformed
        # or non-finite synthetic scores as neutral rather than emitting NaN/Inf.
        response[name] = _as_float(value, 0.0)
    return response


def _has_entries(value: Any) -> bool:
    """Return whether a result container has entries without numpy ambiguity."""
    if value is None:
        return False
    if isinstance(value, (list, tuple)):
        return len(value) > 0
    try:
        return len(value) > 0
    except (TypeError, AttributeError):
        try:
            return bool(value)
        except Exception:
            return True


def _field(value: Any, name: str, default: Any = None) -> Any:
    """Read a field from either a MediaPipe object or a synthetic dict."""
    if isinstance(value, dict):
        return value.get(name, default)
    return getattr(value, name, default)


def _as_float(value: Any, default: float = 0.0) -> float:
    """Convert a numeric value to a finite float, or return a safe default."""
    try:
        result = float(value)
    except (TypeError, ValueError, OverflowError):
        return default
    return result if math.isfinite(result) else default


def _categories(value: Any) -> list[Any]:
    """Support both ClassificationList.objects and bare Category lists."""
    if value is None:
        return []
    if isinstance(value, dict) and "categories" in value:
        value = value["categories"]
    elif not isinstance(value, (list, tuple)) and hasattr(value, "categories"):
        value = value.categories
    if value is None:
        return []
    if isinstance(value, dict):
        if "category_name" in value or "categoryName" in value:
            return [value]
        return []
    if isinstance(value, (list, tuple)):
        return list(value)
    if hasattr(value, "category_name") or hasattr(value, "categoryName"):
        return [value]
    return []


def _category_scores(value: Any) -> dict[str, float]:
    scores: dict[str, float] = {}
    for category in _categories(value):
        name = _field(category, "category_name")
        if name is None:
            name = _field(category, "categoryName")
        if name is None:
            continue
        scores[str(name)] = _as_float(_field(category, "score", 0.0))
    return scores


def _strict_float(value: Any) -> float | None:
    """Convert a matrix element, rejecting NaN, infinity, and bad values."""
    try:
        result = float(value)
    except (TypeError, ValueError, OverflowError):
        return None
    return result if math.isfinite(result) else None


def _as_sequence(value: Any) -> list[Any] | None:
    """Get a Python sequence, including from numpy arrays via ``tolist``."""
    if isinstance(value, (list, tuple)):
        return list(value)
    converter = getattr(value, "tolist", None)
    if not callable(converter):
        return None
    try:
        converted = converter()
    except Exception:
        return None
    if isinstance(converted, (list, tuple)):
        return list(converted)
    return None


def _strict_float_sequence(values: list[Any]) -> list[float] | None:
    result: list[float] = []
    for value in values:
        number = _strict_float(value)
        if number is None:
            return None
        result.append(number)
    return result


def _numpy_matrix(value: Any) -> list[float] | None:
    """Read a real 2D numpy matrix as m[row, column].

    MediaPipe supplies a (4, 4) ndarray whose translation is in column 3.
    Do not use ``ndarray.data`` or flatten it as though it were a flat protocol
    list.  The returned canonical sequence is column-major, so its translation
    entries are m[0,3], m[1,3], and m[2,3].
    """
    if not isinstance(value, np.ndarray) or value.ndim != 2 or value.shape != (4, 4):
        return None
    values: list[float] = []
    try:
        for column in range(4):
            for row in range(4):
                number = _strict_float(value[row, column])
                if number is None:
                    return None
                values.append(number)
    except Exception:
        return None
    return values


def _nested_matrix(value: Any) -> list[float] | None:
    """Read a synthetic 4x4 nested list using m[row][column] semantics."""
    sequence = _as_sequence(value)
    if sequence is None or len(sequence) != 4:
        return None
    rows: list[list[float]] = []
    for item in sequence:
        row = _as_sequence(item)
        if row is None or len(row) != 4:
            return None
        values = _strict_float_sequence(row)
        if values is None:
            return None
        rows.append(values)
    return [rows[row][column] for column in range(4) for row in range(4)]


def _single_matrix(value: Any) -> list[float] | None:
    """Parse one matrix, keeping flat and 2D conventions distinct."""
    numpy_values = _numpy_matrix(value)
    if numpy_values is not None:
        return numpy_values
    nested_values = _nested_matrix(value)
    if nested_values is not None:
        return nested_values
    sequence = _as_sequence(value)
    if sequence is None or len(sequence) != 16:
        return None
    # Only a genuinely flat sequence uses flat column-major indices 12..14
    # for translation.  Two-dimensional arrays were handled above.
    return _strict_float_sequence(sequence)


def _canonical_matrix(value: Any, _depth: int = 0) -> list[float] | None:
    """Find the first finite matrix in a result or synthetic container."""
    if _depth > 6:
        return None
    if isinstance(value, dict):
        for key in (
            "facial_transformation_matrixes",
            "facialTransformationMatrixes",
            "matrix",
            "data",
            "values",
        ):
            if key in value:
                found = _canonical_matrix(value[key], _depth + 1)
                if found is not None:
                    return found
        return None

    matrix = _single_matrix(value)
    if matrix is not None:
        return matrix
    sequence = _as_sequence(value)
    if sequence is None:
        return None
    for item in sequence:
        found = _canonical_matrix(item, _depth + 1)
        if found is not None:
            return found
    return None


def _atan2_degrees(y: float, x: float) -> float:
    """Return a finite angle even for degenerate synthetic matrices."""
    try:
        result = math.degrees(math.atan2(y, x))
    except (ValueError, OverflowError):
        return 0.0
    return result if math.isfinite(result) else 0.0


def _euler_from_column_major(values: list[float]) -> tuple[float, float, float]:
    """Extract tracker-compatible camera Y/X/Z Euler angles.

    The matrix uses the ZYX convention, but the camera mapper names the axes
    differently: yaw is about camera Y, pitch about camera X, and roll about
    camera Z.  Thus yaw=atan2(-r20, hypot(r00,r10)), pitch=atan2(r21,r22),
    and roll=atan2(r10,r00).  At camera-Y gimbal lock, camera roll is set to
    zero and camera pitch is recovered from the remaining matrix entries.
    """
    try:
        pitch_denominator = math.hypot(values[0], values[1])
    except (ValueError, OverflowError):
        pitch_denominator = 0.0
    yaw = _atan2_degrees(-values[2], pitch_denominator)
    if pitch_denominator <= 1e-12 and abs(values[2]) > 1e-12:
        # Singular fallback: roll=0, then recover pitch from r12/r11.
        pitch = _atan2_degrees(-values[9], values[5])
        roll = 0.0
    else:
        pitch = _atan2_degrees(values[6], values[10])
        roll = _atan2_degrees(values[1], values[0])
    return yaw, pitch, roll


def matrix_to_euler_zyx(matrix: Any) -> tuple[float, float, float] | None:
    """Return finite tracker-compatible yaw/pitch/roll in degrees, or None."""
    values = _canonical_matrix(matrix)
    if values is None:
        return None
    return _euler_from_column_major(values)


def matrix_translation(matrix: Any) -> tuple[float, float, float] | None:
    """Return column-4 x/y/z translation, or None if the matrix is invalid."""
    values = _canonical_matrix(matrix)
    if values is None:
        return None
    return values[12], values[13], values[14]


def head_fields_from_matrix(matrix: Any) -> dict[str, Any]:
    """Convert one matrix/container to the additive head response fields."""
    fields = neutral_head_fields()
    values = _canonical_matrix(matrix)
    if values is None:
        return fields
    yaw, pitch, roll = _euler_from_column_major(values)
    fields.update(
        {
            "headMatrixValid": True,
            "headYawDeg": yaw,
            "headPitchDeg": pitch,
            "headRollDeg": roll,
            "headX": values[12],
            "headY": values[13],
            "headZ": values[14],
        }
    )
    return fields


def head_fields_from_result(result: Any) -> dict[str, Any]:
    """Read MediaPipe's facial_transformation_matrixes result field."""
    matrices = _field(result, "facial_transformation_matrixes")
    if matrices is None:
        matrices = _field(result, "facialTransformationMatrixes")
    return head_fields_from_matrix(matrices)


def _clamp_unit(value: Any) -> float:
    """Clamp a finite scalar to [-1, 1], mapping bad values to zero."""
    number = _as_float(value, 0.0)
    return max(-1.0, min(1.0, number))


def _clamp_score(value: Any) -> float:
    """Clamp an ARKit score average to its valid [0, 1] range."""
    return max(0.0, min(1.0, _as_float(value, 0.0)))


def brow_fields_from_scores(scores: dict[str, float]) -> dict[str, float]:
    """Calculate brow expressions and expose their diagnostic input scores."""
    outer_left = _as_float(scores.get("browOuterUpLeft", 0.0), 0.0)
    outer_right = _as_float(scores.get("browOuterUpRight", 0.0), 0.0)
    inner = _as_float(scores.get("browInnerUp", 0.0), 0.0)
    down_left = _as_float(scores.get("browDownLeft", 0.0), 0.0)
    down_right = _as_float(scores.get("browDownRight", 0.0), 0.0)

    raw_left = (outer_left * 0.72 + inner * 0.52 - down_left * 1.15) * 1.28
    raw_right = (outer_right * 0.72 + inner * 0.52 - down_right * 1.15) * 1.28
    return {
        "browL": _clamp_unit(raw_left),
        "browR": _clamp_unit(raw_right),
        "browAngleL": _clamp_unit((inner - down_left) * 0.95),
        "browAngleR": _clamp_unit((inner - down_right) * 0.95),
        "browFormL": _clamp_unit((outer_left + inner * 0.5 - down_left) * 0.85),
        "browFormR": _clamp_unit((outer_right + inner * 0.5 - down_right) * 0.85),
        "browOuterUpL": outer_left,
        "browOuterUpR": outer_right,
        "browInnerUp": inner,
        "browDownL": down_left,
        "browDownR": down_right,
    }


def _is_landmark(value: Any) -> bool:
    if isinstance(value, dict):
        return "x" in value or "y" in value
    return hasattr(value, "x") or hasattr(value, "y")


def _first_landmarks(result: Any, attribute: str) -> list[Any]:
    """Get the first pose list, accepting nested or flat synthetic results."""
    container = _field(result, attribute)
    if not isinstance(container, (list, tuple)) or not container:
        return []
    first = container[0]
    if isinstance(first, (list, tuple)):
        return list(first)
    if _is_landmark(first):
        return list(container)
    return []


def _landmark_dict(landmark: Any) -> dict[str, float]:
    return {
        "x": _as_float(_field(landmark, "x")),
        "y": _as_float(_field(landmark, "y")),
        "z": _as_float(_field(landmark, "z")),
        "visibility": _as_float(_field(landmark, "visibility")),
    }


def _vector(landmark: Any) -> tuple[float, float, float]:
    return (
        _as_float(_field(landmark, "x")),
        _as_float(_field(landmark, "y")),
        _as_float(_field(landmark, "z")),
    )


def _subtract(
    left: tuple[float, float, float], right: tuple[float, float, float]
) -> tuple[float, float, float]:
    return (
        left[0] - right[0],
        left[1] - right[1],
        left[2] - right[2],
    )


def _arm_angle(value: float, scale: float) -> float:
    """Normalize an angle to [-90, 90] and map it to the VTS arm range."""
    while value > 90.0:
        value -= 180.0
    while value < -90.0:
        value += 180.0
    return value * scale


def _upper_arm_y(upper: tuple[float, float, float]) -> float:
    """Frontal upper-arm angle: 0 degrees points down along -Y."""
    x, y, _ = upper
    if math.hypot(x, y) < 1e-12:
        return 0.0
    return math.degrees(math.atan2(x, -y))


def _lower_arm_x(
    upper: tuple[float, float, float], lower: tuple[float, float, float]
) -> float:
    """Signed elbow flexion in the Y/Z plane, relative to the upper arm."""
    upper_y, upper_z = upper[1], upper[2]
    lower_y, lower_z = lower[1], lower[2]
    if math.hypot(upper_y, upper_z) < 1e-12 or math.hypot(lower_y, lower_z) < 1e-12:
        return 0.0
    # Positive cross product is flexion toward +Z for an arm pointing down -Y.
    cross = upper_z * lower_y - upper_y * lower_z
    dot = upper_y * lower_y + upper_z * lower_z
    return math.degrees(math.atan2(cross, dot))


def arm_fields_from_landmarks(landmarks: list[Any]) -> dict[str, float]:
    """Calculate approximate upper-arm Y and lower-arm X angles in degrees."""
    fields = {
        "armUpperLeftY": 0.0,
        "armLowerLeftX": 0.0,
        "armUpperRightY": 0.0,
        "armLowerRightX": 0.0,
    }
    if len(landmarks) < 17:
        return fields
    left_upper = _subtract(_vector(landmarks[13]), _vector(landmarks[11]))
    left_lower = _subtract(_vector(landmarks[15]), _vector(landmarks[13]))
    right_upper = _subtract(_vector(landmarks[14]), _vector(landmarks[12]))
    right_lower = _subtract(_vector(landmarks[16]), _vector(landmarks[14]))
    angles = {
        "armUpperLeftY": _upper_arm_y(left_upper),
        "armLowerLeftX": _lower_arm_x(left_upper, left_lower),
        "armUpperRightY": _upper_arm_y(right_upper),
        "armLowerRightX": _lower_arm_x(right_upper, right_lower),
    }
    for key, value in angles.items():
        fields[key] = _arm_angle(value, 1.0)
    return fields


def pose_fields_from_result(result: Any) -> dict[str, Any]:
    """Convert a PoseLandmarker result to additive JSON fields.

    Full 33-point normalized and world lists are emitted when present. Arm
    angles use world landmarks preferentially, with normalized landmarks as a
    fallback for models that do not provide world coordinates.
    """
    fields = neutral_pose_fields()
    normalized = _first_landmarks(result, "pose_landmarks")
    world = _first_landmarks(result, "pose_world_landmarks")
    has_normalized = len(normalized) == 33
    has_world = len(world) == 33
    fields["poseFound"] = has_normalized or has_world
    if has_normalized:
        fields["poseLandmarks"] = [_landmark_dict(item) for item in normalized]
    if has_world:
        fields["poseWorldLandmarks"] = [_landmark_dict(item) for item in world]
    source = world if has_world else normalized if has_normalized else []
    if source:
        fields.update(arm_fields_from_landmarks(source))
    return fields


def _handedness_label(value: Any) -> str | None:
    scores = _category_scores(value)
    if not scores:
        return None
    name = max(scores, key=scores.get).lower()
    if name in ("left", "l"):
        return "L"
    if name in ("right", "r"):
        return "R"
    return None


def _finger_openness(
    landmarks: list[Any], mcp: int, joint: int, tip: int
) -> float:
    """Return 0 for folded and 1 for straight using the joint angle."""
    first = _subtract(_vector(landmarks[mcp]), _vector(landmarks[joint]))
    second = _subtract(_vector(landmarks[tip]), _vector(landmarks[joint]))
    first_length = math.sqrt(sum(value * value for value in first))
    second_length = math.sqrt(sum(value * value for value in second))
    if first_length < 1e-12 or second_length < 1e-12:
        return 0.0
    dot = sum(a * b for a, b in zip(first, second))
    cosine = max(-1.0, min(1.0, dot / (first_length * second_length)))
    angle_degrees = math.degrees(math.acos(cosine))
    return max(0.0, min(1.0, angle_degrees / 180.0))


def _hand_measurements(landmarks: list[Any]) -> tuple[list[float], float, float, float]:
    # Thumb, index, middle, ring, pinky. Each tuple is MCP, joint, tip.
    finger_joints = ((1, 2, 4), (5, 6, 8), (9, 10, 12), (13, 14, 16), (17, 18, 20))
    fingers = [
        _finger_openness(landmarks, mcp, joint, tip)
        for mcp, joint, tip in finger_joints
    ]
    openness = sum(fingers) / len(fingers)
    direction = _subtract(_vector(landmarks[9]), _vector(landmarks[0]))

    def angle(lateral: bool) -> float:
        # The wrist-to-middle-MCP direction normally points up (-Y). These
        # are approximate palm tilt angles, not a full hand-pose estimator.
        first = direction[0] if lateral else direction[2]
        second = -direction[1]
        if abs(first) < 1e-12 and abs(second) < 1e-12:
            return 0.0
        return math.degrees(math.atan2(first, second))

    return fingers, openness, _arm_angle(angle(False), 1.0), _arm_angle(angle(True), 1.0)


def hand_fields_from_result(result: Any) -> dict[str, Any]:
    """Convert HandLandmarker results, including both category container forms."""
    fields = neutral_hand_fields()
    all_hands = _field(result, "hand_landmarks")
    if not isinstance(all_hands, (list, tuple)):
        return fields
    handedness = _field(result, "handedness")
    if not isinstance(handedness, (list, tuple)):
        handedness = []
    valid_hands: dict[str, list[Any]] = {}
    for index, landmarks in enumerate(all_hands):
        if not isinstance(landmarks, (list, tuple)) or len(landmarks) != 21:
            continue
        label_value = handedness[index] if index < len(handedness) else None
        label = _handedness_label(label_value)
        if label is None or label in valid_hands:
            continue
        valid_hands[label] = landmarks
        fields[f"handFound{label}"] = True
        fields[f"handLandmarks{label}"] = [
            _landmark_dict(item) for item in landmarks
        ]
        fingers, openness, angle_x, angle_z = _hand_measurements(landmarks)
        side = "Left" if label == "L" else "Right"
        fields[f"handFingerOpen{label}"] = fingers
        fields[f"hand{side}Open"] = openness
        fields[f"hand{side}AngleX"] = angle_x
        fields[f"hand{side}AngleZ"] = angle_z

    fields["bothHandsFound"] = "L" in valid_hands and "R" in valid_hands
    if fields["bothHandsFound"]:
        left_wrist = _vector(valid_hands["L"][0])
        right_wrist = _vector(valid_hands["R"][0])
        # Normalized image-plane distance is stable even when world hand
        # landmarks are unavailable; it is not a metre measurement.
        fields["handDistance"] = math.hypot(
            left_wrist[0] - right_wrist[0], left_wrist[1] - right_wrist[1]
        )
    return fields


class FaceProcessor:
    """Own MediaPipe landmarkers and convert each JPEG to one response."""

    def __init__(
        self,
        model_path: str | Path = DEFAULT_MODEL_PATH,
        resize: bool = False,
        arms: bool = False,
        hands: bool = False,
        pose_model_path: str | Path = DEFAULT_POSE_MODEL_PATH,
        hand_model_path: str | Path = DEFAULT_HAND_MODEL_PATH,
        arms_every: int = DEFAULT_ARMS_EVERY,
        hands_every: int = DEFAULT_HANDS_EVERY,
    ) -> None:
        self.model_path = Path(model_path)
        self.resize = resize
        self.arms_enabled = arms
        self.hands_enabled = hands
        self.arms_every = arms_every
        self.hands_every = hands_every
        if arms_every < 1 or hands_every < 1:
            raise ValueError("detector intervals must be positive")
        self._last_timestamp_ms = -1
        self._timestamp_lock = threading.Lock()
        self._frame_index = 0
        self._pose_fields = neutral_pose_fields()
        self._hand_fields = neutral_hand_fields()
        self._landmarker: Any = None
        self._pose_landmarker: Any = None
        self._hand_landmarker: Any = None
        try:
            if not self.model_path.is_file():
                raise FileNotFoundError(
                    f"FaceLandmarker model not found: {self.model_path}"
                )
            options = vision.FaceLandmarkerOptions(
                base_options=mp.tasks.BaseOptions(model_asset_path=str(self.model_path)),
                running_mode=vision.RunningMode.VIDEO,
                num_faces=1,
                output_facial_transformation_matrixes=True,
                output_face_blendshapes=True,
            )
            self._landmarker = vision.FaceLandmarker.create_from_options(options)

            if self.arms_enabled:
                pose_path = Path(pose_model_path)
                if not pose_path.is_file():
                    raise FileNotFoundError(
                        f"PoseLandmarker model not found: {pose_path}"
                    )
                pose_options = vision.PoseLandmarkerOptions(
                    base_options=mp.tasks.BaseOptions(
                        model_asset_path=str(pose_path)
                    ),
                    running_mode=vision.RunningMode.VIDEO,
                    num_poses=1,
                    min_pose_detection_confidence=0.5,
                    min_pose_presence_confidence=0.5,
                    min_tracking_confidence=0.5,
                )
                self._pose_landmarker = vision.PoseLandmarker.create_from_options(
                    pose_options
                )

            if self.hands_enabled:
                hand_path = Path(hand_model_path)
                if not hand_path.is_file():
                    raise FileNotFoundError(
                        f"HandLandmarker model not found: {hand_path}"
                    )
                hand_options = vision.HandLandmarkerOptions(
                    base_options=mp.tasks.BaseOptions(
                        model_asset_path=str(hand_path)
                    ),
                    running_mode=vision.RunningMode.VIDEO,
                    num_hands=2,
                    min_hand_detection_confidence=0.5,
                    min_hand_presence_confidence=0.5,
                    min_tracking_confidence=0.5,
                )
                self._hand_landmarker = vision.HandLandmarker.create_from_options(
                    hand_options
                )
        except Exception:
            self.close()
            raise

    def next_timestamp_ms(self, relative_ticks: int) -> int:
        """Return a strictly increasing video timestamp derived from Kinect ticks."""
        with self._timestamp_lock:
            # Kinect TimeSpan ticks are 100 ns; MediaPipe video timestamps are ms.
            timestamp = max(0, relative_ticks // 10000, self._last_timestamp_ms + 1)
            self._last_timestamp_ms = timestamp
            return timestamp

    def process(self, header: dict[str, Any], payload: bytes) -> dict[str, Any]:
        encoded = np.frombuffer(payload, dtype=np.uint8)
        frame = cv2.imdecode(encoded, cv2.IMREAD_COLOR)
        if frame is None:
            raise ValueError("payload is not a decodable JPEG/image")
        if self.resize:
            frame = cv2.resize(frame, (640, 480), interpolation=cv2.INTER_LINEAR)
        rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
        image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)
        timestamp_ms = self.next_timestamp_ms(header["relativeTicks"])
        if self._landmarker is None:
            raise RuntimeError("FaceLandmarker is closed")
        face_result = self._landmarker.detect_for_video(image, timestamp_ms)
        response = response_from_result(
            header["sequence"], header["relativeTicks"], face_result
        )

        # All detectors receive the same decoded mp.Image and timestamp. Pose
        # and hand inference are sampled less often and their latest fields are
        # reused on other frames to avoid CPU overload.
        run_pose = (
            self.arms_enabled and self._frame_index % self.arms_every == 0
        )
        run_hands = (
            self.hands_enabled and self._frame_index % self.hands_every == 0
        )
        if run_pose:
            try:
                if self._pose_landmarker is None:
                    raise RuntimeError("PoseLandmarker is closed")
                pose_result = self._pose_landmarker.detect_for_video(
                    image, timestamp_ms
                )
                self._pose_fields = pose_fields_from_result(pose_result)
            except Exception as exc:
                self._pose_fields = neutral_pose_fields()
                print(f"PoseLandmarker error: {exc}", file=sys.stderr, flush=True)
        if run_hands:
            try:
                if self._hand_landmarker is None:
                    raise RuntimeError("HandLandmarker is closed")
                hand_result = self._hand_landmarker.detect_for_video(
                    image, timestamp_ms
                )
                self._hand_fields = hand_fields_from_result(hand_result)
            except Exception as exc:
                self._hand_fields = neutral_hand_fields()
                print(f"HandLandmarker error: {exc}", file=sys.stderr, flush=True)

        if self.arms_enabled:
            response.update(self._pose_fields)
        if self.hands_enabled:
            response.update(self._hand_fields)
        self._frame_index += 1
        return response

    def close(self) -> None:
        for attribute in ("_landmarker", "_pose_landmarker", "_hand_landmarker"):
            landmarker = getattr(self, attribute)
            setattr(self, attribute, None)
            if landmarker is not None:
                try:
                    landmarker.close()
                except Exception:
                    # Cleanup must not prevent the listening socket from shutting down.
                    pass


class ProtocolError(Exception):
    """A request cannot be framed or parsed safely."""


class ShutdownRequested(Exception):
    """Internal control flow used to leave a blocking socket read."""


class ConnectionReader:
    """Buffered reader for header lines and exact-length payload reads."""

    def __init__(self, connection: socket.socket, stop_event: threading.Event) -> None:
        self.connection = connection
        self.stop_event = stop_event
        self.buffer = bytearray()

    def _receive(self) -> bytes:
        while True:
            try:
                return self.connection.recv(65536)
            except socket.timeout:
                if self.stop_event.is_set():
                    raise ShutdownRequested()
            except OSError:
                if self.stop_event.is_set():
                    raise ShutdownRequested()
                raise

    def read_header(self) -> bytes | None:
        """Read one newline-delimited header, or None at a clean EOF."""
        while True:
            newline = self.buffer.find(b"\n")
            if newline >= 0:
                if newline > MAX_HEADER_BYTES:
                    raise ProtocolError("JSON header line is too long")
                raw = bytes(self.buffer[:newline])
                del self.buffer[: newline + 1]
                if raw.endswith(b"\r"):
                    raw = raw[:-1]
                return raw
            if len(self.buffer) > MAX_HEADER_BYTES:
                raise ProtocolError("JSON header line is too long")
            chunk = self._receive()
            if not chunk:
                if not self.buffer:
                    return None
                raise ProtocolError("connection closed before the JSON header line ended")
            self.buffer.extend(chunk)

    def read_exact(self, length: int) -> bytes:
        """Read exactly length bytes, retaining any following request bytes."""
        while len(self.buffer) < length:
            chunk = self._receive()
            if not chunk:
                received = len(self.buffer)
                raise ProtocolError(
                    f"payload truncated: expected {length} bytes, received {received}"
                )
            self.buffer.extend(chunk)
        payload = bytes(self.buffer[:length])
        del self.buffer[:length]
        return payload


def parse_header(raw_header: bytes) -> dict[str, int]:
    """Parse and validate the three required integer header fields."""
    try:
        header = json.loads(raw_header.decode("utf-8"))
    except Exception as exc:
        raise ProtocolError(f"invalid JSON header: {exc}") from exc
    if not isinstance(header, dict):
        raise ProtocolError("JSON header must be an object")
    for name in ("sequence", "relativeTicks", "length"):
        if name not in header:
            raise ProtocolError(f"missing header field: {name}")
        # bool is an int subclass in Python, but is not a valid protocol integer.
        if type(header[name]) is not int:
            raise ProtocolError(f"header field {name} must be an integer")
    return {name: header[name] for name in ("sequence", "relativeTicks", "length")}


def send_json(connection: socket.socket, response: dict[str, Any]) -> None:
    """Send and immediately transmit one newline-delimited JSON response."""
    data = (
        json.dumps(response, separators=(",", ":"), allow_nan=False) + "\n"
    ).encode("utf-8")
    # sendall is unbuffered, so each response is flushed to the TCP stack at once.
    connection.sendall(data)


class SidecarServer:
    """A sequential, stoppable TCP server for one shared FaceProcessor."""

    def __init__(
        self,
        processor: FaceProcessor,
        host: str = DEFAULT_HOST,
        port: int = DEFAULT_PORT,
        max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES,
    ) -> None:
        self.processor = processor
        self.host = host
        self.port = port
        self.max_payload_bytes = max_payload_bytes
        self.stop_event = threading.Event()
        self._lock = threading.Lock()
        self._listener: socket.socket | None = None

    @property
    def address(self) -> tuple[str, int]:
        with self._lock:
            if self._listener is not None:
                return self._listener.getsockname()
            return (self.host, self.port)

    def start(self) -> tuple[str, int]:
        """Bind and listen, returning the actual address (useful with port 0)."""
        with self._lock:
            if self._listener is not None:
                return self._listener.getsockname()
            listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                listener.bind((self.host, self.port))
                listener.listen(5)
                listener.settimeout(0.5)
                self._listener = listener
                return listener.getsockname()
            except Exception:
                listener.close()
                raise

    def request_stop(self) -> None:
        self.stop_event.set()

    def close(self) -> None:
        self.request_stop()
        with self._lock:
            listener, self._listener = self._listener, None
        if listener is not None:
            try:
                listener.close()
            except OSError:
                pass

    def _try_send_error(
        self, connection: socket.socket, header: dict[str, Any] | None, message: str
    ) -> None:
        try:
            send_json(connection, error_response(header, message))
        except Exception:
            # The peer may already have disconnected; either way, close this client.
            pass

    def handle_client(self, connection: socket.socket, address: Any) -> None:
        """Serve requests on one connection without terminating the accept loop."""
        del address  # The peer address is useful for logs, but not needed here.
        reader = ConnectionReader(connection, self.stop_event)
        while not self.stop_event.is_set():
            header: dict[str, Any] | None = None
            try:
                raw_header = reader.read_header()
            except ShutdownRequested:
                return
            except Exception as exc:
                self._try_send_error(connection, None, f"protocol error: {exc}")
                return
            if raw_header is None:
                return

            try:
                header = parse_header(raw_header)
                if header["length"] < 0:
                    raise ProtocolError("length must not be negative")
                if header["length"] > self.max_payload_bytes:
                    raise ProtocolError(
                        f"payload exceeds limit of {self.max_payload_bytes} bytes"
                    )
                payload = reader.read_exact(header["length"])
            except ShutdownRequested:
                return
            except Exception as exc:
                # If framing is unknown or incomplete, this connection cannot be
                # resynchronized safely, so answer once and close it.
                self._try_send_error(connection, header, f"protocol error: {exc}")
                return

            try:
                response = self.processor.process(header, payload)
            except Exception as exc:
                # A bad image or a detector failure gets a response, not a server exit.
                response = error_response(
                    header, f"{type(exc).__name__}: {exc}"
                )
            try:
                send_json(connection, response)
            except Exception:
                return

    def serve_forever(self) -> None:
        """Accept connections sequentially until request_stop/close is called."""
        self.start()
        with self._lock:
            listener = self._listener
        if listener is None:
            return
        try:
            while not self.stop_event.is_set():
                try:
                    connection, address = listener.accept()
                except socket.timeout:
                    continue
                except OSError:
                    if self.stop_event.is_set():
                        break
                    raise
                with connection:
                    connection.settimeout(0.5)
                    try:
                        self.handle_client(connection, address)
                    except Exception as exc:
                        # Keep the accept loop alive even for an unexpected client error.
                        print(
                            f"client error from {address}: {exc}",
                            file=sys.stderr,
                            flush=True,
                        )
        except KeyboardInterrupt:
            self.request_stop()
        finally:
            self.close()


def build_argument_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default=DEFAULT_HOST, help="bind address")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="TCP port")
    parser.add_argument(
        "--model",
        "--model-path",
        dest="model_path",
        default=str(DEFAULT_MODEL_PATH),
        help="path to face_landmarker.task",
    )
    parser.add_argument(
        "--pose-model",
        "--pose-model-path",
        dest="pose_model_path",
        default=str(DEFAULT_POSE_MODEL_PATH),
        help="path to pose_landmarker_full.task",
    )
    parser.add_argument(
        "--hand-model",
        "--hand-model-path",
        dest="hand_model_path",
        default=str(DEFAULT_HAND_MODEL_PATH),
        help="path to hand_landmarker.task",
    )
    parser.add_argument(
        "--arms",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="enable PoseLandmarker/arm tracking (default: true; --no-arms disables)",
    )
    parser.add_argument(
        "--hands",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="enable HandLandmarker tracking (default: true; --no-hands disables)",
    )
    parser.add_argument(
        "--arms-every",
        type=int,
        default=DEFAULT_ARMS_EVERY,
        help="run PoseLandmarker every N frames (default: 3)",
    )
    parser.add_argument(
        "--hands-every",
        type=int,
        default=DEFAULT_HANDS_EVERY,
        help="run HandLandmarker every N frames (default: 2)",
    )
    parser.add_argument(
        "--resize",
        "--resize-640x480",
        dest="resize",
        action="store_true",
        help="resize decoded images to 640x480 before detection",
    )
    parser.add_argument(
        "--max-payload-bytes",
        type=int,
        default=DEFAULT_MAX_PAYLOAD_BYTES,
        help="maximum accepted JPEG payload size",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_argument_parser()
    args = parser.parse_args(argv)
    if not 0 <= args.port <= 65535:
        parser.error("--port must be between 0 and 65535")
    if args.max_payload_bytes <= 0:
        parser.error("--max-payload-bytes must be positive")
    if args.arms_every <= 0:
        parser.error("--arms-every must be positive")
    if args.hands_every <= 0:
        parser.error("--hands-every must be positive")

    processor: FaceProcessor | None = None
    server: SidecarServer | None = None
    try:
        processor = FaceProcessor(
            args.model_path,
            resize=args.resize,
            arms=args.arms,
            hands=args.hands,
            pose_model_path=args.pose_model_path,
            hand_model_path=args.hand_model_path,
            arms_every=args.arms_every,
            hands_every=args.hands_every,
        )
        server = SidecarServer(
            processor,
            host=args.host,
            port=args.port,
            max_payload_bytes=args.max_payload_bytes,
        )

        def request_stop(signum: int, frame: Any) -> None:
            del signum, frame
            server.request_stop()

        for sig in (signal.SIGINT, signal.SIGTERM):
            try:
                signal.signal(sig, request_stop)
            except (ValueError, OSError):
                # Signal handlers are only available in the main thread on some hosts.
                pass

        address = server.start()
        print(
            f"KinectVTuber sidecar listening on {address[0]}:{address[1]}",
            flush=True,
        )
        server.serve_forever()
        return 0
    except KeyboardInterrupt:
        if server is not None:
            server.request_stop()
        return 0
    except Exception as exc:
        print(f"sidecar error: {exc}", file=sys.stderr, flush=True)
        return 1
    finally:
        if server is not None:
            server.close()
        if processor is not None:
            processor.close()


if __name__ == "__main__":
    raise SystemExit(main())
