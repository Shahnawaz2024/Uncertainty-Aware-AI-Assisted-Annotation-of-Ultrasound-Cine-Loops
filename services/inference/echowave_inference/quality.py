"""The uncertainty U of LLD 3.2: normalised entropy averaged over a band around the predicted contour."""

import math

import cv2
import numpy as np
from numpy.typing import NDArray

BAND_WIDTH = 3  # pixels on each side of the contour


def normalize_entropy(entropy: np.ndarray, num_classes: int) -> NDArray[np.float64]:
    """H / log K: 0 where the model is certain, 1 where every class is equally likely.

    `entropy` is H = -sum(p log p) with the natural log, as ultrasound.inference.predict returns it.
    """
    return np.clip(entropy / math.log(num_classes), 0.0, 1.0)


def contour_band(mask: np.ndarray, width: int = BAND_WIDTH) -> NDArray[np.bool_]:
    """Pixels within `width` px of the mask's contour, inside or outside. The image edge is not a contour."""
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * width + 1, 2 * width + 1))
    binary = np.asarray(mask, dtype=np.uint8)
    grown = cv2.dilate(binary, kernel).astype(bool)
    shrunk = cv2.erode(binary, kernel).astype(bool)
    return grown & ~shrunk


def contour_uncertainty(entropy: np.ndarray, mask: np.ndarray, num_classes: int) -> float | None:
    """U in [0, 1], or None when the mask has no contour (empty, or covering the whole image)."""
    band = contour_band(mask)
    if not band.any():
        return None
    return float(normalize_entropy(entropy, num_classes)[band].mean())
