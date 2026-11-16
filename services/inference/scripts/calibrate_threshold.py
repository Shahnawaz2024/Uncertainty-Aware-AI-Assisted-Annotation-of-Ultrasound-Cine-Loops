"""Calibrate the reliability threshold per structure with the CAMUS reference masks (LLD 3.2).

    python services/inference/scripts/calibrate_threshold.py

For every half-sequence, the ED and ES reference masks are the anchors and each frame between them is segmented
exactly as the inference service does it. Each propagated frame gets its true Dice and its score R. The U-Net has
no agreement A, so R = 1 - U whatever the weight w; an empty mask gets R = 0. For each structure, the threshold is
the lowest one that flags at least 90% of the frames whose true Dice is below 0.80 (NFR-AC-03), on the validation
patients (401-450). It is then checked once on the test patients (451-500). Reported per structure: the rank
correlation between R and Dice, the share of bad frames caught and the share of all frames sent to review.

Writes outputs/calibration/frames.csv (one row per frame and structure) and outputs/calibration/summary.md.
"""

import argparse
import csv
import math
import time
from pathlib import Path
from typing import cast

import numpy as np
from scipy.stats import spearmanr

from ultrasound import camus

from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT
from echowave_inference.engine import STRUCTURE_LABELS, UNetEngine, resolve_device

DEFAULT_ROOT = REPO_ROOT / "data" / "camus" / "database_nifti"
DEFAULT_OUT = REPO_ROOT / "outputs" / "calibration"
BAD_DICE = 0.80  # NFR-AC-03: a propagated frame below this Dice is a bad frame ...
CATCH = 0.90  # ... and at least 90% of bad frames must be flagged
START_THRESHOLD = 0.80


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def score_split(engine: UNetEngine, split: str, root: Path, limit: int | None = None) -> list[dict]:
    """One row per propagated frame and structure: true Dice, U and R."""
    rows = []
    patients = camus.split_patients(split)[:limit]
    started = time.perf_counter()
    for number, patient in enumerate(patients, 1):
        for view in camus.VIEWS:
            frames, reference = camus.load_sequence(patient, view, root)
            if reference is None:
                continue
            info = camus.read_info(patient, view, root)
            ed, es = int(info["ED"]) - 1, int(info["ES"]) - 1
            for index in range(min(ed, es) + 1, max(ed, es)):
                results = engine.segment_all(frames[index], STRUCTURE_LABELS.values())
                for structure, label in STRUCTURE_LABELS.items():
                    segmentation = results[label]
                    u = segmentation.uncertainty
                    if not segmentation.mask.any():
                        r: float | None = 0.0  # an empty mask always gets R = 0
                    else:
                        r = None if u is None else 1.0 - u  # no U and no A: no score, always flagged
                    rows.append({
                        "split": split, "patient": patient, "view": view, "frame": index, "structure": structure,
                        "dice": dice(segmentation.mask, reference[index] == label), "uncertainty": u, "score": r,
                    })
        print(f"{split}: {number}/{len(patients)} patients, {time.perf_counter() - started:.0f} s", flush=True)
    return rows


def flagged(row: dict, threshold: float) -> bool:
    return row["score"] is None or row["score"] < threshold


def calibrate(rows: list[dict]) -> float | None:
    """The lowest threshold (3 decimals) that flags at least 90% of the bad frames; None without bad frames."""
    bad = sorted(-math.inf if r["score"] is None else r["score"] for r in rows if r["dice"] < BAD_DICE)
    if not bad:
        return None
    kth = bad[math.ceil(CATCH * len(bad)) - 1]  # this many bad frames must score below the threshold
    return min(0.999, max(0.001, math.floor(kth * 1000) / 1000 + 0.001))


def describe(rows: list[dict], threshold: float | None) -> dict:
    scores = [-1.0 if r["score"] is None else r["score"] for r in rows]
    dices = [r["dice"] for r in rows]
    bad = [r for r in rows if r["dice"] < BAD_DICE]
    # scipy has no type hints; the first item of the result is the correlation.
    rho = float(cast(float, spearmanr(scores, dices)[0])) if len(set(scores)) > 1 else float("nan")
    result = {
        "frames": len(rows), "mean_dice": float(np.mean(dices)), "bad": len(bad), "rho": float(rho),
        "u_range": (min(r["uncertainty"] for r in rows if r["uncertainty"] is not None),
                    max(r["uncertainty"] for r in rows if r["uncertainty"] is not None)),
    }
    for name, t in (("start", START_THRESHOLD), ("calibrated", threshold)):
        if t is None:
            result[name] = None
            continue
        result[name] = {
            "threshold": t,
            "caught": (sum(flagged(r, t) for r in bad) / len(bad)) if bad else None,
            "reviewed": sum(flagged(r, t) for r in rows) / len(rows),
        }
    return result


def percent(value: float | None) -> str:
    return "-" if value is None else f"{100 * value:.0f}%"


def summary_table(title: str, results: dict[str, dict]) -> list[str]:
    lines = [f"### {title}", "",
             "| Structure | Frames | Mean Dice | Dice < 0.80 | U range | Spearman(R, Dice) "
             "| At 0.80: caught / reviewed | Threshold | Caught | Reviewed |",
             "|---|---|---|---|---|---|---|---|---|---|"]
    for structure, r in results.items():
        start, calibrated = r["start"], r["calibrated"]
        lines.append(
            f"| {structure} | {r['frames']} | {r['mean_dice']:.3f} | {r['bad']} ({percent(r['bad'] / r['frames'])}) "
            f"| {r['u_range'][0]:.3f}-{r['u_range'][1]:.3f} | {r['rho']:+.2f} "
            f"| {percent(start['caught'])} / {percent(start['reviewed'])} "
            f"| {'-' if calibrated is None else f'{calibrated['threshold']:.3f}'} "
            f"| {percent(None if calibrated is None else calibrated['caught'])} "
            f"| {percent(None if calibrated is None else calibrated['reviewed'])} |"
        )
    return [*lines, ""]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="CAMUS database_nifti folder")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT)
    parser.add_argument("--mc-samples", type=int, default=10)
    parser.add_argument("--skip-test", action="store_true", help="calibrate on validation only")
    parser.add_argument("--limit", type=int, help="use only the first N patients of each split (a quick check)")
    args = parser.parse_args()

    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=args.mc_samples, seed=0)
    print(f"model {engine.model_version} on {engine.device}", flush=True)
    rows = score_split(engine, "val", args.root, args.limit)
    if not args.skip_test:
        rows += score_split(engine, "test", args.root, args.limit)

    args.out.mkdir(parents=True, exist_ok=True)
    with open(args.out / "frames.csv", "w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)

    thresholds = {s: calibrate([r for r in rows if r["split"] == "val" and r["structure"] == s]) for s in STRUCTURE_LABELS}
    lines = [f"# Reliability threshold calibration (LLD 3.2), model {engine.model_version}", "",
             "R = 1 - U (U-Net: no agreement A, so the weight w has no effect). A frame is bad when its true Dice is "
             f"below {BAD_DICE:.2f}; the threshold is the lowest that flags at least {CATCH:.0%} of the bad validation frames.",
             ""]
    for split, title in (("val", "Validation patients 401-450 (calibration)"), ("test", "Test patients 451-500 (check)")):
        split_rows = [r for r in rows if r["split"] == split]
        if split_rows:
            results = {s: describe([r for r in split_rows if r["structure"] == s], thresholds[s]) for s in STRUCTURE_LABELS}
            lines += summary_table(title, results)
    (args.out / "summary.md").write_text("\n".join(lines))
    print("\n".join(lines))


if __name__ == "__main__":
    main()
