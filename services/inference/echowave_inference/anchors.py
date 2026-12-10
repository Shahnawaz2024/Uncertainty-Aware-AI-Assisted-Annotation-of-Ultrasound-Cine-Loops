"""The optimal anchor placement (DECISIONS 38): the same algorithm as AnchorProposal in the backend's domain.

A frame's distance from frame 0 is its change in motion pixels (128 x 128 frame): D[f] = sum of score[i] x the loop's
total motion for i <= f, plus a tiny equal step per frame so that still stretches still count frames. An anchor set's
cost is the largest distance from a frame to the anchor it is propagated from (one-sided before the first and after the
last anchor; between two anchors, the nearer). `dp_anchors` finds the k anchors with the smallest cost exactly, and
among those the smallest sum of distances; `propose` takes the fewest anchors whose cost is within the budget.
Used by scripts/anchor_dp_eval.py (which chose the budget) and backend/scripts/check_anchor_proposal.py.
"""

import numpy as np

MOTION_BUDGET = 2.4
"""AnchorProposal.MotionBudget: motion pixels of a 128 x 128 frame, chosen on CAMUS validation (2.395, rounded)."""
TOLERANCE = 1e-9


def distances(scores: np.ndarray, motion: np.ndarray) -> np.ndarray:
    """D[f]: the change from frame 0 to frame f in motion pixels, with the tiny floor (AnchorProposal.Distances)."""
    n = len(scores)
    total = float(motion.sum())
    step = np.asarray(scores, dtype=np.float64) * total
    step[0] = 0.0
    floor = 1e-3 * (float(step.sum()) / (n - 1) if step.sum() > 0 else 1.0)
    step[1:] += floor
    return np.cumsum(step)


def between(d: np.ndarray, a: int, b: int) -> float:
    """The largest distance from a frame strictly between a and b to the nearer of the two."""
    if b - a < 2:
        return 0.0
    middle = (d[a] + d[b]) / 2
    f = int(np.searchsorted(d[a + 1:b], middle)) + a + 1  # the first inner frame at or past the middle
    best = 0.0
    for g in (f - 1, f):
        if a < g < b:
            best = max(best, min(d[g] - d[a], d[b] - d[g]))
    return float(best)


def between_sum(d: np.ndarray, a: int, b: int) -> float:
    return float(sum(min(d[g] - d[a], d[b] - d[g]) for g in range(a + 1, b)))


def dp_anchors(d: np.ndarray, k: int) -> tuple[list[int], float]:
    """The k anchors with the smallest cost and, among those, the smallest sum of distances; and that cost."""
    n = len(d)
    k = min(k, n)
    inf = float("inf")
    left = [float(d[b] - d[0]) for b in range(n)]
    right = [float(d[n - 1] - d[b]) for b in range(n)]
    # Phase 1: the smallest cost. worst[j][b] = covering frames 0..b with j + 1 anchors, the last at b.
    worst = [[inf] * n for _ in range(k)]
    worst[0] = left[:]
    for j in range(1, k):
        for b in range(j, n):
            worst[j][b] = min((max(worst[j - 1][a], between(d, a, b)) for a in range(j - 1, b)), default=inf)
    cost = min(max(worst[k - 1][b], right[b]) for b in range(k - 1, n))
    cap = cost + TOLERANCE * max(1.0, cost)
    # Phase 2: the smallest sum of distances among the sets within that cost.
    total = [[inf] * n for _ in range(k)]
    back = [[-1] * n for _ in range(k)]
    for b in range(n):
        if left[b] <= cap:
            total[0][b] = float(sum(d[b] - d[g] for g in range(b)))
    for j in range(1, k):
        for b in range(j, n):
            for a in range(j - 1, b):
                if total[j - 1][a] < inf and between(d, a, b) <= cap:
                    value = total[j - 1][a] + between_sum(d, a, b)
                    if value < total[j][b] - TOLERANCE:
                        total[j][b], back[j][b] = value, a
    end, best = -1, inf
    for b in range(k - 1, n):
        if total[k - 1][b] < inf and right[b] <= cap:
            value = total[k - 1][b] + float(sum(d[g] - d[b] for g in range(b + 1, n)))
            if value < best - TOLERANCE:
                end, best = b, value
    anchors, b = [], end
    for j in range(k - 1, -1, -1):
        anchors.append(b)
        b = back[j][b]
    return sorted(anchors), float(cost)


def propose(scores: np.ndarray, motion: np.ndarray, budget: float = MOTION_BUDGET) -> list[int]:
    """AnchorProposal.Propose: the fewest anchors (2 to 20% of the frames) within the budget, or as good as the most get."""
    d = distances(scores, motion)
    most = max(2, len(d) // 5)
    target = max(budget, dp_anchors(d, most)[1])
    k = 2
    while k < most and dp_anchors(d, k)[1] > target + TOLERANCE * max(1.0, target):
        k += 1
    return dp_anchors(d, k)[0]
