"""Fusion of the two tracks keeps one region per structure, and A is measured before that cleanup."""

import numpy as np

from echowave_inference.temporal import fuse_masks, largest_region


def square(top: int, left: int, size: int, shape: tuple[int, int] = (40, 40)) -> np.ndarray:
    mask = np.zeros(shape, bool)
    mask[top:top + size, left:left + size] = True
    return mask


def test_only_the_largest_region_is_kept() -> None:
    main, speck = square(5, 5, 12), square(30, 30, 2)
    np.testing.assert_array_equal(largest_region(main | speck), main)


def test_a_single_region_and_an_empty_mask_are_unchanged() -> None:
    main = square(5, 5, 12)
    assert largest_region(main) is main
    empty = np.zeros((40, 40), bool)
    assert largest_region(empty) is empty


def test_a_ring_keeps_its_hole() -> None:
    ring = square(5, 5, 20)
    ring[10:20, 10:20] = False  # a closed myocardium ring must not be filled
    np.testing.assert_array_equal(largest_region(ring | square(32, 32, 3)), ring)


def test_fusion_drops_a_leftover_piece_but_agreement_counts_the_tracks_as_they_are() -> None:
    main, speck = square(5, 5, 12), square(30, 30, 2)
    forward, backward = main | speck, main | speck  # both tracks carry the same stray piece
    mask, agreement = fuse_masks(forward, backward, np.zeros((40, 40), bool))
    np.testing.assert_array_equal(mask, main)
    assert agreement == 1.0


def test_when_a_track_is_lost_the_segmentation_is_cleaned_too() -> None:
    main, speck = square(5, 5, 12), square(30, 30, 2)
    mask, _ = fuse_masks(np.zeros((40, 40), bool), main, main | speck)
    np.testing.assert_array_equal(mask, main)
