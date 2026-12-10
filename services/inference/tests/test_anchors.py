"""The optimal anchor placement (echowave_inference.anchors); the same cases as AnchorAndPropagationTests in C#."""

import itertools

import numpy as np
import pytest

from echowave_inference.anchors import distances, dp_anchors, propose


def change(weights: list[float], total_motion: float) -> tuple[np.ndarray, np.ndarray]:
    w = np.asarray(weights, dtype=float)
    scores = w / w.sum() if w.sum() > 0 else np.zeros_like(w)
    return scores, scores * total_motion


def steady(frames: int) -> list[float]:
    return [0.0] + [1.0] * (frames - 1)


def test_little_motion_needs_two_anchors_in_the_middles_of_the_motion() -> None:
    assert propose(*change(steady(20), 1), budget=1.5) == [4, 14]


def test_more_motion_needs_more_anchors_up_to_20_percent_of_the_frames() -> None:
    scores, motion = change(steady(20), 10)
    d = distances(scores, motion)
    assert dp_anchors(d, 2)[0] == [4, 14]
    assert dp_anchors(d, 2)[1] == pytest.approx(1001 / 380, abs=1e-9)
    assert dp_anchors(d, 3)[0] == [2, 9, 16]
    assert dp_anchors(d, 3)[1] == pytest.approx(3003 / 1900, abs=1e-9)
    assert propose(scores, motion, budget=1.5) == [2, 7, 12, 17]
    assert len(propose(*change(steady(20), 30), budget=1.5)) == 4


def test_anchors_follow_the_motion() -> None:
    assert propose(*change([5.0 if f >= 15 else 0.0 for f in range(20)], 1), budget=1.5) == [15, 18]


def test_a_still_loop_gets_two_evenly_spread_anchors() -> None:
    assert propose(np.zeros(20), np.zeros(20), budget=1.5) == [4, 14]
    assert propose(np.zeros(10), np.zeros(10), budget=1.5) == [2, 7]


@pytest.mark.parametrize("seed,k", [(1, 2), (2, 2), (3, 3), (4, 3), (5, 4)])
def test_no_other_set_of_anchors_leaves_a_frame_closer_to_its_anchor(seed: int, k: int) -> None:
    rng = np.random.default_rng(seed)
    d = distances(*change([0.0] + list(rng.random(11)), 6))

    def cost(anchors: tuple[int, ...]) -> float:
        def gap(f: int) -> float:
            if f < anchors[0]:
                return d[anchors[0]] - d[f]
            if f > anchors[-1]:
                return d[f] - d[anchors[-1]]
            return min(d[f] - d[max(a for a in anchors if a < f)], d[min(a for a in anchors if a > f)] - d[f])

        return max((gap(f) for f in range(len(d)) if f not in anchors), default=0.0)

    best = min(cost(s) for s in itertools.combinations(range(len(d)), k))
    anchors, found = dp_anchors(d, k)
    assert found == pytest.approx(best, abs=1e-9)
    assert cost(tuple(anchors)) == pytest.approx(best, abs=1e-9)
    assert len(set(anchors)) == k
