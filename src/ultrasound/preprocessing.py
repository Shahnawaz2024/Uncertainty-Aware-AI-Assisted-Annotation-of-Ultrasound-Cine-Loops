"""Resizing, intensity normalisation and the ultrasound sector (field-of-view) mask."""

import cv2
import numpy as np
from scipy import ndimage

IMAGE_SIZE = 256


def resize_image(image: np.ndarray, size: int = IMAGE_SIZE) -> np.ndarray:
    return cv2.resize(image, (size, size), interpolation=cv2.INTER_AREA)


def resize_mask(mask: np.ndarray, shape: tuple[int, int]) -> np.ndarray:
    """Resize a label map. Nearest neighbour keeps labels valid (no blended 1.5s)."""
    height, width = shape
    return cv2.resize(mask, (width, height), interpolation=cv2.INTER_NEAREST)


def normalize(image: np.ndarray) -> np.ndarray:
    """Scale a uint8 image to float32 in [0, 1]."""
    return image.astype(np.float32) / 255.0


def sector_mask(image: np.ndarray, threshold: int = 1) -> np.ndarray:
    """Boolean mask of the fan-shaped imaging sector.

    Everything outside it (black corners, text, scale bar) cannot contain anatomy,
    so predictions there are discarded.
    """
    fov = image >= threshold
    fov = ndimage.binary_closing(fov, structure=np.ones((5, 5)), iterations=2)
    fov = ndimage.binary_fill_holes(fov)
    labels, count = ndimage.label(fov)
    if count == 0:
        return fov
    largest = np.argmax(np.bincount(labels.ravel())[1:]) + 1
    fov = labels == largest
    # Pull the edge in slightly: the sector border itself is a bright artefact.
    return ndimage.binary_erosion(fov, structure=np.ones((3, 3)), iterations=3)
