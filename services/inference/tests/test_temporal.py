"""Fusion of the two tracks keeps one region per structure, and A is measured before that cleanup."""

import numpy as np

from echowave_inference.temporal import directional_masks, fuse_masks, fuse_one_sided, largest_region, one_sided_masks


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


def test_frames_outside_the_trusted_frames_are_tracked_from_the_nearest_one() -> None:
    rng = np.random.default_rng(0)
    images = [rng.integers(0, 256, (40, 50), dtype=np.uint8) for _ in range(6)]
    anchor_2, anchor_4 = np.zeros((40, 50), np.uint8), np.zeros((40, 50), np.uint8)
    anchor_2[10:20, 10:20] = 255
    anchor_4[15:30, 20:35] = 255

    tracks = one_sided_masks(images, {2: anchor_2, 4: anchor_4})

    assert sorted(tracks) == [0, 1, 5]  # frame 3 lies between the trusted frames
    backward = directional_masks(images[2::-1], anchor_2)
    assert np.array_equal(tracks[1], backward[1]) and np.array_equal(tracks[0], backward[2])
    assert np.array_equal(tracks[5], directional_masks(images[4:], anchor_4)[1])


def test_one_sided_agreement_compares_the_track_with_the_segmentation() -> None:
    track = np.zeros((10, 10), bool)
    track[2:6, 2:6] = True
    track[8, 8] = True  # a leftover piece: dropped from the mask, but counted in A
    segmentation = np.zeros((10, 10), bool)
    segmentation[2:6, 2:4] = True

    mask, agreement = fuse_one_sided(track, segmentation)

    assert agreement == 2 * 8 / (17 + 8)
    assert mask.sum() == 16 and not mask[8, 8]
    lost, _ = fuse_one_sided(np.zeros((10, 10), bool), segmentation)
    assert np.array_equal(lost, segmentation)  # a lost track falls back to the U-Net mask
