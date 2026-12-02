"""The image-blind shape baseline and the patient-level statistics used by the evaluation scripts."""

import numpy as np
import pytest

from echowave_inference.evaluation import (bad_count, clopper_pearson, mean_with_interval, patient_bootstrap,
                                           shape_interpolation)


def disc(radius: int, centre: tuple[int, int] = (32, 32), shape: tuple[int, int] = (64, 64)) -> np.ndarray:
    rows, cols = np.ogrid[:shape[0], :shape[1]]
    return (rows - centre[0]) ** 2 + (cols - centre[1]) ** 2 <= radius ** 2


def test_the_ends_of_the_interpolation_are_the_two_masks() -> None:
    small, large = disc(8), disc(20)
    np.testing.assert_array_equal(shape_interpolation(small, large, 0.0), small)
    np.testing.assert_array_equal(shape_interpolation(small, large, 1.0), large)


def test_halfway_between_two_discs_is_the_disc_of_the_middle_radius() -> None:
    middle = shape_interpolation(disc(8), disc(20), 0.5)
    dice = 2 * (middle & disc(14)).sum() / (middle.sum() + disc(14).sum())
    assert dice > 0.97


def test_an_empty_end_does_not_break_the_interpolation() -> None:
    empty = np.zeros((64, 64), bool)
    assert not shape_interpolation(empty, empty, 0.5).any()
    assert shape_interpolation(disc(10), empty, 0.25).sum() <= disc(10).sum()


def test_a_fraction_outside_zero_to_one_is_refused() -> None:
    with pytest.raises(ValueError):
        shape_interpolation(disc(8), disc(20), 1.5)


def test_the_bootstrap_resamples_patients_not_frames() -> None:
    # One patient with many perfect frames, one with a few poor ones: the frame mean is high, but the interval is
    # wide because only two patients carry the evidence.
    values = {"a": [1.0] * 100, "b": [0.5] * 10}
    mean, low, high = patient_bootstrap(values)
    assert mean == pytest.approx(105 / 110)
    assert low == pytest.approx(0.5) and high == pytest.approx(1.0)


def test_identical_patients_give_a_zero_width_interval() -> None:
    assert patient_bootstrap({"a": [0.9, 0.9], "b": [0.9]}) == pytest.approx((0.9, 0.9, 0.9))
    assert mean_with_interval({"a": [0.9], "b": [0.9]}) == "0.900 (0.900-0.900)"


def test_bad_frames_are_counted_with_their_patients() -> None:
    assert bad_count({"a": [0.7, 0.75, 0.9], "b": [0.95], "c": [0.79]}) == "3 frames / 2 patients"
    assert bad_count({"a": [0.9]}) == "0 frames / 0 patients"


def test_clopper_pearson_matches_known_values() -> None:
    assert clopper_pearson(0, 0) is None
    low, high = clopper_pearson(27, 27)  # type: ignore[misc]
    assert high == 1.0 and low == pytest.approx(0.872, abs=0.001)
    low, high = clopper_pearson(0, 10)  # type: ignore[misc]
    assert low == 0.0 and high == pytest.approx(0.308, abs=0.001)
