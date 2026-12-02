"""Choose the reliability weight w and the bad-frame cutoff from the anchor-tracking calibration (LLD 3.2).

    python services/inference/scripts/choose_reliability.py [--frames outputs/calibration_temporal/frames.csv]

R = w (1 - U) + (1 - w) A, with R = 0 for an empty mask (U and A are read from frames.csv, written by
calibrate_threshold.py --temporal). For every candidate bad-frame cutoff (true Dice below 0.80, 0.85 or 0.90) and every
w from 0 to 1 in steps of 0.1, the threshold of each structure is the lowest that flags at least 90% of that structure's
bad validation frames. The backend has one weight for all structures, so w is chosen on the validation patients
(401-450) as the one that sends the fewest validation frames to review in total. Only then is each choice checked once
on the test patients (451-500). A structure with fewer than MIN_BAD bad validation frames gets no threshold, because a
90% catch rate over a handful of frames is noise.

Writes summary.md next to the frames file.
"""

import argparse
import csv
import math
from pathlib import Path
from typing import cast

from scipy.stats import spearmanr

from echowave_inference.config import REPO_ROOT

STRUCTURES = ("LVCavity", "Myocardium", "LeftAtrium")
CUTOFFS = (0.80, 0.85, 0.90)
WEIGHTS = tuple(round(0.1 * step, 1) for step in range(11))
CATCH = 0.90
MIN_BAD = 20
DEFAULT_THRESHOLD = 0.80


def read(path: Path) -> list[dict]:
    with open(path, newline="") as file:
        return [{"split": row["split"], "structure": row["structure"], "dice": float(row["dice"]),
                 "u": None if row["uncertainty"] == "" else float(row["uncertainty"]),
                 "a": None if row["agreement"] == "" else float(row["agreement"]),
                 # calibrate_threshold.py writes R = 0 for an empty mask, which has no contour and so no U. With
                 # w = 0 a non-empty mask whose tracks do not overlap also gets R = A = 0, but it has a U.
                 "empty": row["score"] != "" and float(row["score"]) == 0.0 and row["uncertainty"] == ""}
                for row in csv.DictReader(file)]


def score(row: dict, w: float) -> float:
    """R as the backend computes it (Reliability.Score), with weight w; -inf when no score is available (flagged)."""
    if row["empty"]:
        return 0.0
    u, a = row["u"], row["a"]
    if u is not None and a is not None:
        return w * (1 - u) + (1 - w) * a
    if u is not None:
        return 1 - u
    return -math.inf if a is None else a


def threshold(scores: list[float]) -> float:
    """The lowest threshold (3 decimals) below which at least 90% of these bad-frame scores fall."""
    kth = sorted(scores)[math.ceil(CATCH * len(scores)) - 1]
    return 0.001 if kth == -math.inf else min(0.999, max(0.001, math.floor(kth * 1000) / 1000 + 0.001))


def evaluate(rows: list[dict], cutoff: float, w: float) -> dict[str, dict]:
    result = {}
    for structure in STRUCTURES:
        val = [(score(r, w), r["dice"]) for r in rows if r["split"] == "val" and r["structure"] == structure]
        test = [(score(r, w), r["dice"]) for r in rows if r["split"] == "test" and r["structure"] == structure]
        bad_val = [s for s, d in val if d < cutoff]
        rho = float(cast(float, spearmanr([s for s, _ in val], [d for _, d in val])[0]))
        entry: dict = {"val_frames": len(val), "val_bad": len(bad_val), "rho": rho, "threshold": None,
                       "test_frames": len(test), "test_bad": sum(d < cutoff for _, d in test),
                       "test_flagged_default": sum(s < DEFAULT_THRESHOLD for s, _ in test)}
        if len(bad_val) >= MIN_BAD:
            t = threshold(bad_val)
            entry.update(threshold=t, val_flagged=sum(s < t for s, _ in val),
                         test_flagged=sum(s < t for s, _ in test),
                         test_caught=sum(s < t for s, d in test if d < cutoff))
        result[structure] = entry
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--frames", type=Path, default=REPO_ROOT / "outputs" / "calibration_temporal" / "frames.csv")
    args = parser.parse_args()
    rows = read(args.frames)

    lines = ["# Choice of reliability weight and bad-frame cutoff (anchor tracking)", "",
             f"From `{args.frames.name}`: {sum(r['split'] == 'val' for r in rows) // 3} validation and "
             f"{sum(r['split'] == 'test' for r in rows) // 3} test frames per structure. R = w(1 - U) + (1 - w)A. "
             f"Thresholds catch {CATCH:.0%} of the bad validation frames; w is the one with the fewest validation frames "
             f"flagged; structures with fewer than {MIN_BAD} bad validation frames get no threshold.", ""]

    lines += ["## Rank correlation of R with Dice on validation, by weight", "",
              "| w | " + " | ".join(STRUCTURES) + " |", "|---|" + "---|" * len(STRUCTURES)]
    for w in WEIGHTS:
        result = evaluate(rows, CUTOFFS[0], w)
        lines.append(f"| {w:.1f} | " + " | ".join(f"{result[s]['rho']:+.2f}" for s in STRUCTURES) + " |")
    lines.append("")

    for cutoff in CUTOFFS:
        by_weight = {w: evaluate(rows, cutoff, w) for w in WEIGHTS}
        usable = [w for w, result in by_weight.items() if any(result[s]["threshold"] is not None for s in STRUCTURES)]
        lines += [f"## Bad frame = Dice < {cutoff:.2f}", ""]
        if not usable:
            counts = ", ".join(f"{s} {by_weight[0.5][s]['val_bad']}" for s in STRUCTURES)
            lines += [f"Too few bad validation frames to calibrate ({counts}).", ""]
            continue
        best = min(usable, key=lambda w: sum(by_weight[w][s].get("val_flagged", 0) for s in STRUCTURES))
        result = by_weight[best]
        lines += [f"Chosen on validation: **w = {best:.1f}**.", "",
                  "| Structure | Bad val frames | Threshold | Val flagged | Test bad | Test caught | Test flagged | Test flagged at 0.80 |",
                  "|---|---|---|---|---|---|---|---|"]
        for s in STRUCTURES:
            e = result[s]
            if e["threshold"] is None:
                lines.append(f"| {s} | {e['val_bad']} | - (too few) | - | {e['test_bad']} | - | - | {e['test_flagged_default']} / {e['test_frames']} |")
            else:
                caught = f"{e['test_caught']} / {e['test_bad']}" if e["test_bad"] else "- (none bad)"
                lines.append(f"| {s} | {e['val_bad']} | {e['threshold']:.3f} | {e['val_flagged']} / {e['val_frames']} "
                             f"| {e['test_bad']} | {caught} | {e['test_flagged']} / {e['test_frames']} | {e['test_flagged_default']} / {e['test_frames']} |")
        lines.append("")

    out = args.frames.with_name("summary_choice.md")
    out.write_text("\n".join(lines), encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
