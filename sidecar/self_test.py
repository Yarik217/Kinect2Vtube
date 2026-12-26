"""Synthetic face/pose/hand self-test; no Kinect or VTS connection is used."""

from __future__ import annotations

import json
import math
import socket
import threading
from pathlib import Path
from types import SimpleNamespace
from typing import Any

import cv2
import numpy as np

from server import (
    EXPRESSION_NAMES,
    HEAD_MATRIX_NUMERIC_NAMES,
    FaceProcessor,
    SidecarServer,
    build_argument_parser,
    hand_fields_from_result,
    neutral_hand_fields,
    neutral_head_fields,
    neutral_pose_fields,
    pose_fields_from_result,
    response_from_result,
    matrix_to_euler_zyx,
    matrix_translation,
)


MODEL_PATH = Path(__file__).resolve().parent / "models" / "face_landmarker.task"


def blank_jpeg() -> bytes:
    image = np.full((48, 64, 3), (20, 40, 60), dtype=np.uint8)
    ok, encoded = cv2.imencode(".jpg", image)
    if not ok:
        raise AssertionError("OpenCV could not encode the synthetic JPEG")
    return encoded.tobytes()


def check_blendshape_math() -> None:
    scores = {
        "eyeBlinkLeft": 0.1,
        "eyeBlinkRight": 0.2,
        "browInnerUp": 0.4,
        "browOuterUpLeft": 0.6,
        "browDownLeft": 0.2,
        "browOuterUpRight": 0.8,
        "browDownRight": 0.3,
        "eyeLookOutLeft": 0.9,
        "eyeLookInRight": 0.7,
        "eyeLookInLeft": 0.2,
        "eyeLookOutRight": 0.4,
        "eyeLookUpLeft": 0.8,
        "eyeLookUpRight": 0.6,
        "eyeLookDownLeft": 0.1,
        "eyeLookDownRight": 0.2,
        "jawOpen": 0.5,
        "mouthSmileLeft": 0.7,
        "mouthSmileRight": 0.5,
        "mouthFrownLeft": 0.2,
        "mouthFrownRight": 0.4,
    }
    categories = [
        SimpleNamespace(category_name=name, score=value)
        for name, value in scores.items()
    ]
    result = SimpleNamespace(
        face_landmarks=[object()],
        face_blendshapes=[SimpleNamespace(categories=categories)],
    )
    response = response_from_result(7, 70_000_000, result)
    expected = {
        "blinkL": 0.1,
        "blinkR": 0.2,
        "browL": 0.5248,
        "browR": 0.56192,
        "gazeX": 0.5,
        "gazeY": 0.55,
        "jaw": 0.5,
        "smile": 0.3,
        "browAngleL": 0.19,
        "browAngleR": 0.095,
        "browFormL": 0.51,
        "browFormR": 0.595,
        "browOuterUpL": 0.6,
        "browOuterUpR": 0.8,
        "browInnerUp": 0.4,
        "browDownL": 0.2,
        "browDownR": 0.3,
    }
    assert response["faceFound"] is True
    for name, value in expected.items():
        assert math.isclose(response[name], value, abs_tol=1e-9), (name, response[name])
    print("PASS blendshape formulas")


def synthetic_landmark(
    x: float = 0.0, y: float = 0.0, z: float = 0.0, visibility: float = 1.0
) -> SimpleNamespace:
    return SimpleNamespace(x=x, y=y, z=z, visibility=visibility)


def check_category_containers() -> None:
    categories = [SimpleNamespace(category_name="jawOpen", score=0.75)]
    for blendshape in (SimpleNamespace(categories=categories), categories):
        result = SimpleNamespace(
            face_landmarks=[object()], face_blendshapes=[blendshape]
        )
        response = response_from_result(1, 10_000_000, result)
        assert math.isclose(response["jaw"], 0.75, abs_tol=1e-9), response
    print("PASS face Category container forms")


def check_head_matrix_math() -> None:
    identity = [
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    c = math.sqrt(0.5)

    def result_for(matrix: Any, bare_categories: bool = False) -> SimpleNamespace:
        categories: Any = [] if bare_categories else SimpleNamespace(categories=[])
        return SimpleNamespace(
            face_landmarks=[object()],
            face_blendshapes=[categories],
            facial_transformation_matrixes=matrix,
        )

    # Both MediaPipe-like and bare blendshape containers can carry a matrix.
    for bare_categories in (False, True):
        response = response_from_result(
            1, 10_000_000, result_for([identity], bare_categories)
        )
        assert response["headMatrixValid"] is True
        for name in HEAD_MATRIX_NUMERIC_NAMES:
            assert math.isclose(response[name], 0.0, abs_tol=1e-9), (name, response)

    # A +45 degree rotation about camera Y, with column-4 translation.
    camera_y45 = [
        c, 0.0, -c, 0.0,
        0.0, 1.0, 0.0, 0.0,
        c, 0.0, c, 0.0,
        1.0, 2.0, 3.0, 1.0,
    ]
    response = response_from_result(2, 20_000_000, result_for([camera_y45]))
    expected = {
        "headYawDeg": 45.0,
        "headPitchDeg": 0.0,
        "headRollDeg": 0.0,
        "headX": 1.0,
        "headY": 2.0,
        "headZ": 3.0,
    }
    assert response["headMatrixValid"] is True
    for name, value in expected.items():
        assert math.isclose(response[name], value, abs_tol=1e-9), (name, response)
    euler = matrix_to_euler_zyx(camera_y45)
    assert euler is not None
    yaw, pitch, roll = euler
    assert math.isclose(yaw, 45.0, abs_tol=1e-9)
    assert math.isclose(pitch, 0.0, abs_tol=1e-9)
    assert math.isclose(roll, 0.0, abs_tol=1e-9)
    assert matrix_translation(camera_y45) == (1.0, 2.0, 3.0)

    # A 2D numpy array and nested mathematical rows use m[row, column]
    # semantics, then are transposed exactly once into canonical form.
    rows = [
        [c, 0.0, c, 1.0],
        [0.0, 1.0, 0.0, 2.0],
        [-c, 0.0, c, 3.0],
        [0.0, 0.0, 0.0, 1.0],
    ]
    for matrix in (np.array(rows, dtype=float), rows):
        response = response_from_result(3, 30_000_000, result_for([matrix]))
        assert response["headMatrixValid"] is True, response
        for name, value in expected.items():
            assert math.isclose(response[name], value, abs_tol=1e-9), (name, response)
    assert matrix_translation(np.array(rows, dtype=float)) == (1.0, 2.0, 3.0)

    # Zero translation is a crucial regression case: transposed layouts can
    # both look affine, so a heuristic must not choose the wrong Euler result.
    zero_rows = [
        [c, 0.0, c, 0.0],
        [0.0, 1.0, 0.0, 0.0],
        [-c, 0.0, c, 0.0],
        [0.0, 0.0, 0.0, 1.0],
    ]
    zero_array = np.array(zero_rows, dtype=float)
    for matrix in (zero_array, zero_rows):
        response = response_from_result(31, 310_000_000, result_for([matrix]))
        assert response["headMatrixValid"] is True, response
        assert math.isclose(response["headYawDeg"], 45.0, abs_tol=1e-9), response
        assert math.isclose(response["headPitchDeg"], 0.0, abs_tol=1e-9), response
        assert math.isclose(response["headRollDeg"], 0.0, abs_tol=1e-9), response
        for name in ("headX", "headY", "headZ"):
            assert response[name] == 0.0, (name, response)
    euler = matrix_to_euler_zyx(zero_array)
    assert euler is not None
    assert math.isclose(euler[0], 45.0, abs_tol=1e-9), euler
    assert math.isclose(euler[1], 0.0, abs_tol=1e-9), euler
    assert math.isclose(euler[2], 0.0, abs_tol=1e-9), euler
    assert matrix_translation(zero_array) == (0.0, 0.0, 0.0)

    # Camera X rotation is pitch; camera Z rotation is roll.
    camera_x90 = [
        1.0, 0.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, -1.0, 0.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    camera_z90 = [
        0.0, 1.0, 0.0, 0.0,
        -1.0, 0.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    for matrix, axis, angle in ((camera_x90, "headPitchDeg", 90.0), (camera_z90, "headRollDeg", 90.0)):
        response = response_from_result(4, 40_000_000, result_for([matrix]))
        assert math.isclose(response[axis], angle, abs_tol=1e-9), response
        for other in ("headYawDeg", "headPitchDeg", "headRollDeg"):
            if other != axis:
                assert math.isclose(response[other], 0.0, abs_tol=1e-9), response

    # Camera-Y gimbal lock uses the finite singular fallback.
    camera_y90 = [
        0.0, 0.0, -1.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        1.0, 0.0, 0.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
    response = response_from_result(41, 410_000_000, result_for([camera_y90]))
    assert math.isclose(response["headYawDeg"], 90.0, abs_tol=1e-9), response
    assert math.isclose(response["headPitchDeg"], 0.0, abs_tol=1e-9), response
    assert math.isclose(response["headRollDeg"], 0.0, abs_tol=1e-9), response
    assert all(math.isfinite(response[name]) for name in HEAD_MATRIX_NUMERIC_NAMES)

    invalid = [
        [1.0, 0.0],
        [[1.0, 0.0], [0.0, 1.0]],
        [1.0] * 15 + [float("nan")],
        [1.0] * 15 + [float("inf")],
        np.array([float("nan")] * 16),
        np.zeros((3, 3)),
    ]
    for matrix in invalid:
        response = response_from_result(5, 50_000_000, result_for([matrix]))
        assert response["headMatrixValid"] is False, response
        for name in HEAD_MATRIX_NUMERIC_NAMES:
            assert response[name] == 0.0, (name, response)
        json.dumps(response, allow_nan=False)

    response = response_from_result(6, 60_000_000, result_for([]))
    assert response["headMatrixValid"] is False
    print("PASS facial matrices, camera-axis Euler angles, translation, and invalid inputs")


def assert_finite_json(value: Any) -> None:
    if isinstance(value, dict):
        for item in value.values():
            assert_finite_json(item)
    elif isinstance(value, (list, tuple)):
        for item in value:
            assert_finite_json(item)
    elif isinstance(value, float):
        assert math.isfinite(value), value
    json.dumps(value, allow_nan=False)


def check_mouth_channels() -> None:
    scores = {
        "mouthPressLeft": 0.2,
        "mouthPressRight": 0.4,
        "mouthShrugLower": 0.1,
        "mouthShrugUpper": 0.3,
        "mouthUpperUpLeft": 0.5,
        "mouthUpperUpRight": 0.7,
        "mouthLowerDownLeft": 0.2,
        "mouthLowerDownRight": 0.6,
    }
    # Use a bare Category list here; the other tests cover object containers.
    categories = [
        SimpleNamespace(category_name=name, score=value)
        for name, value in scores.items()
    ]
    result = SimpleNamespace(
        face_landmarks=[object()], face_blendshapes=[categories]
    )
    response = response_from_result(81, 810_000_000, result)
    expected = {
        "mouthPress": 0.3,
        "mouthShrug": 0.2,
        "mouthUpperUp": 0.6,
        "mouthLowerDown": 0.4,
    }
    for name, value in expected.items():
        assert math.isclose(response[name], value, abs_tol=1e-9), (name, response)

    # ARKit channels are raw averages with a defensive [0, 1] range clamp.
    clamped_scores = {
        "mouthPressLeft": 2.0,
        "mouthPressRight": 2.0,
        "mouthShrugLower": -1.0,
        "mouthShrugUpper": -1.0,
        "mouthUpperUpLeft": 3.0,
        "mouthUpperUpRight": 2.0,
        "mouthLowerDownLeft": -2.0,
        "mouthLowerDownRight": -1.0,
    }
    categories = [
        SimpleNamespace(category_name=name, score=value)
        for name, value in clamped_scores.items()
    ]
    result = SimpleNamespace(
        face_landmarks=[object()], face_blendshapes=[categories]
    )
    response = response_from_result(83, 830_000_000, result)
    assert response["mouthPress"] == 1.0
    assert response["mouthShrug"] == 0.0
    assert response["mouthUpperUp"] == 1.0
    assert response["mouthLowerDown"] == 0.0

    # Non-finite raw scores are neutralized before averages reach JSON.
    categories = [
        SimpleNamespace(category_name=name, score=float("nan"))
        for name in scores
    ]
    result = SimpleNamespace(
        face_landmarks=[object()],
        face_blendshapes=[SimpleNamespace(categories=categories)],
    )
    response = response_from_result(82, 820_000_000, result)
    for name in expected:
        assert response[name] == 0.0, (name, response)
    assert_finite_json(response)
    print("PASS mouth channel formulas, clamping, and finite JSON")


def check_brow_clamping_and_finite_json() -> None:
    categories = [
        SimpleNamespace(category_name="browOuterUpLeft", score=1.0),
        SimpleNamespace(category_name="browOuterUpRight", score=1.0),
        SimpleNamespace(category_name="browInnerUp", score=1.0),
        SimpleNamespace(category_name="browDownLeft", score=0.0),
        SimpleNamespace(category_name="browDownRight", score=0.0),
    ]
    # A bare Category list exercises the other MediaPipe container form.
    result = SimpleNamespace(face_landmarks=[object()], face_blendshapes=[categories])
    response = response_from_result(7, 70_000_000, result)
    assert response["browL"] == 1.0 and response["browR"] == 1.0
    assert math.isclose(response["browAngleL"], 0.95, abs_tol=1e-9)
    assert math.isclose(response["browAngleR"], 0.95, abs_tol=1e-9)
    assert response["browFormL"] == 1.0 and response["browFormR"] == 1.0

    categories = [
        SimpleNamespace(category_name="browOuterUpLeft", score=float("nan")),
        SimpleNamespace(category_name="browOuterUpRight", score=float("inf")),
        SimpleNamespace(category_name="browInnerUp", score=float("-inf")),
        SimpleNamespace(category_name="browDownLeft", score=float("nan")),
        SimpleNamespace(category_name="browDownRight", score=float("inf")),
    ]
    result = SimpleNamespace(
        face_landmarks=[object()],
        face_blendshapes=[SimpleNamespace(categories=categories)],
    )
    response = response_from_result(8, 80_000_000, result)
    assert_finite_json(response)
    print("PASS brow clamping, diagnostic scores, and finite JSON serialization")


def check_pose_parsing_and_formulas() -> None:
    normalized = [
        synthetic_landmark(i / 100.0, i / 200.0, i / 300.0, 0.5 + i / 100.0)
        for i in range(33)
    ]
    world = [synthetic_landmark(i, i, i, None) for i in range(33)]
    # Left upper arm points down; left lower arm is down/forward. Right
    # upper arm is down/right and its lower arm is down/forward.
    world[11] = synthetic_landmark(0, 0, 0, None)
    world[13] = synthetic_landmark(0, -1, 0, None)
    world[15] = synthetic_landmark(0, -2, 1, None)
    world[12] = synthetic_landmark(0, 0, 0, None)
    world[14] = synthetic_landmark(1, -1, 0, None)
    world[16] = synthetic_landmark(1, -2, 1, None)
    result = SimpleNamespace(
        pose_landmarks=[normalized], pose_world_landmarks=[world]
    )
    fields = pose_fields_from_result(result)
    assert fields["poseFound"] is True
    assert len(fields["poseLandmarks"]) == 33
    assert len(fields["poseWorldLandmarks"]) == 33
    assert math.isclose(fields["poseLandmarks"][0]["visibility"], 0.5)
    assert fields["poseWorldLandmarks"][0]["x"] == 0.0
    expected = {
        "armUpperLeftY": 0.0,
        "armLowerLeftX": 45.0,
        "armUpperRightY": 45.0,
        "armLowerRightX": 45.0,
    }
    for name, value in expected.items():
        assert math.isclose(fields[name], value, abs_tol=1e-9), (name, fields[name])
    json.dumps(fields, allow_nan=False)

    empty = pose_fields_from_result(
        SimpleNamespace(pose_landmarks=[], pose_world_landmarks=[])
    )
    assert empty["poseFound"] is False
    assert empty["poseLandmarks"] == []
    assert empty["poseWorldLandmarks"] == []
    print("PASS pose parsing and arm formulas")


def synthetic_hand(x: float, open_hand: bool, z_offset: float) -> list[SimpleNamespace]:
    points = [synthetic_landmark(x, 0.8, 0.0, 0.9) for _ in range(21)]
    for point in points[1:]:
        point.z = z_offset
    # Thumb: CMC, MCP, IP, tip. Straight and folded thumb chains have
    # opposite/same directions at the MCP joint.
    points[1] = synthetic_landmark(x, 0.75, z_offset, 0.9)
    points[2] = synthetic_landmark(x, 0.70, z_offset, 0.9)
    points[3] = synthetic_landmark(x, 0.65, z_offset, 0.9)
    points[4] = synthetic_landmark(x, 0.60 if open_hand else 0.80, z_offset, 0.9)
    finger_joints = (
        (-0.06, 5, 6, 7, 8),
        (0.00, 9, 10, 11, 12),
        (0.06, 13, 14, 15, 16),
        (0.12, 17, 18, 19, 20),
    )
    for offset, mcp, pip, dip, tip in finger_joints:
        finger_x = x + offset
        points[mcp] = synthetic_landmark(finger_x, 0.60, z_offset, 0.9)
        points[pip] = synthetic_landmark(finger_x, 0.55, z_offset, 0.9)
        points[dip] = synthetic_landmark(finger_x, 0.50, z_offset, 0.9)
        points[tip] = synthetic_landmark(
            finger_x, 0.45 if open_hand else 0.65, z_offset, 0.9
        )
    return points


def check_hand_parsing_and_formulas() -> None:
    left = synthetic_hand(0.2, open_hand=True, z_offset=0.2)
    right = synthetic_hand(0.6, open_hand=False, z_offset=0.0)
    # Exercise both a ClassificationList-like object and a bare Category list.
    handedness = [
        SimpleNamespace(
            categories=[SimpleNamespace(category_name="Left", score=0.99)]
        ),
        [SimpleNamespace(category_name="Right", score=0.98)],
    ]
    result = SimpleNamespace(
        hand_landmarks=[left, right],
        handedness=handedness,
        hand_world_landmarks=[],
    )
    fields = hand_fields_from_result(result)
    assert fields["handFoundL"] is True
    assert fields["handFoundR"] is True
    assert fields["bothHandsFound"] is True
    assert len(fields["handLandmarksL"]) == 21
    assert len(fields["handLandmarksR"]) == 21
    assert math.isclose(fields["handDistance"], 0.4, abs_tol=1e-9)
    assert math.isclose(fields["handLeftOpen"], 1.0, abs_tol=1e-9)
    assert math.isclose(fields["handRightOpen"], 0.0, abs_tol=1e-9)
    assert math.isclose(fields["handLeftAngleX"], 45.0, abs_tol=1e-9)
    assert math.isclose(fields["handLeftAngleZ"], 0.0, abs_tol=1e-9)
    assert math.isclose(fields["handRightAngleX"], 0.0, abs_tol=1e-9)
    assert math.isclose(fields["handRightAngleZ"], 0.0, abs_tol=1e-9)
    for value in fields["handFingerOpenL"]:
        assert math.isclose(value, 1.0, abs_tol=1e-9)
    for value in fields["handFingerOpenR"]:
        assert math.isclose(value, 0.0, abs_tol=1e-9)
    assert len(fields["handFingerOpenL"]) == 5
    assert len(fields["handFingerOpenR"]) == 5
    json.dumps(fields, allow_nan=False)
    print("PASS hand parsing, openness, distance, and angle formulas")


def check_cli_flags() -> None:
    parser = build_argument_parser()
    args = parser.parse_args([])
    assert args.arms is True and args.hands is True
    assert args.arms_every == 3 and args.hands_every == 2
    args = parser.parse_args(["--no-arms", "--no-hands"])
    assert args.arms is False and args.hands is False
    print("PASS arms/hands CLI defaults and disable flags")


class FakeLandmarker:
    def __init__(self, result: Any) -> None:
        self.result = result
        self.calls: list[tuple[Any, int]] = []

    def detect_for_video(self, image: Any, timestamp_ms: int) -> Any:
        self.calls.append((image, timestamp_ms))
        return self.result


def check_reduced_rate_scheduling() -> None:
    processor = FaceProcessor.__new__(FaceProcessor)
    processor.resize = False
    processor.arms_enabled = True
    processor.hands_enabled = True
    processor.arms_every = 3
    processor.hands_every = 2
    processor._last_timestamp_ms = -1
    processor._timestamp_lock = threading.Lock()
    processor._frame_index = 0
    processor._pose_fields = neutral_pose_fields()
    processor._hand_fields = neutral_hand_fields()
    face = FakeLandmarker(
        SimpleNamespace(face_landmarks=[], face_blendshapes=[])
    )
    pose = FakeLandmarker(
        SimpleNamespace(pose_landmarks=[], pose_world_landmarks=[])
    )
    hand = FakeLandmarker(
        SimpleNamespace(
            hand_landmarks=[], handedness=[], hand_world_landmarks=[]
        )
    )
    processor._landmarker = face
    processor._pose_landmarker = pose
    processor._hand_landmarker = hand
    payload = blank_jpeg()
    for index in range(5):
        processor.process(
            {"sequence": index, "relativeTicks": (index + 1) * 10_000_000},
            payload,
        )
    assert len(face.calls) == 5
    assert len(pose.calls) == 2
    assert len(hand.calls) == 3
    face_frames = {timestamp: image for image, timestamp in face.calls}
    for detector in (pose, hand):
        for image, timestamp in detector.calls:
            assert face_frames[timestamp] is image
    print("PASS reduced-rate scheduling and shared JPEG frames")


def assert_neutral(response: dict[str, Any]) -> None:
    assert response["faceFound"] is False, response
    assert "error" not in response, response
    for name in EXPRESSION_NAMES:
        assert response[name] == 0.0, (name, response[name])
    for defaults in (neutral_head_fields(), neutral_pose_fields(), neutral_hand_fields()):
        for name, value in defaults.items():
            assert response[name] == value, (name, response[name])


def exchange(
    connection: socket.socket,
    reader: Any,
    sequence: int,
    relative_ticks: int,
    payload: bytes,
) -> dict[str, Any]:
    header = {
        "sequence": sequence,
        "relativeTicks": relative_ticks,
        "length": len(payload),
    }
    connection.sendall(json.dumps(header).encode("utf-8") + b"\n" + payload)
    line = reader.readline()
    if not line:
        raise AssertionError(f"no response for sequence {sequence}")
    response = json.loads(line)
    assert response["sequence"] == sequence, response
    assert response["relativeTicks"] == relative_ticks, response
    return response


def main() -> int:
    processor = FaceProcessor(MODEL_PATH, resize=False)
    server: SidecarServer | None = None
    thread: threading.Thread | None = None
    server_errors: list[Exception] = []
    try:
        check_blendshape_math()
        check_category_containers()
        check_head_matrix_math()
        check_brow_clamping_and_finite_json()
        check_mouth_channels()
        check_pose_parsing_and_formulas()
        check_hand_parsing_and_formulas()
        check_cli_flags()
        check_reduced_rate_scheduling()

        # Equal or decreasing Kinect timestamps must still advance MediaPipe time.
        assert processor.next_timestamp_ms(10_000_000) == 1000
        assert processor.next_timestamp_ms(10_000_000) == 1001
        assert processor.next_timestamp_ms(5_000_000) == 1002
        print("PASS monotonic timestamps")

        payload = blank_jpeg()
        server = SidecarServer(processor, host="127.0.0.1", port=0)
        address = server.start()

        def run_server() -> None:
            try:
                server.serve_forever()
            except Exception as exc:  # pragma: no cover - reported below
                server_errors.append(exc)

        thread = threading.Thread(target=run_server, name="sidecar-self-test", daemon=True)
        thread.start()

        # Two requests on one connection exercise exact framing and persistence.
        with socket.create_connection(address, timeout=5) as connection:
            with connection.makefile("rb") as reader:
                assert_neutral(exchange(connection, reader, 1, 10_000_000, payload))
                assert_neutral(exchange(connection, reader, 2, 10_000_000, payload))
        print("PASS blank JPEG and persistent connection")

        # A valid frame with an invalid image gets an error response.  A malformed
        # header then gets one error response and closes only that connection.
        with socket.create_connection(address, timeout=5) as connection:
            with connection.makefile("rb") as reader:
                response = exchange(connection, reader, 3, 20_000_000, b"not a JPEG")
                assert response["faceFound"] is False
                assert response.get("error"), response
                connection.sendall(b"{not-json}\n")
                line = reader.readline()
                assert line, "no response for malformed header"
                response = json.loads(line)
                assert response["sequence"] is None
                assert response.get("error"), response
        print("PASS image and protocol errors")

        # A fresh sequential connection proves the accept loop survived both errors.
        with socket.create_connection(address, timeout=5) as connection:
            with connection.makefile("rb") as reader:
                assert_neutral(exchange(connection, reader, 4, 30_000_000, payload))
        print("PASS sequential reconnection")
    finally:
        if server is not None:
            server.close()
        if thread is not None:
            thread.join(timeout=5)
        processor.close()

    if thread is not None and thread.is_alive():
        raise AssertionError("server thread did not shut down")
    if server_errors:
        raise server_errors[0]
    print("PASS graceful shutdown")
    print("SELF-TEST OK")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
