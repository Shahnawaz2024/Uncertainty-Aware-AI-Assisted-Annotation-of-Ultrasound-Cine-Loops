"""The U-Net engine, run on CPU with a tiny random U-Net so no trained model is needed."""

import hashlib
import math
from pathlib import Path

import numpy as np
import pytest
import torch

import echowave_inference.engine as engine_module
from echowave_inference.engine import UNET_CLASSES, UNetEngine
from echowave_inference.quality import contour_band
from ultrasound.model import UNet

SHAPE = (64, 80)


@pytest.fixture
def checkpoint(tmp_path: Path) -> Path:
    torch.manual_seed(0)
    config = {"in_channels": 1, "num_classes": 4, "base": 4, "dropout": 0.1}
    path = tmp_path / "tiny_unet.pt"
    torch.save({"config": config, "state_dict": UNet(**config).state_dict()}, path)
    return path


def make_engine(path: Path, mc_samples: int = 3) -> UNetEngine:
    return UNetEngine(path, "camus-unet", torch.device("cpu"), mc_samples=mc_samples, seed=0)


def bright_frame() -> np.ndarray:
    """No black border, so the whole frame counts as the ultrasound sector."""
    return np.random.default_rng(1).integers(60, 200, size=SHAPE, dtype=np.uint8)


def disk_labels(label: int = 1, radius: int = 12) -> np.ndarray:
    rows, cols = np.ogrid[: SHAPE[0], : SHAPE[1]]
    labels = np.zeros(SHAPE, np.uint8)
    labels[(rows - SHAPE[0] // 2) ** 2 + (cols - SHAPE[1] // 2) ** 2 <= radius**2] = label
    return labels


def test_missing_model_file_says_how_to_fix_it(tmp_path: Path) -> None:
    with pytest.raises(FileNotFoundError, match="ECHOWAVE_MODEL_PATH"):
        make_engine(tmp_path / "missing.pt")


def test_version_is_the_file_hash_and_device_is_named(checkpoint: Path) -> None:
    engine = make_engine(checkpoint)
    assert engine.model_version == hashlib.sha256(checkpoint.read_bytes()).hexdigest()[:12]
    assert (engine.device, engine.model_id, engine.method) == ("cpu", "camus-unet", "independent")


def test_real_network_returns_a_frame_sized_mask(checkpoint: Path) -> None:
    segmentation = make_engine(checkpoint).segment(bright_frame(), 1)
    assert segmentation.mask.shape == SHAPE and segmentation.mask.dtype == bool
    if segmentation.mask.any():
        assert segmentation.uncertainty is not None and 0.0 <= segmentation.uncertainty <= 1.0
    else:
        assert segmentation.uncertainty is None


def test_mask_is_the_post_processed_label_and_u_uses_its_contour_band(checkpoint: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    labels = disk_labels()
    labels[0:3, 0:3] = 1  # a speck that post-processing removes
    expected = disk_labels() == 1
    entropy = np.full(SHAPE, math.log(UNET_CLASSES))  # normalised 1 off the band
    entropy[contour_band(expected)] = 0.3 * math.log(UNET_CLASSES)
    calls: list[int] = []

    def fake_predict(model, image, device, mc_samples=0):
        calls.append(mc_samples)
        return labels, (entropy if mc_samples else None)

    monkeypatch.setattr(engine_module, "predict", fake_predict)
    segmentation = make_engine(checkpoint, mc_samples=7).segment(bright_frame(), 1)
    np.testing.assert_array_equal(segmentation.mask, expected)
    assert segmentation.uncertainty == pytest.approx(0.3)
    assert calls == [0, 7]  # one plain pass for the mask, then the MC-dropout passes


def test_empty_mask_has_no_uncertainty_and_skips_mc_passes(checkpoint: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    calls: list[int] = []

    def fake_predict(model, image, device, mc_samples=0):
        calls.append(mc_samples)
        return disk_labels(label=1), None  # no myocardium anywhere

    monkeypatch.setattr(engine_module, "predict", fake_predict)
    segmentation = make_engine(checkpoint).segment(bright_frame(), 2)
    assert not segmentation.mask.any() and segmentation.uncertainty is None
    assert calls == [0]


def test_several_structures_share_one_set_of_passes(checkpoint: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    labels = disk_labels()
    labels[2:10, 2:10] = 3  # a small left atrium in a corner
    entropy = np.random.default_rng(2).uniform(0, math.log(UNET_CLASSES), SHAPE)
    calls: list[int] = []

    def fake_predict(model, image, device, mc_samples=0):
        calls.append(mc_samples)
        return labels, (entropy if mc_samples else None)

    monkeypatch.setattr(engine_module, "predict", fake_predict)
    engine = make_engine(checkpoint)
    together = engine.segment_all(bright_frame(), (1, 2, 3))
    assert calls == [0, 3]
    for label in (1, 2, 3):
        alone = engine.segment(bright_frame(), label)
        np.testing.assert_array_equal(together[label].mask, alone.mask)
        assert together[label].uncertainty == alone.uncertainty
    assert together[2].uncertainty is None and not together[2].mask.any()


def test_mc_dropout_uncertainty_is_repeatable(checkpoint: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    real_predict = engine_module.predict

    def predict_with_fixed_mask(model, image, device, mc_samples=0):
        return (disk_labels(), None) if mc_samples == 0 else real_predict(model, image, device, mc_samples=mc_samples)

    monkeypatch.setattr(engine_module, "predict", predict_with_fixed_mask)
    engine = make_engine(checkpoint)
    first = engine.segment(bright_frame(), 1).uncertainty
    second = engine.segment(bright_frame(), 1).uncertainty
    assert first is not None and 0.0 <= first <= 1.0
    assert first == second
