"""Change scores for the anchor proposal (brief M7; FR-KF-01, FR-KF-03; LLD 3.2).

Each frame is shrunk to 128 x 128 and blurred (LLD 3.2), which removes most speckle. For frame i against frame i - 1:

- motion: the mean length of the Farneback optical flow, in pixels of the 128 x 128 frame;
- appearance: 1 - SSIM.

Values below a small noise floor count as 0. Each is then turned into a share of its total over the loop, and the
score is their equal-weight mean, so the scores add up to 1: each frame's share of the loop's change. Frame 0 has
nothing before it and scores 0, and a loop that does not change at all scores 0 everywhere. The API turns the scores
into proposed anchors (AnchorProposal.Propose).
"""

from collections.abc import Sequence
from dataclasses import dataclass

import cv2
import numpy as np
from numpy.typing import NDArray
from skimage.metrics import structural_similarity

SIZE = 128
BLUR_KERNEL, BLUR_SIGMA = (5, 5), 1.0
WEIGHTS = {"motion": 0.5, "appearance": 0.5}
# OpenCV's usual Farneback settings: a 3-level pyramid halving each time, 15 x 15 windows, 3 iterations per level.
FARNEBACK = {"pyr_scale": 0.5, "levels": 3, "winsize": 15, "iterations": 3, "poly_n": 5, "poly_sigma": 1.2, "flags": 0}
# Below these, a change is numerical noise: Farneback finds about 3e-5 px of flow between two identical frames, which
# the share would otherwise spread over a still loop as if it were real change.
MOTION_FLOOR = 0.01  # pixels of the 128 x 128 frame
APPEARANCE_FLOOR = 1e-4


@dataclass(frozen=True)
class ChangeScores:
    motion: NDArray[np.float64]
    """Mean optical-flow length from the previous frame (128 x 128 pixels); 0 for frame 0."""
    appearance: NDArray[np.float64]
    """1 - SSIM with the previous frame; 0 for frame 0."""
    score: NDArray[np.float64]
    """0.5 x motion share + 0.5 x appearance share; adds up to 1 over the loop (0 everywhere for a still loop)."""


def prepare(frame: NDArray[np.uint8]) -> NDArray[np.uint8]:
    """The frame at 128 x 128, blurred."""
    small = cv2.resize(frame, (SIZE, SIZE), interpolation=cv2.INTER_AREA)
    return np.asarray(cv2.GaussianBlur(small, BLUR_KERNEL, BLUR_SIGMA), dtype=np.uint8)


def motion(previous: NDArray[np.uint8], current: NDArray[np.uint8]) -> float:
    """Mean optical-flow length in pixels; 0 below the noise floor."""
    flow = cv2.calcOpticalFlowFarneback(previous, current, None, **FARNEBACK)  # pyright: ignore[reportCallIssue, reportArgumentType]
    value = float(np.linalg.norm(flow, axis=2).mean())
    return value if value >= MOTION_FLOOR else 0.0


def appearance(previous: NDArray[np.uint8], current: NDArray[np.uint8]) -> float:
    """1 - SSIM; 0 below the noise floor."""
    similarity = structural_similarity(previous, current, data_range=255)
    if not isinstance(similarity, float):
        raise TypeError("structural_similarity returned more than the score")
    value = 1.0 - similarity
    return value if value >= APPEARANCE_FLOOR else 0.0


def share(values: NDArray[np.float64]) -> NDArray[np.float64]:
    """Each value as a share of the total; all zeros when nothing changes."""
    total = float(values.sum())
    return values / total if total > 0 else np.zeros_like(values)


def change_scores(frames: Sequence[NDArray[np.uint8]]) -> ChangeScores:
    prepared = [prepare(frame) for frame in frames]
    moved = np.zeros(len(prepared))
    looked = np.zeros(len(prepared))
    for index in range(1, len(prepared)):
        moved[index] = motion(prepared[index - 1], prepared[index])
        looked[index] = appearance(prepared[index - 1], prepared[index])
    score = WEIGHTS["motion"] * share(moved) + WEIGHTS["appearance"] * share(looked)
    return ChangeScores(motion=moved, appearance=looked, score=score)
