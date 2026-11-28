"""Tests for the CAMUS segmentation pipeline (metrics, post-processing, overlays, model, data)."""

import tempfile
import unittest
from pathlib import Path

import nibabel as nib
import numpy as np
import torch

from ultrasound import camus
from ultrasound.metrics import dice_iou
from ultrasound.model import UNet, segmentation_loss
from ultrasound.postprocess import clean_prediction, keep_largest_component
from ultrasound.preprocessing import resize_mask, sector_mask
from ultrasound.visualize import overlay


def fan_image(size: int = 64) -> np.ndarray:
    """A bright triangular 'sector' on black, like an ultrasound field of view."""
    image = np.zeros((size, size), dtype=np.uint8)
    for row in range(size):
        half = row // 2
        image[row, size // 2 - half : size // 2 + half + 1] = 120
    return image


class MetricsTests(unittest.TestCase):
    def test_perfect_prediction_scores_one(self) -> None:
        mask = np.array([[0, 1], [2, 3]])
        for scores in dice_iou(mask, mask).values():
            self.assertEqual(scores, {"dice": 1.0, "iou": 1.0})

    def test_half_overlap(self) -> None:
        gt = np.array([[1, 1, 0, 0]])
        pred = np.array([[1, 0, 0, 0]])
        scores = dice_iou(pred, gt, classes=(1,))[1]
        self.assertAlmostEqual(scores["dice"], 2 / 3)
        self.assertAlmostEqual(scores["iou"], 1 / 2)

    def test_class_missing_from_prediction_scores_zero(self) -> None:
        gt = np.array([[3, 3]])
        self.assertEqual(dice_iou(np.zeros_like(gt), gt, classes=(3,))[3], {"dice": 0.0, "iou": 0.0})


class PostprocessTests(unittest.TestCase):
    def test_keeps_only_largest_region_per_class(self) -> None:
        mask = np.zeros((20, 20), dtype=np.uint8)
        mask[2:10, 2:10] = 1
        mask[15, 15] = 1  # stray false positive
        cleaned = keep_largest_component(mask)
        self.assertEqual(cleaned[15, 15], 0)
        self.assertEqual((cleaned == 1).sum(), 64)

    def test_removes_predictions_outside_sector(self) -> None:
        image = fan_image()
        mask = np.zeros_like(image)
        mask[40:50, 28:36] = 1  # inside the fan
        mask[2:6, 0:4] = 3  # black corner, e.g. near a scale bar
        cleaned = clean_prediction(mask, image)
        self.assertTrue((cleaned[40:50, 28:36] == 1).all())
        self.assertFalse((cleaned == 3).any())

    def test_region_crossing_sector_edge_is_not_clipped(self) -> None:
        image = fan_image()
        mask = np.zeros_like(image)
        mask[40:50, 10:30] = 1  # mostly inside the fan, partly past its left edge
        cleaned = clean_prediction(mask, image)
        self.assertEqual((cleaned == 1).sum(), (mask == 1).sum())

    def test_sector_mask_excludes_black_corners(self) -> None:
        fov = sector_mask(fan_image())
        self.assertFalse(fov[0, 0])
        self.assertTrue(fov[50, 32])


class PreprocessingTests(unittest.TestCase):
    def test_resize_mask_keeps_valid_labels(self) -> None:
        mask = np.random.default_rng(0).integers(0, 4, size=(37, 53), dtype=np.uint8)
        resized = resize_mask(mask, (256, 256))
        self.assertEqual(resized.shape, (256, 256))
        self.assertTrue(set(np.unique(resized)) <= {0, 1, 2, 3})


class OverlayTests(unittest.TestCase):
    def test_background_pixels_unchanged(self) -> None:
        image = np.full((10, 10), 100, dtype=np.uint8)
        mask = np.zeros_like(image)
        mask[3:7, 3:7] = 1
        rgb = overlay(image, mask, alpha=0.3)
        self.assertTrue((rgb[0, 0] == 100).all())
        self.assertFalse((rgb[5, 5] == 100).all())

    def test_alpha_controls_blend(self) -> None:
        image = np.zeros((6, 6), dtype=np.uint8)
        mask = np.ones_like(image)
        light = overlay(image, mask, alpha=0.3, contour=False)[3, 3]
        strong = overlay(image, mask, alpha=0.6, contour=False)[3, 3]
        self.assertTrue((light <= strong).all())
        self.assertGreater(int(strong.sum()), int(light.sum()))


class ModelTests(unittest.TestCase):
    def test_output_shape_and_loss(self) -> None:
        model = UNet(base=8)
        x = torch.rand(2, 1, 64, 64)
        logits = model(x)
        self.assertEqual(tuple(logits.shape), (2, 4, 64, 64))
        loss = segmentation_loss(logits, torch.randint(0, 4, (2, 64, 64)))
        self.assertTrue(torch.isfinite(loss))


class NiftiReaderTests(unittest.TestCase):
    def test_read_nifti_returns_upright_frames_and_sequences(self) -> None:
        rng = np.random.default_rng(0)
        frame = rng.integers(0, 256, size=(5, 7), dtype=np.uint8)  # (H, W)
        sequence = rng.integers(0, 256, size=(3, 5, 7), dtype=np.uint8)  # (T, H, W)
        with tempfile.TemporaryDirectory() as tmp:
            for name, upright in (("frame.nii.gz", frame), ("sequence.nii.gz", sequence)):
                # NIfTI stores (width, height[, time]), as the CAMUS files do.
                stored = upright.T if upright.ndim == 2 else np.transpose(upright, (2, 1, 0))
                path = Path(tmp) / name
                nib.save(nib.Nifti1Image(stored, np.eye(4)), path)
                result = camus.read_nifti(path)
                self.assertEqual(result.dtype, np.uint8)
                np.testing.assert_array_equal(result, upright)


@unittest.skipUnless((camus.DEFAULT_ROOT / "patient0001").exists(), "CAMUS data not present")
class CamusDataTests(unittest.TestCase):
    def test_load_frame(self) -> None:
        image, mask = camus.load_frame("patient0001", "4CH", "ED")
        self.assertEqual(image.shape, mask.shape)
        self.assertEqual(set(np.unique(mask)), {0, 1, 2, 3})

    def test_load_sequence_matches_info(self) -> None:
        frames, masks = camus.load_sequence("patient0001", "4CH")
        info = camus.read_info("patient0001", "4CH")
        self.assertEqual(len(frames), int(info["NbFrame"]))
        self.assertIsNotNone(masks)
        assert masks is not None  # narrows the Optional type for the checker
        self.assertEqual(masks.shape, frames.shape)

    def test_splits_do_not_overlap(self) -> None:
        sets = [set(camus.split_patients(s)) for s in camus.SPLITS]
        self.assertEqual(sum(len(s) for s in sets), len(set.union(*sets)))


if __name__ == "__main__":
    unittest.main()
