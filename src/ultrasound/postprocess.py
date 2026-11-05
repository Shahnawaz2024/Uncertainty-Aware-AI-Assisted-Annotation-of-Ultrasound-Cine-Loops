"""Clean up predicted label maps using anatomical prior knowledge."""

import numpy as np
from scipy import ndimage

from ultrasound import FOREGROUND_CLASSES
from ultrasound.preprocessing import sector_mask


def keep_largest_component(mask: np.ndarray, classes=FOREGROUND_CLASSES, allowed: np.ndarray | None = None) -> np.ndarray:
    """Each structure is a single connected region; keep the largest one and fill its holes.

    With `allowed`, regions lying mostly outside it are discarded first, so a blob in an
    image corner can't win even if it happens to be large.
    """
    cleaned = np.zeros_like(mask)
    for cls in classes:
        labels, count = ndimage.label(mask == cls)
        if count == 0:
            continue
        sizes = np.bincount(labels.ravel())[1:]
        if allowed is not None:
            inside = np.bincount(labels.ravel(), weights=allowed.ravel())[1:]
            sizes = np.where(inside > sizes / 2, sizes, 0)
            if not sizes.any():
                continue
        region = labels == np.argmax(sizes) + 1
        if cls != 2:  # the myocardium is a ring, so its hole is the LV and must stay open
            region = ndimage.binary_fill_holes(region)
        cleaned[region & (cleaned == 0)] = cls
    return cleaned


def clean_prediction(mask: np.ndarray, image: np.ndarray) -> np.ndarray:
    """Keep one region per class, ignoring regions that sit mainly outside the ultrasound sector.

    Regions are not clipped at the sector edge: CAMUS annotators extend a structure past
    the edge of the fan when it is cut off, and clipping would remove those pixels.
    """
    return keep_largest_component(mask, allowed=sector_mask(image))
