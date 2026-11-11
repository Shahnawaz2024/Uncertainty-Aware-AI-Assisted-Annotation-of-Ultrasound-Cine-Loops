"""Clean up predicted label maps using anatomical prior knowledge."""

from collections.abc import Iterable
from typing import cast

import numpy as np
from numpy.typing import NDArray
from scipy import ndimage

from ultrasound import FOREGROUND_CLASSES
from ultrasound.preprocessing import sector_mask

MYOCARDIUM = 2  # a ring around the LV cavity, so its hole must stay open


def _label_components(class_mask: NDArray[np.bool_]) -> tuple[NDArray[np.int32], int]:
    """Label connected components; returns the label map and the number of components.

    Passing a preallocated `output` makes `ndimage.label` return only the count and keeps
    the label map's dtype known. scipy ships no type hints, so the checker infers a union
    of both return forms from its source; the cast records which one this call produces.
    """
    labels = np.zeros(class_mask.shape, dtype=np.int32)
    count = cast(int, ndimage.label(class_mask, output=labels))
    return labels, count


def keep_largest_component(
    mask: np.ndarray,
    classes: Iterable[int] = FOREGROUND_CLASSES,
    allowed: np.ndarray | None = None,
) -> np.ndarray:
    """Keep the largest connected component for each class and fill its holes.

    With `allowed`, a region is a candidate only when it lies mostly inside that mask, so
    a blob in an image corner (specks, text, scale bar) cannot win even if it is large.
    """
    arr = np.asarray(mask)
    if arr.ndim != 2:
        raise ValueError("mask must be a 2D array")

    allowed_weights: NDArray[np.float64] | None = None
    if allowed is not None:
        allowed_mask = np.asarray(allowed, dtype=bool)
        if allowed_mask.shape != arr.shape:
            raise ValueError("allowed mask must match the shape of the input mask")
        allowed_weights = allowed_mask.ravel().astype(np.float64)

    cleaned = np.zeros_like(arr)
    for cls in classes:
        labels, count = _label_components(arr == cls)
        if count == 0:
            continue

        flat_labels = labels.ravel()
        sizes = np.bincount(flat_labels)[1:]
        if allowed_weights is not None:
            inside = np.bincount(flat_labels, weights=allowed_weights)[1:]
            sizes = np.where(inside > sizes / 2, sizes, 0)
            if not sizes.any():
                continue

        region = labels == int(np.argmax(sizes)) + 1
        if cls != MYOCARDIUM:
            region = ndimage.binary_fill_holes(region)
        cleaned[region & (cleaned == 0)] = cls

    return cleaned


def clean_prediction(mask: np.ndarray, image: np.ndarray) -> np.ndarray:
    """Keep one region per class, ignoring regions that sit mainly outside the ultrasound sector.

    Regions are not clipped at the sector edge: CAMUS annotators extend a structure past
    the edge of the fan when it is cut off, and clipping would remove those pixels.
    """
    return keep_largest_component(mask, allowed=sector_mask(image))
