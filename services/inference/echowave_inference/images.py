"""PNG and NIfTI conversion, and the mask rules of LLD 9.4."""

import tempfile
from pathlib import Path
from typing import cast

import cv2
import numpy as np
from numpy.typing import NDArray

from ultrasound import camus

from echowave_inference.errors import invalid

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
GZIP_MAGIC = b"\x1f\x8b"
MIN_FRAMES, MAX_FRAMES = 2, 300  # a cine loop has 2 to 300 frames (LLD 9.4)


def size(shape: tuple[int, ...]) -> str:
    """Width x height, as people read image sizes."""
    return f"{shape[1]}x{shape[0]}"


def decode_png(data: bytes, what: str) -> NDArray[np.uint8]:
    """Decode an 8-bit, one-channel PNG. Anything else is rejected with a message naming `what`."""
    if not data.startswith(PNG_SIGNATURE):
        raise invalid(f"{what} is not a PNG file.")
    image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_UNCHANGED)
    if image is None:
        raise invalid(f"{what} could not be decoded.")
    if image.ndim != 2 or image.dtype != np.uint8:
        raise invalid(f"{what} must be an 8-bit grayscale PNG.", shape=list(image.shape), dtype=str(image.dtype))
    return cast(NDArray[np.uint8], image)  # checked just above


def encode_png(image: np.ndarray) -> bytes:
    ok, buffer = cv2.imencode(".png", image)
    if not ok:
        raise RuntimeError("PNG encoding failed")
    return buffer.tobytes()


def encode_frames(frames: NDArray[np.uint8]) -> list[bytes]:
    return [encode_png(frame) for frame in frames]


def mask_png(mask: NDArray[np.bool_]) -> bytes:
    """A boolean mask in the platform's format: 8-bit PNG, 0 background, 255 structure."""
    return encode_png(mask.astype(np.uint8) * 255)


def check_mask(mask: NDArray[np.uint8], shape: tuple[int, ...], what: str) -> None:
    """A mask is frame-sized, holds only 0 and 255, and is not empty (LLD 9.4)."""
    if mask.shape != shape:
        raise invalid(f"{what} is {size(mask.shape)}, but the frames are {size(shape)}.")
    unexpected = np.setdiff1d(np.unique(mask), (0, 255))
    if unexpected.size:
        raise invalid(f"{what} may only contain the values 0 and 255.", unexpected_values=unexpected[:10].tolist())
    if not mask.any():
        raise invalid(f"{what} is empty.")


def to_uint8(volume: np.ndarray) -> NDArray[np.uint8]:
    """8-bit frames. Whole numbers from 0 to 255 (CAMUS) are kept exactly; anything else is scaled to 0-255."""
    if volume.dtype == np.uint8:
        return volume
    values = np.nan_to_num(volume.astype(np.float64))
    if values.min() >= 0 and values.max() <= 255 and np.array_equal(values, np.round(values)):
        return values.astype(np.uint8)
    low, high = values.min(), values.max()
    if high == low:
        return np.zeros(values.shape, np.uint8)
    return np.round((values - low) / (high - low) * 255).astype(np.uint8)


def decode_nifti(data: bytes, filename: str) -> NDArray[np.uint8]:
    """Frames (T, H, W) from a NIfTI cine loop (.nii or .nii.gz), upright as in training."""
    suffix = ".nii.gz" if data.startswith(GZIP_MAGIC) else ".nii"
    volume: np.ndarray | None = None
    reason = ""
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / f"upload{suffix}"
        path.write_bytes(data)
        try:
            # A copy, so nibabel's memory map of an uncompressed .nii is closed before the folder is removed
            # (Windows cannot delete a file that is still open).
            volume = np.array(camus.read_nifti(path))
        except Exception as error:  # nibabel raises several types for damaged or foreign files
            # name the upload, not this service's temp file; keep only the text, so no reference to the open file
            # outlives this block
            reason = str(error).replace(str(path), filename).replace(path.as_posix(), filename)
    if volume is None:
        raise invalid(f"{filename} could not be decoded as NIfTI.", reason=reason)
    if volume.ndim == 2:
        raise invalid(f"{filename} has only one frame; a cine loop needs at least {MIN_FRAMES}.")
    if volume.ndim != 3:
        raise invalid(f"{filename} must hold a sequence of 2-D frames, not a {volume.ndim}-D volume.")
    count = int(volume.shape[0])
    if not MIN_FRAMES <= count <= MAX_FRAMES:
        noun = "frame" if count == 1 else "frames"
        raise invalid(f"{filename} has {count} {noun}; a cine loop needs {MIN_FRAMES} to {MAX_FRAMES}.", frame_count=count)
    return to_uint8(volume)
