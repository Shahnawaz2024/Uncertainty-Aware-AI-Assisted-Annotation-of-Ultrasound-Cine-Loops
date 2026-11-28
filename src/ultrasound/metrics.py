"""Per-class Dice and IoU."""

import numpy as np

from ultrasound import FOREGROUND_CLASSES


def dice_iou(pred: np.ndarray, gt: np.ndarray, classes=FOREGROUND_CLASSES) -> dict[int, dict[str, float]]:
    """Dice and IoU for each class. A class absent from both maps scores 1.0."""
    scores = {}
    for cls in classes:
        p, g = pred == cls, gt == cls
        intersection = np.logical_and(p, g).sum()
        union = np.logical_or(p, g).sum()
        total = p.sum() + g.sum()
        scores[cls] = {
            "dice": float(2 * intersection / total) if total else 1.0,
            "iou": float(intersection / union) if union else 1.0,
        }
    return scores
