"""Test helpers: a stand-in engine, synthetic frames and masks, and request builders."""

import base64
import gzip
import json
from typing import cast

import cv2
import nibabel as nib
import numpy as np
from numpy.typing import NDArray

from echowave_inference.engine import Segmentation
from echowave_inference.images import encode_png

KEY = "test-service-key-0123456789"
HEADERS = {"X-Service-Key": KEY}
SHAPE = (48, 64)  # height, width of the synthetic frames


class FakeEngine:
    """Stands in for the U-Net: a centred rectangle on every frame, with a fixed U."""

    model_id = "camus-unet"
    model_version = "fake00000000"
    device = "cpu"
    method = "independent"

    def __init__(self, uncertainty: float | None = 0.25) -> None:
        self.uncertainty = uncertainty
        self.labels: list[int] = []  # the CAMUS label asked for, once per segmented frame

    def segment(self, image: NDArray[np.uint8], label: int) -> Segmentation:
        self.labels.append(label)
        mask = np.zeros(image.shape, dtype=bool)
        height, width = image.shape
        mask[height // 4 : 3 * height // 4, width // 4 : 3 * width // 4] = True
        return Segmentation(mask, self.uncertainty)


def frame(index: int, shape: tuple[int, int] = SHAPE) -> NDArray[np.uint8]:
    """A synthetic grayscale frame whose content depends on its index."""
    return np.random.default_rng(index).integers(0, 256, size=shape, dtype=np.uint8)


def disk_mask(shape: tuple[int, int] = SHAPE, radius: int = 10) -> NDArray[np.uint8]:
    """A 0/255 mask with one filled circle in the middle."""
    mask = np.zeros(shape, np.uint8)
    cv2.circle(mask, (shape[1] // 2, shape[0] // 2), radius, 255, thickness=-1)
    return mask


def propagate_request(
    start: int,
    end: int,
    trusted: list[int] | None = None,
    structure: str = "LVCavity",
    model_id: str = "camus-unet",
    frames: list[bytes] | None = None,
    masks: list[bytes] | None = None,
) -> tuple[dict[str, str], list[tuple[str, tuple[str, bytes, str]]]]:
    """Form data and files for POST /v1/propagate; by default both ends are trusted."""
    trusted = [start, end] if trusted is None else trusted
    frames = [encode_png(frame(index)) for index in range(start, end + 1)] if frames is None else frames
    masks = [encode_png(disk_mask()) for _ in trusted] if masks is None else masks
    params = {"start": start, "end": end, "target_structure": structure, "model_id": model_id, "trusted_indices": trusted}
    files = [("frames", (f"{start + offset:06d}.png", data, "image/png")) for offset, data in enumerate(frames)]
    files += [("masks", (f"{index:06d}.png", data, "image/png")) for index, data in zip(trusted, masks)]
    return {"params": json.dumps(params)}, files


def decode_b64_png(text: str) -> NDArray[np.uint8]:
    image = cv2.imdecode(np.frombuffer(base64.b64decode(text), np.uint8), cv2.IMREAD_UNCHANGED)
    assert image is not None, "not a PNG"
    return cast(NDArray[np.uint8], image)


def nifti_bytes(upright: np.ndarray, compress: bool = True) -> bytes:
    """A NIfTI file holding `upright` frames, stored (width, height[, time]) as CAMUS stores them."""
    stored = upright.T if upright.ndim == 2 else np.transpose(upright, (2, 1, 0))
    data = nib.Nifti1Image(stored, np.eye(4)).to_bytes()
    return gzip.compress(data) if compress else data
