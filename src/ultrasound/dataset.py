"""PyTorch dataset of annotated CAMUS ED/ES frames, with light augmentation."""

from pathlib import Path

import cv2
import numpy as np
import torch
from torch.utils.data import Dataset

from ultrasound import camus
from ultrasound.preprocessing import IMAGE_SIZE, normalize, resize_image, resize_mask


class CamusFrames(Dataset):
    """All ED and ES frames (both views) for the given patients, resized to IMAGE_SIZE."""

    def __init__(self, patients: list[str], root: Path = camus.DEFAULT_ROOT, augment: bool = False) -> None:
        self.augment = augment
        self.images, self.masks = [], []
        for patient in patients:
            for view in camus.VIEWS:
                for phase in camus.PHASES:
                    image, mask = camus.load_frame(patient, view, phase, root)
                    self.images.append(resize_image(image))
                    self.masks.append(resize_mask(mask, (IMAGE_SIZE, IMAGE_SIZE)))

    def __len__(self) -> int:
        return len(self.images)

    def __getitem__(self, index: int) -> tuple[torch.Tensor, torch.Tensor]:
        image, mask = self.images[index], self.masks[index]
        if self.augment:
            image, mask = _augment(image, mask)
        return torch.from_numpy(normalize(image))[None], torch.from_numpy(mask.astype(np.int64))


def _augment(image: np.ndarray, mask: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Small rotation/scale/shift plus brightness and contrast jitter.

    No flips: left/right and apex orientation are anatomically meaningful.
    """
    rng = np.random.default_rng()
    centre = (IMAGE_SIZE / 2, IMAGE_SIZE / 2)
    matrix = cv2.getRotationMatrix2D(centre, rng.uniform(-10, 10), rng.uniform(0.9, 1.1))
    matrix[:, 2] += rng.uniform(-0.05, 0.05, size=2) * IMAGE_SIZE
    size = (IMAGE_SIZE, IMAGE_SIZE)
    image = cv2.warpAffine(image, matrix, size, flags=cv2.INTER_LINEAR, borderValue=0)
    mask = cv2.warpAffine(mask, matrix, size, flags=cv2.INTER_NEAREST, borderValue=0)
    gain, bias = rng.uniform(0.8, 1.2), rng.uniform(-20, 20)
    image = np.clip(image.astype(np.float32) * gain + bias, 0, 255).astype(np.uint8)
    return image, mask
