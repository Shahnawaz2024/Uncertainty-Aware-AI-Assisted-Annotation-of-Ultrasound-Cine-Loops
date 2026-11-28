"""The service on a real CAMUS loop. Skipped when the dataset or the trained model is missing."""

import base64
from collections.abc import Iterator

import numpy as np
import pytest
from fastapi.testclient import TestClient

from echowave_inference.config import REPO_ROOT, Settings
from echowave_inference.app import create_app
from echowave_inference.images import encode_png
from service_helpers import HEADERS, KEY, decode_b64_png
from ultrasound import camus

ROOT = REPO_ROOT / "data" / "camus" / "database_nifti"
MODEL = REPO_ROOT / "models" / "camus_unet.pt"
PATIENT, VIEW = "patient0451", "4CH"  # a test-split patient, never seen in training

needs_data = pytest.mark.skipif(not (ROOT / PATIENT).is_dir(), reason="CAMUS data not present")
needs_model = pytest.mark.skipif(not MODEL.is_file(), reason="models/camus_unet.pt not present")


@pytest.fixture(scope="module")
def real_client() -> Iterator[TestClient]:
    """The service with the trained U-Net, loaded once for this file."""
    with TestClient(create_app(Settings(service_key=KEY, model_path=MODEL)), headers=HEADERS) as client:
        yield client


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = a.sum() + b.sum()
    return 1.0 if total == 0 else float(2 * np.logical_and(a, b).sum() / total)


@needs_data
def test_decode_gives_the_frames_the_model_was_trained_on(client: TestClient) -> None:
    path = ROOT / PATIENT / f"{PATIENT}_{VIEW}_half_sequence.nii.gz"
    response = client.post("/v1/decode", files={"file": (path.name, path.read_bytes(), "application/gzip")})
    assert response.status_code == 200, response.text
    decoded = np.stack([decode_b64_png(f["png"]) for f in response.json()["frames"]])
    expected, _ = camus.load_sequence(PATIENT, VIEW, ROOT)
    np.testing.assert_array_equal(decoded, expected)


@needs_data
@needs_model
@pytest.mark.parametrize(("structure", "label"), [("LVCavity", 1), ("Myocardium", 2), ("LeftAtrium", 3)])
def test_real_model_fills_in_a_camus_loop_between_its_ed_and_es_masks(real_client: TestClient, structure: str, label: int) -> None:
    frames, reference = camus.load_sequence(PATIENT, VIEW, ROOT)
    assert reference is not None
    end = len(frames) - 1
    anchors = [encode_png((reference[i] == label).astype(np.uint8) * 255) for i in (0, end)]
    params = f'{{"start": 0, "end": {end}, "target_structure": "{structure}", "model_id": "camus-unet", "trusted_indices": [0, {end}]}}'
    files = [("frames", (f"{i:06d}.png", encode_png(image), "image/png")) for i, image in enumerate(frames)]
    files += [("masks", (f"{i:06d}.png", data, "image/png")) for i, data in zip((0, end), anchors)]
    response = real_client.post("/v1/propagate", data={"params": params}, files=files)
    assert response.status_code == 200, response.text
    results = response.json()["frames"]
    assert len(results) == len(frames)
    assert base64.b64decode(results[0]["mask_png"]) == anchors[0]
    assert base64.b64decode(results[-1]["mask_png"]) == anchors[1]
    scores = []
    for result in results[1:-1]:
        mask = decode_b64_png(result["mask_png"])
        assert set(np.unique(mask).tolist()) <= {0, 255}
        # anchor tracking is the default (ECHOWAVE_TEMPORAL_PROPAGATION), so every frame between anchors has A
        assert result["agreement"] is not None and 0.0 <= result["agreement"] <= 1.0
        assert result["uncertainty"] is None or 0.0 <= result["uncertainty"] <= 1.0
        scores.append(dice(mask == 255, reference[result["index"]] == label))
    assert np.mean(scores) >= 0.80, f"{structure}: mean Dice {np.mean(scores):.3f}"
