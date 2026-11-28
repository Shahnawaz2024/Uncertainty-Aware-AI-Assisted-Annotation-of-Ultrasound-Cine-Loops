"""The model behind /v1/propagate. For now the CAMUS U-Net segments each frame on its own (LLD 2.3)."""

import hashlib
from collections.abc import Iterable
from dataclasses import dataclass
from pathlib import Path
from typing import Protocol

import numpy as np
import torch
from numpy.typing import NDArray

from ultrasound.inference import best_device, load_model, predict
from ultrasound.postprocess import clean_prediction

from echowave_inference.config import Settings
from echowave_inference.quality import contour_uncertainty

STRUCTURE_LABELS = {"LVCavity": 1, "Myocardium": 2, "LeftAtrium": 3}  # CAMUS label k of each target structure
UNET_CLASSES = 4  # K in H / log K: background plus the three structures


@dataclass(frozen=True)
class Segmentation:
    mask: NDArray[np.bool_]  # frame-sized
    uncertainty: float | None  # U in [0, 1]; None when the mask is empty
    entropy: np.ndarray | None = None


class Engine(Protocol):
    model_id: str
    model_version: str
    device: str
    method: str

    def segment(self, image: NDArray[np.uint8], label: int) -> Segmentation: ...


def file_version(path: Path) -> str:
    """The first 12 hex digits of the file's SHA-256, so the version changes whenever the file does."""
    digest = hashlib.sha256()
    with path.open("rb") as file:
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()[:12]


def resolve_device(name: str) -> torch.device:
    """`auto` is CUDA, else MPS, else CPU (LLD 2.3)."""
    return best_device() if name == "auto" else torch.device(name)


class UNetEngine:
    """Segments every frame on its own with the CAMUS U-Net; agreement A is not available."""

    method = "independent"

    def __init__(self, model_path: Path, model_id: str, device: torch.device, mc_samples: int = 10, seed: int = 0) -> None:
        if not model_path.is_file():
            raise FileNotFoundError(
                f"Model file not found: {model_path}. Train one with `python -m ultrasound.train` or set ECHOWAVE_MODEL_PATH."
            )
        self.model = load_model(model_path, device)
        self.model_id = model_id
        self.model_version = file_version(model_path)
        self.torch_device = device
        self.device = device.type
        self.mc_samples = mc_samples
        self.seed = seed

    @classmethod
    def from_settings(cls, settings: Settings) -> "UNetEngine":
        device = resolve_device(settings.device)
        return cls(settings.model_path, settings.model_id, device, settings.mc_samples, settings.seed)

    def segment(self, image: NDArray[np.uint8], label: int) -> Segmentation:
        """The usual prediction plus post-processing gives the mask; MC-dropout passes give U."""
        return self.segment_all(image, (label,))[label]

    def segment_all(self, image: NDArray[np.uint8], labels: Iterable[int]) -> dict[int, Segmentation]:
        """Several structures from the same passes, since the U-Net predicts every class at once."""
        predicted, _ = predict(self.model, image, self.torch_device)
        cleaned = clean_prediction(predicted, image)
        masks = {label: cleaned == label for label in labels}
        if not any(mask.any() for mask in masks.values()):
            return {label: Segmentation(mask, None) for label, mask in masks.items()}
        torch.manual_seed(self.seed)  # the same dropout draws for every frame, so U is repeatable
        _, entropy = predict(self.model, image, self.torch_device, mc_samples=self.mc_samples)
        if entropy is None:
            raise RuntimeError("predict returned no entropy map for an MC-dropout run")
        # An empty mask has no contour, so contour_uncertainty gives None for it.
        return {label: Segmentation(mask, contour_uncertainty(entropy, mask, UNET_CLASSES), entropy)
                for label, mask in masks.items()}
