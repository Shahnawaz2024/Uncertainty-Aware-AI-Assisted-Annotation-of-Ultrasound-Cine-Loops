"""Helpers shared by the evaluation scripts: an image-blind baseline and patient-level statistics.

Frames of one loop are strongly correlated, so a mean over frames with a frame-level interval overstates the evidence.
The intervals here resample patients, and counts of bad frames are reported with the number of patients they come from.
"""

from collections.abc import Mapping, Sequence

import cv2
import numpy as np
from numpy.typing import NDArray
from scipy.stats import beta

Mask = NDArray[np.bool_]


def signed_distance(mask: NDArray) -> NDArray[np.float32]:
    """Distance to the contour: negative inside the mask, positive outside."""
    inside = (np.asarray(mask) != 0).astype(np.uint8)
    if not inside.any():
        return np.full(inside.shape, np.inf, np.float32)
    if inside.all():
        return np.full(inside.shape, -np.inf, np.float32)
    outside = 1 - inside
    return (cv2.distanceTransform(outside, cv2.DIST_L2, 5) - cv2.distanceTransform(inside, cv2.DIST_L2, 5)).astype(np.float32)


def shape_interpolation(first: NDArray, last: NDArray, fraction: float) -> Mask:
    """The mask a fraction of the way from `first` to `last`, by blending their signed distances.

    It never looks at an image, so it shows how much of a score a method can earn without seeing the anatomy."""
    if not 0.0 <= fraction <= 1.0:
        raise ValueError(f"fraction must be in [0, 1], got {fraction}")
    a, b = signed_distance(first), signed_distance(last)
    if fraction == 0.0:
        return a < 0
    if fraction == 1.0:
        return b < 0
    with np.errstate(invalid="ignore"):  # inf - inf where both masks are empty or full
        blended = (1 - fraction) * a + fraction * b
    return np.nan_to_num(blended, nan=1.0) < 0


def patient_bootstrap(values: Mapping[str, Sequence[float]], samples: int = 2000, seed: int = 0) -> tuple[float, float, float]:
    """Mean over all frames and its 95% interval from resampling patients (each patient keeps all its frames)."""
    groups = [np.asarray(v, float) for v in values.values() if len(v)]
    if not groups:
        raise ValueError("no values")
    everything = np.concatenate(groups)
    sums = np.array([g.sum() for g in groups])
    counts = np.array([g.size for g in groups])
    rng = np.random.default_rng(seed)
    picks = rng.integers(0, len(groups), size=(samples, len(groups)))
    means = sums[picks].sum(axis=1) / counts[picks].sum(axis=1)
    return float(everything.mean()), float(np.percentile(means, 2.5)), float(np.percentile(means, 97.5))


def clopper_pearson(successes: int, total: int) -> tuple[float, float] | None:
    """95% exact interval of a proportion; None when there is nothing to count."""
    if total == 0:
        return None
    low = 0.0 if successes == 0 else float(beta.ppf(0.025, successes, total - successes + 1))
    high = 1.0 if successes == total else float(beta.ppf(0.975, successes + 1, total - successes))
    return low, high


def mean_with_interval(values: Mapping[str, Sequence[float]]) -> str:
    """'0.931 (0.927-0.935)': the mean with its patient-bootstrap interval."""
    mean, low, high = patient_bootstrap(values)
    return f"{mean:.3f} ({low:.3f}-{high:.3f})"


def bad_count(values: Mapping[str, Sequence[float]], cutoff: float = 0.80) -> str:
    """'7 frames / 1 patient': frames below the cutoff and how many patients they come from."""
    frames = sum(sum(v < cutoff for v in vs) for vs in values.values())
    patients = sum(any(v < cutoff for v in vs) for vs in values.values())
    return f"{frames} frame{'s' * (frames != 1)} / {patients} patient{'s' * (patients != 1)}"
