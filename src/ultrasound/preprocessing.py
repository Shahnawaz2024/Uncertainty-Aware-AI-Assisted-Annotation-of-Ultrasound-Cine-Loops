"""Resizing, intensity normalisation and the ultrasound sector (field-of-view) mask."""

from typing import cast

import cv2
import numpy as np
from numpy.typing import NDArray
from scipy import ndimage
from skimage.morphology import convex_hull_image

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


def label_components(binary: NDArray[np.bool_]) -> tuple[NDArray[np.int32], int]:
    """Label connected components; returns the label map and the number of components.

    Passing a preallocated `output` makes `ndimage.label` return only the count and keeps
    the label map's dtype known. scipy ships no type hints, so the checker infers a union
    of both return forms from its source; the cast records which one this call produces.
    """
    labels = np.zeros(binary.shape, dtype=np.int32)
    count = cast(int, ndimage.label(binary, output=labels))
    return labels, count


def sector_mask(image: np.ndarray, threshold: int = 1) -> np.ndarray:
    """Boolean mask of the fan-shaped imaging sector.

    Everything outside it (black corners, text, scale bar) cannot contain anatomy,
    so predictions there are discarded.
    """
    # Opening removes specks and thin text/scale-bar strokes before picking the fan.
    fov = ndimage.binary_opening(image >= threshold, structure=np.ones((3, 3)), iterations=2)
    # scipy has no type hints; binary_opening returns a boolean array.
    labels, count = label_components(cast(NDArray[np.bool_], fov))
    if count == 0:
        return fov
    largest = np.argmax(np.bincount(labels.ravel())[1:]) + 1
    # The fan is convex, so its hull also covers dark blood pools that touch its edge
    # (thresholding alone cut those off, deleting real LV/LA pixels).
    return convex_hull_image(labels == largest)
