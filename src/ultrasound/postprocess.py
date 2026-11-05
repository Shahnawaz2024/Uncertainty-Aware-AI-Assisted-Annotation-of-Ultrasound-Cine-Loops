"""Clean up predicted label maps using anatomical prior knowledge."""

import numpy as np
from scipy import ndimage

from ultrasound import FOREGROUND_CLASSES
from ultrasound.preprocessing import sector_mask


def keep_largest_component(mask: np.ndarray, classes=FOREGROUND_CLASSES) -> np.ndarray:
    """Each structure is a single connected region; drop smaller islands and fill holes."""
    cleaned = np.zeros_like(mask)
    for cls in classes:
        labels, count = ndimage.label(mask == cls)
        if count == 0:
            continue
        largest = np.argmax(np.bincount(labels.ravel())[1:]) + 1
        region = labels == largest
        if cls != 2:  # the myocardium is a ring, so its hole is the LV and must stay open
            region = ndimage.binary_fill_holes(region)
        cleaned[region & (cleaned == 0)] = cls
    return cleaned


def clean_prediction(mask: np.ndarray, image: np.ndarray) -> np.ndarray:
    """Remove predictions outside the ultrasound sector, then keep one region per class."""
    mask = np.where(sector_mask(image), mask, 0).astype(mask.dtype)
    return keep_largest_component(mask)
