"""The optimal (dynamic programming) anchor placement against the current rule, on every CAMUS validation and test loop.

    python services/inference/scripts/anchor_dp_eval.py              # validation and test, all 200 loops
    python services/inference/scripts/anchor_dp_eval.py --limit 2    # a quick check on 2 patients per split

The current rule (DECISIONS 36, `change`) gives a loop k = ceil(frames / 10) anchors (2 to 20% of the frames) where its
change built up crosses 1/2k, 3/2k, ... . The DP rule (AnchorProposal.Optimal in the backend, `dp_anchors` here):

  distance   a frame's change from frame 0 in motion pixels: D[f] = sum of score[i] x the loop's total motion, i <= f
             (score = the frame's share of the loop's change, motion = mean optical-flow length at 128 x 128, both from
             /v1/change-scores), plus a tiny equal floor per frame so that still stretches still count frames
  cost       the largest distance from a frame to the anchor it is propagated from: D[first anchor] for the frames
             before it, D[last] - D[last anchor] for those after it, and between two anchors the distance to the nearer
  positions  for k anchors, the set with the smallest cost (exact, by dynamic programming); among those, the smallest
             sum of every frame's distance
  k          the fewest anchors (at least 2, at most 20% of the frames) whose cost is within a motion budget B, or, when
             even the most anchors cannot get there (one frame-to-frame jump is larger than B), the fewest that do as well
             as the most

Every DP set with k = 2 .. min(6, max) is propagated, so any budget can be read off afterwards. B is chosen on
validation (patients 401-450) and reported on test (451-500); the rule was fixed before any result existed: the budget
with the lowest effort (anchors + flagged frames per loop and structure) that leaves no more bad frames (Dice < 0.80)
unflagged than the current rule, mean Dice as the tie-break. Scoring is production's: R = A between anchors (stretch
rule of DECISIONS 34), and one-sided frames flagged by the Dice of their track and the U-Net mask (DECISIONS 36).

Each patient is saved under patients/ when done, so a rerun resumes. Writes summary.json and summary.md.
"""

import argparse
import json
import math
import statistics
import sys
import time
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import anchor_placement_eval as base  # noqa: E402  (Flows, propagate, describe and by_change are shared)

from ultrasound import camus  # noqa: E402

from echowave_inference.anchors import TOLERANCE, distances, dp_anchors  # noqa: E402  (the algorithm, also AnchorProposal in C#)
from echowave_inference.change import change_scores  # noqa: E402
from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT  # noqa: E402
from echowave_inference.engine import UNetEngine, resolve_device  # noqa: E402

MAX_K = 6
FIELDS = base.FIELDS + ["cost", "motion_total"]


def count(n: int) -> int:
    """AnchorProposal.Count: one anchor per 10 frames, 2 to 20% of the frames."""
    return min(max(math.ceil(n / 10), 2), max(2, n // 5))


def score_loop(engine: UNetEngine, split: str, patient: str, view: str, root: Path) -> list[dict]:
    frames, reference = camus.load_sequence(patient, view, root)
    assert reference is not None
    n = len(frames)
    flows = base.Flows(frames)
    passes = [engine.segment_all(frame, base.STRUCTURES.values()) for frame in frames]
    changes = change_scores(list(frames))
    d = distances(changes.score, changes.motion)
    placements: list[tuple[str, int, list[int], float | None]] = [("change", count(n), base.by_change(changes.score, count(n)), None)]
    for k in range(2, min(MAX_K, max(2, n // 5)) + 1):
        anchors, cost = dp_anchors(d, k)
        placements.append(("dp", k, anchors, cost))
    rows = []
    for structure, label in base.STRUCTURES.items():
        truth = reference == label
        unet = [p[label].mask for p in passes]
        entropy = [p[label].entropy for p in passes]
        for strategy, k, anchors, cost in placements:
            results = base.propagate(flows, anchors, truth, unet, entropy)
            for i, r in sorted(results.items()):
                rows.append({"split": split, "patient": patient, "view": view, "structure": structure,
                             "strategy": strategy, "k": k, "draw": 0, "anchors": " ".join(map(str, anchors)),
                             "frames": n, "frame": i, "side": r["side"], "dice": round(r["dice"], 5),
                             "agreement": None if r["agreement"] is None else round(r["agreement"], 5),
                             "uncertainty": None if r["uncertainty"] is None else round(r["uncertainty"], 5),
                             "r": None if r["r"] is None else round(r["r"], 5), "flagged": int(r["flagged"]),
                             "edge_agreement": None if r.get("edge_agreement") is None else round(r["edge_agreement"], 5),
                             "cost": None if cost is None else round(cost, 6), "motion_total": round(float(changes.motion.sum()), 6)})
    return rows


def read_rows(path: Path) -> list[dict]:
    """A saved patient, with the types score_loop wrote (base.read_rows would read cost and motion_total as integers)."""
    import csv
    words = ("split", "patient", "view", "structure", "strategy", "anchors", "side")
    reals = ("dice", "agreement", "uncertainty", "r", "edge_agreement", "cost", "motion_total")

    def value(key: str, text: str):
        if key in words:
            return text
        if text == "":
            return None
        return float(text) if key in reals else int(text)

    with path.open(newline="") as file:
        return [{k: value(k, v) for k, v in row.items()} for row in csv.DictReader(file)]


def write_rows(path: Path, rows: list[dict]) -> None:
    import csv
    import os
    temporary = path.with_suffix(".tmp")
    with temporary.open("w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    os.replace(temporary, path)


def budget_rows(rows: list[dict], budget: float) -> list[dict]:
    """The DP rows a budget picks: per loop, the fewest anchors whose cost is within it, or as small as the most tried give."""
    costs: dict[tuple, dict[int, float]] = {}
    for r in rows:
        if r["strategy"] == "dp":
            costs.setdefault((r["patient"], r["view"]), {})[r["k"]] = r["cost"]
    chosen = {}
    for loop, by_k in costs.items():
        target = max(budget, min(by_k.values()))
        chosen[loop] = next(k for k, c in sorted(by_k.items()) if c <= target + TOLERANCE * max(1.0, target))
    return [r for r in rows if r["strategy"] == "dp" and r["k"] == chosen[(r["patient"], r["view"])]]


def describe(rows: list[dict]) -> dict:
    d = base.describe(rows)
    loops = {(r["patient"], r["view"]): len(r["anchors"].split()) for r in rows}
    d["k_counts"] = {str(k): sum(1 for v in loops.values() if v == k) for k in sorted(set(loops.values()))}
    return d


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "anchor_dp")
    parser.add_argument("--limit", type=int, help="only the first N patients of each split (a quick check, not cached)")
    args = parser.parse_args()
    base.keep_awake()
    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=10, seed=0)
    cache = args.out / ("patients" if args.limit is None else "patients_check")
    cache.mkdir(parents=True, exist_ok=True)
    rows: list[dict] = []
    began = time.perf_counter()
    for split in ("val", "test"):
        patients = camus.split_patients(split)[:args.limit]
        for number, patient in enumerate(patients, 1):
            saved = cache / f"{split}_{patient}.csv"
            if saved.exists():
                rows += read_rows(saved)
                continue
            patient_rows = []
            for view in camus.VIEWS:
                patient_rows += score_loop(engine, split, patient, view, args.root)
            write_rows(saved, patient_rows)
            rows += patient_rows
            print(f"{split} {number}/{len(patients)} {patient} ({time.perf_counter() - began:.0f} s)", flush=True)

    split_rows = {s: [r for r in rows if r["split"] == s] for s in ("val", "test")}
    current = {s: describe([r for r in split_rows[s] if r["strategy"] == "change"]) for s in split_rows}
    grid = sorted({r["cost"] for r in split_rows["val"] if r["strategy"] == "dp"})
    candidates = []
    for budget in grid:
        d = describe(budget_rows(split_rows["val"], budget))
        if d["missed_alt"] <= current["val"]["missed_alt"]:
            candidates.append((d["effort_alt"], -d["dice"], budget))
    chosen = min(candidates)[2] if candidates else max(grid)
    fixed = {s: {} for s in split_rows}
    for s in split_rows:
        for k in range(2, MAX_K + 1):
            sel = [r for r in split_rows[s] if r["strategy"] == "dp" and r["k"] == k]
            if sel:
                fixed[s][k] = describe(sel)
    result = {"chosen_budget": chosen, "current": current,
              "dp_budget": {s: describe(budget_rows(split_rows[s], chosen)) for s in split_rows},
              "dp_same_k": {s: describe([r for r in split_rows[s] if r["strategy"] == "dp"
                                         and r["k"] == count(r["frames"])]) for s in split_rows},
              "dp_fixed_k": fixed,
              "budget_curve_val": [{"budget": b, **{key: describe(budget_rows(split_rows["val"], b))[key]
                                                    for key in ("effort_alt", "missed_alt", "dice", "anchors_per_loop")}}
                                   for b in grid[:: max(1, len(grid) // 25)]],
              "motion_total_median": statistics.median(r["motion_total"] for r in rows)}
    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / "summary.json").write_text(json.dumps(result, indent=1), encoding="utf-8")
    lines = ["# Optimal (DP) anchor placement against the current rule", "",
             f"Budget chosen on validation: **{chosen:.3f} motion pixels** (the loops' median total motion is "
             f"{result['motion_total_median']:.2f}). Effort = anchors + flagged frames per loop and structure; missed = "
             "Dice < 0.80 and not flagged; one-sided frames scored by track-vs-U-Net Dice (production).", "",
             "| Split | Rule | Anchors per loop | Effort per loop | Mean Dice (95% CI) | Bad (patients) | Missed | Loops by anchor count |",
             "|---|---|---|---|---|---|---|---|"]
    for s in ("val", "test"):
        for name, d in (("current (change, 1 per 10 frames)", current[s]), ("DP, same k as current", result["dp_same_k"][s]),
                        (f"DP, budget {chosen:.3f}", result["dp_budget"][s])):
            if d["loops"]:
                lines.append(f"| {s} | {name} | {d['anchors_per_loop']:.2f} | {d['effort_alt']:.2f} | {d['dice']:.3f} "
                             f"({d['dice_low']:.3f}-{d['dice_high']:.3f}) | {d['bad']} ({d['bad_patients']}) | "
                             f"{d['missed_alt']} | {d['k_counts']} |")
    lines += ["", "DP with a fixed number of anchors:", "", "| Split | k | Effort per loop | Mean Dice | Missed |", "|---|---|---|---|---|"]
    for s in ("val", "test"):
        for k, d in fixed[s].items():
            lines.append(f"| {s} | {k} | {d['effort_alt']:.2f} | {d['dice']:.3f} | {d['missed_alt']} |")
    (args.out / "summary.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
