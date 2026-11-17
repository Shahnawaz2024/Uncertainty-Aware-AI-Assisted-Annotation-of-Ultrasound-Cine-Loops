"""Cine loops as video files: write 8-bit frames as MP4 and read uploaded MP4, MPEG or AVI files.

MPEG-4 video stores colour at half resolution, so its frames must have an even width and height. An odd-sized
loop (most CAMUS loops are 519 or 549 rows high) is padded with one black row at the bottom or one black column
at the right before it is written; nothing is scaled, and cropping the decoded frames to the original size gives
the loop back (DECISIONS.md, decision 17).
"""

import os
import tempfile
from pathlib import Path
from typing import cast

import cv2
import numpy as np
from numpy.typing import NDArray

from echowave_inference.errors import invalid
from echowave_inference.images import MAX_FRAMES, MIN_FRAMES

VIDEO_EXTENSIONS = (".mp4", ".mpg", ".mpeg", ".avi")
CODECS = {"mp4v": "mp4v", "h264": "avc1"}  # name used here -> FourCC given to OpenCV's FFmpeg


def is_video(filename: str) -> bool:
    return filename.lower().endswith(VIDEO_EXTENSIONS)


def pad_to_even(frames: np.ndarray) -> np.ndarray:
    """Frames (T, H, W) or (T, H, W, 3) with one black row and/or column added where H or W is odd."""
    height, width = frames.shape[1:3]
    extra_rows, extra_columns = height % 2, width % 2
    if not extra_rows and not extra_columns:
        return frames
    padding = [(0, 0), (0, extra_rows), (0, extra_columns)] + [(0, 0)] * (frames.ndim - 3)
    return np.pad(frames, padding)


def write_video(path: Path, frames: np.ndarray, fps: float, codec: str = "mp4v") -> tuple[int, int]:
    """Write frames (T, H, W) grayscale or (T, H, W, 3) BGR, uint8, as a video; returns the written (height, width).

    The file appears complete or not at all: it is written next to `path` and renamed when finished.
    """
    if frames.dtype != np.uint8 or frames.ndim not in (3, 4):
        raise ValueError("frames must be uint8, shaped (T, H, W) or (T, H, W, 3)")
    padded = pad_to_even(frames)
    height, width = padded.shape[1:3]
    colour = padded.ndim == 4
    partial = path.with_name(f".{path.stem}.partial{path.suffix}")
    writer = cv2.VideoWriter(str(partial), cv2.CAP_FFMPEG, cv2.VideoWriter.fourcc(*CODECS[codec]), fps, (width, height), colour)
    if not writer.isOpened():
        raise RuntimeError(f"OpenCV cannot write {codec} video to {path}")
    try:
        for frame in padded:
            writer.write(frame)
    finally:
        writer.release()
    os.replace(partial, path)
    return height, width


def read_video(path: Path, what: str, max_frames: int = MAX_FRAMES) -> tuple[NDArray[np.uint8], float | None]:
    """Frames (T, H, W) as 8-bit grayscale, in playing order, and the frame rate the file states (None if none).

    Raises `invalid` (E03 in the API) for a file OpenCV cannot read, frames of different sizes, fewer than
    MIN_FRAMES frames or more than `max_frames`.
    """
    capture = cv2.VideoCapture(str(path), cv2.CAP_FFMPEG)
    frames: list[np.ndarray] = []
    try:
        if not capture.isOpened():
            raise invalid(f"{what} could not be decoded as video.")
        fps = float(capture.get(cv2.CAP_PROP_FPS))
        while True:
            ok, image = capture.read()  # read to the end: the container's frame count is only an estimate
            if not ok:
                break
            if len(frames) == max_frames:
                raise invalid(f"{what} has more than {max_frames} frames; a cine loop needs {MIN_FRAMES} to {max_frames}.")
            gray = image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
            if frames and gray.shape != frames[0].shape:
                raise invalid(f"{what} changes frame size at frame {len(frames)}.")
            frames.append(gray)
    finally:
        capture.release()
    if not frames:
        raise invalid(f"{what} could not be decoded as video.")
    if len(frames) < MIN_FRAMES:
        noun = "frame" if len(frames) == 1 else "frames"
        raise invalid(f"{what} has {len(frames)} {noun}; a cine loop needs {MIN_FRAMES} to {max_frames}.", frame_count=len(frames))
    frame_rate = round(fps, 3) if np.isfinite(fps) and fps > 0 else None
    return cast(NDArray[np.uint8], np.stack(frames)), frame_rate


def decode_video(data: bytes, filename: str) -> tuple[NDArray[np.uint8], float | None]:
    """Frames and frame rate of an uploaded video; OpenCV reads from a file, so the bytes go to a temporary one."""
    suffix = Path(filename).suffix.lower() if is_video(filename) else ".mp4"
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / f"upload{suffix}"
        path.write_bytes(data)
        return read_video(path, filename)
