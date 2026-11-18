"""Change scores for the anchor proposal (POST /v1/change-scores; TC-EW-KF01). Synthetic loops only."""

import numpy as np
import pytest
from fastapi.testclient import TestClient

from echowave_inference.change import SIZE, appearance, change_scores, motion, prepare, share
from echowave_inference.images import encode_png

HEIGHT, WIDTH = 120, 160


def square_loop(positions: list[int], side: int = 30) -> list[np.ndarray]:
    """A bright square on a dark, softly textured background, its left edge at each given x position."""
    rows, columns = np.mgrid[0:HEIGHT, 0:WIDTH]
    background = (30 + 10 * np.sin(rows / 7.0) * np.cos(columns / 9.0)).astype(np.uint8)
    frames = []
    for x in positions:
        frame = background.copy()
        frame[45:45 + side, x:x + side] = 220
        frames.append(frame)
    return frames


def files(frames: list[np.ndarray]) -> list[tuple[str, tuple[str, bytes, str]]]:
    return [("frames", (f"{index:06d}.png", encode_png(frame), "image/png")) for index, frame in enumerate(frames)]


def test_frames_are_shrunk_to_128_square_and_blurred() -> None:
    frame = np.zeros((519, 630), np.uint8)
    frame[::2, ::2] = 255  # a checkerboard: blurring flattens it
    prepared = prepare(frame)
    assert prepared.shape == (SIZE, SIZE) and prepared.dtype == np.uint8
    assert prepared.std() < frame.std() / 4


def test_a_still_loop_scores_zero_everywhere() -> None:
    result = change_scores(square_loop([40] * 6))
    assert not result.motion.any() and not result.appearance.any() and not result.score.any()


def test_a_jump_carries_almost_all_of_the_change() -> None:
    result = change_scores(square_loop([20, 20, 20, 80, 80, 80]))
    assert int(np.argmax(result.motion)) == 3 and int(np.argmax(result.appearance)) == 3
    assert result.score[3] > 0.9


def test_scores_are_the_equal_weight_mean_of_the_two_shares_and_add_up_to_1() -> None:
    result = change_scores(square_loop([10, 14, 22, 34, 50, 70, 94]))
    assert result.score[0] == 0 and result.motion[0] == 0 and result.appearance[0] == 0
    assert (result.score >= 0).all()
    assert result.score.sum() == pytest.approx(1.0)
    expected = 0.5 * result.motion / result.motion.sum() + 0.5 * result.appearance / result.appearance.sum()
    np.testing.assert_allclose(result.score, expected)
    assert (np.diff(result.motion[1:]) > 0).all(), "the square speeds up, so motion grows frame by frame"


def test_motion_and_appearance_compare_consecutive_prepared_frames() -> None:
    frames = square_loop([20, 26])
    a, b = prepare(frames[0]), prepare(frames[1])
    result = change_scores(frames)
    assert result.motion[1] == pytest.approx(motion(a, b))
    assert result.appearance[1] == pytest.approx(appearance(a, b))
    assert appearance(a, a) == 0 and motion(a, a) == 0  # the noise floor


def test_share_of_nothing_is_nothing() -> None:
    assert not share(np.zeros(4)).any()
    np.testing.assert_allclose(share(np.array([0.0, 1.0, 3.0])), [0, 0.25, 0.75])


# --- POST /v1/change-scores -----------------------------------------------------------------------

def test_the_endpoint_returns_every_frame_with_its_scores(client: TestClient) -> None:
    frames = square_loop([20, 20, 20, 80, 80])
    response = client.post("/v1/change-scores", files=files(frames))
    assert response.status_code == 200, response.text
    body = response.json()
    assert (body["frame_count"], body["size"], body["weights"]) == (5, 128, {"motion": 0.5, "appearance": 0.5})
    assert [f["index"] for f in body["frames"]] == list(range(5))
    expected = change_scores(frames)
    assert [f["score"] for f in body["frames"]] == pytest.approx(list(expected.score))
    assert [f["motion"] for f in body["frames"]] == pytest.approx(list(expected.motion))


@pytest.mark.parametrize(
    ("make", "message"),
    [
        (lambda: files(square_loop([20])), "A cine loop has 2 to 300 frames; 1 were sent."),
        (lambda: files([np.zeros((10, 10), np.uint8), np.zeros((12, 10), np.uint8)]), "Frame 1 is 10x12, but frame 0 is 10x10."),
        (lambda: [("frames", ("a.png", b"not a png", "image/png")), ("frames", ("b.png", b"no", "image/png"))], "Frame 0 is not a PNG file."),
    ],
)
def test_the_endpoint_refuses_frames_it_cannot_score(client: TestClient, make, message: str) -> None:  # type: ignore[no-untyped-def]
    response = client.post("/v1/change-scores", files=make())
    assert response.status_code == 422
    assert response.json()["message"] == message
