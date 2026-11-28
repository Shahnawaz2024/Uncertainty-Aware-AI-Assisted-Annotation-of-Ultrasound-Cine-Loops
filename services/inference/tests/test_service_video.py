"""Video cine loops: writing (make_videos.py) and decoding uploads (POST /v1/decode). Synthetic videos only."""

from pathlib import Path

import cv2
import numpy as np
import pytest
from fastapi.testclient import TestClient

from echowave_inference.errors import ServiceError
from echowave_inference.video import decode_video, is_video, pad_to_even, read_video, write_video
from service_helpers import decode_b64_png, nifti_bytes

HEIGHT, WIDTH = 47, 63  # odd on purpose: MPEG-4 needs even sizes, so the writer pads


def loop(count: int, height: int = HEIGHT, width: int = WIDTH) -> np.ndarray:
    """Smooth frames that a lossy codec keeps close; brightness rises with the frame index, so order is visible."""
    ramp = np.linspace(0, 120, width)[None, :] + np.linspace(0, 60, height)[:, None]
    return np.stack([np.clip(ramp + 6 * i, 0, 255).astype(np.uint8) for i in range(count)])


def video_bytes(tmp_path: Path, frames: np.ndarray, name: str, fourcc: str, fps: float = 25.0) -> bytes:
    """A video written with OpenCV's FFmpeg, as another tool might hand it in."""
    path = tmp_path / name
    padded = pad_to_even(frames)
    writer = cv2.VideoWriter(str(path), cv2.CAP_FFMPEG, cv2.VideoWriter.fourcc(*fourcc), fps,
                             (padded.shape[2], padded.shape[1]), False)
    assert writer.isOpened()
    for frame in padded:
        writer.write(frame)
    writer.release()
    return path.read_bytes()


def test_pad_to_even_adds_one_black_row_and_column_only_where_needed() -> None:
    frames = np.full((2, 5, 7), 9, np.uint8)
    padded = pad_to_even(frames)
    assert padded.shape == (2, 6, 8)
    np.testing.assert_array_equal(padded[:, :5, :7], frames)
    assert not padded[:, 5, :].any() and not padded[:, :, 7].any()
    even = np.zeros((2, 4, 6), np.uint8)
    assert pad_to_even(even) is even


@pytest.mark.parametrize("codec", ["mp4v", "h264"])
def test_written_video_reads_back_in_order_at_its_frame_rate(tmp_path: Path, codec: str) -> None:
    frames = loop(12)
    path = tmp_path / "loop.mp4"
    try:
        size = write_video(path, frames, fps=55.4, codec=codec)
    except RuntimeError as error:
        if codec == "h264" and "cannot write h264" in str(error):
            # The pip OpenCV build on Windows has no H.264 encoder (it needs a separate OpenH264 library).
            pytest.skip(f"this platform's OpenCV cannot write H.264: {error}")
        raise
    assert size == (HEIGHT + 1, WIDTH + 1)
    assert not list(tmp_path.glob(".*partial*")), "the temporary file is renamed, not left behind"
    decoded, fps = read_video(path, "loop.mp4")
    assert decoded.shape == (12, HEIGHT + 1, WIDTH + 1)
    assert fps == pytest.approx(55.4, abs=0.01)
    cropped = decoded[:, :HEIGHT, :WIDTH].astype(int)
    assert np.abs(cropped - frames).mean() < 3  # lossy, but close
    assert (np.diff(cropped.mean(axis=(1, 2))) > 0).all(), "frames come back in their original order"


def test_colour_frames_are_written_and_read_back_as_grayscale(tmp_path: Path) -> None:
    gray = loop(4)
    path = tmp_path / "overlay.mp4"
    write_video(path, np.repeat(gray[..., None], 3, axis=3), fps=25.0)
    decoded, _ = read_video(path, "overlay.mp4")
    assert decoded.ndim == 3 and np.abs(decoded[:, :HEIGHT, :WIDTH].astype(int) - gray).mean() < 3


def test_is_video_goes_by_extension() -> None:
    assert all(is_video(name) for name in ("a.mp4", "B.MPG", "c.mpeg", "d.avi"))
    assert not any(is_video(name) for name in ("a.nii.gz", "b.nii", "c.png", "mp4"))


# --- POST /v1/decode with video -------------------------------------------------------------

@pytest.mark.parametrize(("name", "fourcc"), [("loop.mp4", "mp4v"), ("loop.avi", "MJPG"), ("loop.mpg", "PIM1"), ("loop.mpeg", "PIM1")])
def test_decode_returns_video_frames_in_order_and_the_frame_rate(client: TestClient, tmp_path: Path, name: str, fourcc: str) -> None:
    frames = loop(8)
    response = client.post("/v1/decode", files={"file": (name, video_bytes(tmp_path, frames, name, fourcc), "video/mp4")})
    assert response.status_code == 200, response.text
    body = response.json()
    assert (body["frame_count"], body["width"], body["height"]) == (8, WIDTH + 1, HEIGHT + 1)
    assert body["frame_rate"] == pytest.approx(25.0)
    decoded = np.stack([decode_b64_png(f["png"]) for f in body["frames"]])[:, :HEIGHT, :WIDTH].astype(int)
    assert [f["index"] for f in body["frames"]] == list(range(8))
    assert np.abs(decoded - frames).mean() < 4
    assert (np.diff(decoded.mean(axis=(1, 2))) > 0).all()


def test_decode_of_nifti_has_no_frame_rate(client: TestClient) -> None:
    body = client.post("/v1/decode", files={"file": ("a.nii.gz", nifti_bytes(loop(3)), "application/gzip")}).json()
    assert body["frame_count"] == 3 and body["frame_rate"] is None


@pytest.mark.parametrize(
    ("frames", "content", "expected"),
    [
        (None, b"not a video at all", "could not be decoded as video"),
        (1, None, "has 1 frame;"),
        (301, None, "more than 300 frames"),
    ],
)
def test_decode_rejects_videos_it_cannot_use(client: TestClient, tmp_path: Path, frames: int | None, content: bytes | None, expected: str) -> None:
    data = content if content is not None else video_bytes(tmp_path, loop(frames or 0, 16, 16), "v.mp4", "mp4v")
    response = client.post("/v1/decode", files={"file": ("loop_07.mp4", data, "video/mp4")})
    assert response.status_code == 422
    body = response.json()
    assert body["code"] == "invalid_request" and expected in body["message"] and "loop_07.mp4" in body["message"]


@pytest.mark.parametrize("name", ["notes.mpg", "notes.mpeg", "notes.avi"])
def test_decode_rejects_a_text_file_renamed_to_a_video_extension(client: TestClient, name: str) -> None:
    """TC-EW-IP02 step 3."""
    response = client.post("/v1/decode", files={"file": (name, b"meeting notes, not a video\n" * 20, "video/mpeg")})
    assert response.status_code == 422
    assert response.json()["message"] == f"{name} could not be decoded as video."


def test_decode_video_names_the_upload_not_a_temporary_file() -> None:
    with pytest.raises(ServiceError) as raised:
        decode_video(b"\x00" * 64, "echo.avi")
    assert raised.value.message.startswith("echo.avi ")
