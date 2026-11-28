"""U: normalised entropy averaged over a band 3 px either side of the predicted contour (LLD 3.2)."""

import math

import numpy as np
import pytest

from echowave_inference.quality import contour_band, contour_uncertainty, normalize_entropy


def square_mask(shape: tuple[int, int] = (64, 64), top: int = 20, left: int = 20, side: int = 20) -> np.ndarray:
    mask = np.zeros(shape, dtype=bool)
    mask[top : top + side, left : left + side] = True  # rows and columns 20 to 39
    return mask


def test_entropy_is_divided_by_log_k_and_kept_in_range() -> None:
    entropy = np.array([0.0, math.log(4) / 2, math.log(4), -1e-9, 1.5])
    np.testing.assert_allclose(normalize_entropy(entropy, 4), [0.0, 0.5, 1.0, 0.0, 1.0])
    assert normalize_entropy(np.array([math.log(2)]), 2)[0] == pytest.approx(1.0)


def test_band_reaches_three_pixels_either_side_of_the_contour() -> None:
    mask = square_mask()
    band = contour_band(mask)
    row = 30
    inside = [col for col in range(64) if band[row, col] and mask[row, col]]
    outside = [col for col in range(64) if band[row, col] and not mask[row, col]]
    assert inside == [20, 21, 22, 37, 38, 39]
    assert outside == [17, 18, 19, 40, 41, 42]
    assert not band[30, 30] and not band[0, 0]


def test_uncertainty_averages_the_band_only() -> None:
    mask = square_mask()
    entropy = np.full(mask.shape, math.log(4))  # normalised 1 everywhere ...
    entropy[contour_band(mask)] = 0.2 * math.log(4)  # ... except in the band
    assert contour_uncertainty(entropy, mask, 4) == pytest.approx(0.2)


def test_mask_without_a_contour_has_no_uncertainty() -> None:
    entropy = np.ones((32, 32))
    assert contour_uncertainty(entropy, np.zeros((32, 32), dtype=bool), 4) is None
    # A mask covering the whole frame has no contour: the image edge does not count.
    assert contour_uncertainty(entropy, np.ones((32, 32), dtype=bool), 4) is None
