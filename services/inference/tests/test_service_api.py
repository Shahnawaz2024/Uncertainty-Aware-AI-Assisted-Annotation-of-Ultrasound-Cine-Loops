"""The HTTP contract, with a stand-in engine: no model file or dataset needed."""

import base64
import threading
import time
from collections.abc import Callable
from pathlib import Path

import numpy as np
from numpy.typing import NDArray
import pytest
from fastapi.testclient import TestClient

from echowave_inference.app import create_app
from echowave_inference.config import Settings
from echowave_inference.engine import Segmentation
from echowave_inference.images import encode_png
from service_helpers import HEADERS, KEY, SHAPE, FakeEngine, decode_b64_png, disk_mask, frame, nifti_bytes, propagate_request

# --- service key and request id -------------------------------------------------------------


def test_missing_key_is_refused(client: TestClient) -> None:
    response = TestClient(client.app).get("/v1/health")  # a client that sends no key
    assert response.status_code == 401
    assert response.json()["code"] == "unauthorized"


@pytest.mark.parametrize("key", ["", "wrong-key-0123456789", KEY + "x"])
def test_wrong_key_is_refused(client: TestClient, key: str) -> None:
    response = client.get("/v1/health", headers={"X-Service-Key": key})
    assert response.status_code == 401
    assert set(response.json()) == {"code", "message", "details"}


def test_request_id_is_echoed_or_created(client: TestClient) -> None:
    assert client.get("/v1/health", headers={"X-Request-Id": "job-7-interval-2"}).headers["X-Request-Id"] == "job-7-interval-2"
    assert len(client.get("/v1/health").headers["X-Request-Id"]) == 32


def test_health_reports_model_version_device_and_readiness(client: TestClient) -> None:
    assert client.get("/v1/health").json() == {
        "model_id": "camus-unet",
        "model_version": "fake00000000",
        "device": "cpu",
        "ready": True,
        "busy": False,
    }


# --- propagate ------------------------------------------------------------------------------


def test_untrusted_frames_are_segmented_and_trusted_masks_come_back_unchanged(client: TestClient, engine: FakeEngine) -> None:
    data, files = propagate_request(3, 7)
    response = client.post("/v1/propagate", data=data, files=files)
    assert response.status_code == 200, response.text
    body = response.json()
    results = body["frames"]
    assert [r["index"] for r in results] == [3, 4, 5, 6, 7]
    assert [r["trusted"] for r in results] == [True, False, False, False, True]
    sent_masks = [content for field, (_, content, _) in files if field == "masks"]
    assert base64.b64decode(results[0]["mask_png"]) == sent_masks[0]
    assert base64.b64decode(results[-1]["mask_png"]) == sent_masks[1]
    for result in results[1:-1]:
        mask = decode_b64_png(result["mask_png"])
        assert mask.shape == SHAPE and mask.dtype == np.uint8
        assert set(np.unique(mask).tolist()) == {0, 255}
        assert result["area"] == np.count_nonzero(mask)
        assert (result["uncertainty"], result["agreement"]) == (0.25, None)
    assert (results[0]["uncertainty"], results[0]["agreement"]) == (None, None)
    assert (body["method"], body["model_version"], body["device"]) == ("independent", "fake00000000", "cpu")
    assert engine.labels == [1, 1, 1]


@pytest.mark.parametrize(("structure", "label"), [("LVCavity", 1), ("Myocardium", 2), ("LeftAtrium", 3)])
def test_target_structure_picks_the_camus_label(client: TestClient, engine: FakeEngine, structure: str, label: int) -> None:
    data, files = propagate_request(0, 2, structure=structure)
    assert client.post("/v1/propagate", data=data, files=files).status_code == 200
    assert engine.labels == [label]


def test_trusted_frames_inside_the_interval_are_not_segmented(client: TestClient, engine: FakeEngine) -> None:
    data, files = propagate_request(0, 4, trusted=[0, 2, 4])
    results = client.post("/v1/propagate", data=data, files=files).json()["frames"]
    assert [r["trusted"] for r in results] == [True, False, True, False, True]
    assert len(engine.labels) == 2


def test_temporal_propagation_uses_both_anchors() -> None:
    fixed_image = encode_png(frame(0))
    left = disk_mask()
    right = np.roll(left, 4, axis=1)
    anchor_pngs = [encode_png(left), encode_png(right)]
    expected_agreement = 2 * np.count_nonzero(left & right) / (np.count_nonzero(left) + np.count_nonzero(right))
    app = create_app(Settings(service_key=KEY, temporal_propagation=True), lambda _: FakeEngine())
    data, files = propagate_request(0, 2, frames=[fixed_image] * 3, masks=anchor_pngs)
    with TestClient(app, headers=HEADERS) as temporal_client:
        response = temporal_client.post("/v1/propagate", data=data, files=files)
    assert response.status_code == 200, response.text
    assert response.json()["method"] == "bidirectional-optical-flow-unet"
    start, middle, end = response.json()["frames"]
    assert base64.b64decode(start["mask_png"]) == anchor_pngs[0]
    assert base64.b64decode(end["mask_png"]) == anchor_pngs[1]
    assert middle["agreement"] == pytest.approx(expected_agreement)
    output = decode_b64_png(middle["mask_png"])
    assert np.all(output[(left & right) != 0] == 255)
    assert np.all(output[(left | right) == 0] == 0)


def test_frames_past_the_last_anchor_are_tracked_from_one_side() -> None:
    fixed_image = encode_png(frame(0))
    anchor = disk_mask(radius=8)
    app = create_app(Settings(service_key=KEY, temporal_propagation=True), lambda _: FakeEngine())
    data, files = propagate_request(0, 2, trusted=[0], frames=[fixed_image] * 3, masks=[encode_png(anchor)])
    with TestClient(app, headers=HEADERS) as temporal_client:
        response = temporal_client.post("/v1/propagate", data=data, files=files)
    assert response.status_code == 200, response.text
    body = response.json()
    assert body["method"] == "one-sided-optical-flow-unet"
    first, middle, last = body["frames"]
    assert first["trusted"] and not middle["trusted"] and not last["trusted"]
    # The frames do not move, so the track is the anchor; A compares it with the stand-in U-Net's rectangle.
    rectangle = np.zeros(SHAPE, bool)
    rectangle[SHAPE[0] // 4 : 3 * SHAPE[0] // 4, SHAPE[1] // 4 : 3 * SHAPE[1] // 4] = True
    tracked = anchor != 0
    expected = 2 * np.count_nonzero(tracked & rectangle) / (np.count_nonzero(tracked) + np.count_nonzero(rectangle))
    assert middle["agreement"] == pytest.approx(expected) and last["agreement"] == pytest.approx(expected)
    assert np.array_equal(decode_b64_png(last["mask_png"]) == 255, tracked)


def test_frames_before_the_first_anchor_are_tracked_from_one_side() -> None:
    app = create_app(Settings(service_key=KEY, temporal_propagation=True), lambda _: FakeEngine())
    data, files = propagate_request(0, 3, trusted=[3], frames=[encode_png(frame(0))] * 4, masks=[encode_png(disk_mask())])
    with TestClient(app, headers=HEADERS) as temporal_client:
        body = temporal_client.post("/v1/propagate", data=data, files=files).json()
    assert body["method"] == "one-sided-optical-flow-unet"
    assert [f["trusted"] for f in body["frames"]] == [False, False, False, True]
    assert all(f["agreement"] is not None for f in body["frames"][:3])


def test_other_model_is_refused(client: TestClient, engine: FakeEngine) -> None:
    data, files = propagate_request(0, 1, model_id="sam2")
    response = client.post("/v1/propagate", data=data, files=files)
    assert response.status_code == 409
    assert response.json()["code"] == "model_mismatch"
    assert engine.labels == []


def colour_png() -> bytes:
    return encode_png(np.zeros((*SHAPE, 3), np.uint8))


INVALID_REQUESTS: dict[str, Callable[[], tuple]] = {
    "start not before end": lambda: propagate_request(3, 3),
    "fewer frames than the interval": lambda: propagate_request(0, 5, frames=[encode_png(frame(i)) for i in range(4)]),
    "neither end trusted": lambda: propagate_request(0, 3, trusted=[1], masks=[encode_png(disk_mask())]),
    "trusted frame outside the interval": lambda: propagate_request(0, 3, trusted=[0, 3, 9]),
    "trusted frame listed twice": lambda: propagate_request(0, 3, trusted=[0, 3, 3]),
    "fewer masks than trusted frames": lambda: propagate_request(0, 3, masks=[encode_png(disk_mask())]),
    "mask of another size": lambda: propagate_request(0, 3, masks=[encode_png(disk_mask((10, 10), 3))] * 2),
    "mask with grey values": lambda: propagate_request(0, 3, masks=[encode_png(disk_mask() // 2)] * 2),
    "empty mask": lambda: propagate_request(0, 3, masks=[encode_png(np.zeros(SHAPE, np.uint8))] * 2),
    "frame that is not a PNG": lambda: propagate_request(0, 1, frames=[b"not a png", encode_png(frame(1))]),
    "colour frame": lambda: propagate_request(0, 1, frames=[colour_png(), encode_png(frame(1))]),
    "frames of different sizes": lambda: propagate_request(0, 1, frames=[encode_png(frame(0)), encode_png(frame(1, (40, 40)))]),
    "unknown structure": lambda: propagate_request(0, 1, structure="Aorta"),
}


@pytest.mark.parametrize("case", INVALID_REQUESTS)
def test_invalid_requests_are_rejected_with_a_reason(client: TestClient, engine: FakeEngine, case: str) -> None:
    data, files = INVALID_REQUESTS[case]()
    response = client.post("/v1/propagate", data=data, files=files)
    assert response.status_code == 422, response.text
    body = response.json()
    assert body["code"] == "invalid_request" and body["message"] and isinstance(body["details"], dict)
    assert engine.labels == []  # nothing was segmented


def test_missing_parts_are_listed(client: TestClient) -> None:
    response = client.post("/v1/propagate", files=[("frames", ("0.png", encode_png(frame(0)), "image/png"))])
    assert response.status_code == 422
    fields = {error["field"] for error in response.json()["details"]["errors"]}
    assert {"body.params", "body.masks"} <= fields


class SlowEngine(FakeEngine):
    """Counts how many frames are being segmented at the same moment."""

    def __init__(self) -> None:
        super().__init__()
        self.active = 0
        self.most_at_once = 0
        self.guard = threading.Lock()

    def segment(self, image: np.ndarray, label: int) -> Segmentation:
        with self.guard:
            self.active += 1
            self.most_at_once = max(self.most_at_once, self.active)
        time.sleep(0.05)
        with self.guard:
            self.active -= 1
        return super().segment(image, label)


def test_requests_run_one_at_a_time(tmp_path: Path) -> None:
    engine = SlowEngine()
    settings = Settings(service_key=KEY, model_path=tmp_path / "unused.pt")
    statuses: list[int] = []
    with TestClient(create_app(settings, engine_factory=lambda _: engine), headers=HEADERS) as client:

        def send() -> None:
            data, files = propagate_request(0, 3)
            statuses.append(client.post("/v1/propagate", data=data, files=files).status_code)

        threads = [threading.Thread(target=send) for _ in range(3)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
    assert statuses == [200, 200, 200]
    assert engine.most_at_once == 1
    assert len(engine.labels) == 6


# --- decode ---------------------------------------------------------------------------------


@pytest.mark.parametrize("compress", [True, False])
def test_decode_returns_the_frames_in_order(client: TestClient, compress: bool) -> None:
    frames = np.random.default_rng(0).integers(0, 256, size=(4, 30, 40), dtype=np.uint8)
    name = "loop.nii.gz" if compress else "loop.nii"
    response = client.post("/v1/decode", files={"file": (name, nifti_bytes(frames, compress), "application/octet-stream")})
    assert response.status_code == 200, response.text
    body = response.json()
    assert (body["frame_count"], body["width"], body["height"]) == (4, 40, 30)
    assert [f["index"] for f in body["frames"]] == [0, 1, 2, 3]
    np.testing.assert_array_equal(np.stack([decode_b64_png(f["png"]) for f in body["frames"]]), frames)


def test_decode_scales_other_intensity_ranges_to_8_bit(client: TestClient) -> None:
    frames = np.linspace(-1000, 3000, 2 * 8 * 8).reshape(2, 8, 8).astype(np.int16)
    body = client.post("/v1/decode", files={"file": ("ct.nii.gz", nifti_bytes(frames), "application/gzip")}).json()
    decoded = np.stack([decode_b64_png(f["png"]) for f in body["frames"]])
    assert (decoded.min(), decoded.max()) == (0, 255)


@pytest.mark.parametrize(
    ("content", "expected"),
    [
        (b"a text file renamed to .nii.gz", "could not be decoded"),
        (b"\x1f\x8b" + b"damaged gzip data", "could not be decoded"),
        (nifti_bytes(np.zeros((8, 8), np.uint8)), "only one frame"),
        (nifti_bytes(np.zeros((1, 8, 8), np.uint8)), "1 frame;"),
    ],
)
def test_decode_rejects_files_it_cannot_use(client: TestClient, content: bytes, expected: str) -> None:
    response = client.post("/v1/decode", files={"file": ("loop_07.nii.gz", content, "application/gzip")})
    assert response.status_code == 422
    body = response.json()
    assert body["code"] == "invalid_request"
    assert "loop_07.nii.gz" in body["message"] and expected in body["message"]
    assert "upload.nii" not in response.text  # the service's temporary file is never named


# --- progress -------------------------------------------------------------------------------


def test_progress_lists_the_finished_frames_of_a_request(client: TestClient) -> None:
    data, files = propagate_request(0, 4, trusted=[0, 2, 4])
    assert client.post("/v1/propagate", data=data, files=files, headers={"X-Request-Id": "job-1-interval-1"}).status_code == 200
    assert client.get("/v1/progress/job-1-interval-1").json() == {
        "request_id": "job-1-interval-1", "state": "finished", "start": 0, "end": 4, "frames_total": 2, "frames_done": [1, 3],
    }


def test_progress_of_an_unknown_request_is_404(client: TestClient) -> None:
    response = client.get("/v1/progress/never-sent")
    assert response.status_code == 404
    assert response.json()["code"] == "not_found"


class GatedEngine(FakeEngine):
    """Segments one frame, then waits for the test before each further frame."""

    def __init__(self) -> None:
        super().__init__()
        self.go = threading.Semaphore(0)

    def segment(self, image: NDArray[np.uint8], label: int) -> Segmentation:
        if self.labels:
            assert self.go.acquire(timeout=10)
        return super().segment(image, label)


def test_progress_is_readable_while_a_request_runs(tmp_path: Path) -> None:
    engine = GatedEngine()
    settings = Settings(service_key=KEY, model_path=tmp_path / "unused.pt", temporal_propagation=False)
    with TestClient(create_app(settings, engine_factory=lambda _: engine), headers=HEADERS) as client:
        data, files = propagate_request(0, 4)
        sender = threading.Thread(target=lambda: client.post("/v1/propagate", data=data, files=files, headers={"X-Request-Id": "running-1"}))
        sender.start()
        seen = None
        for _ in range(200):
            seen = client.get("/v1/progress/running-1").json()
            if seen.get("frames_done") == [1]:
                break
            time.sleep(0.02)
        assert seen is not None and seen["state"] == "running" and seen["frames_done"] == [1] and seen["frames_total"] == 3
        engine.go.release(2)
        sender.join(timeout=10)
        assert client.get("/v1/progress/running-1").json()["frames_done"] == [1, 2, 3]
