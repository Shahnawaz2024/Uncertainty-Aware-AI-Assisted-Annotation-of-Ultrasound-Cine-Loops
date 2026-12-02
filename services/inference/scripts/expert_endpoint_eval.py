"""Propagation scored against the expert masks only (CAMUS ED and ES).

    python services/inference/scripts/expert_endpoint_eval.py [--root ...] [--out outputs/expert_endpoints]

CAMUS's expert drew masks only at ED and ES. The masks of the frames in between (`*_half_sequence_gt`) are of
undocumented origin, and an image-blind interpolation between the ED and ES masks matches them better than any method
that looks at the images (DECISIONS, "The in-between reference masks"). So this script uses only the expert files
(`*_ED_gt`, `*_ES_gt`): one expert mask is the single anchor, the loop is propagated across the whole half cycle, and
the result on the far frame is compared with the other expert mask. Both directions (ED -> ES and ES -> ED).

Methods, for each structure:
  copy    the anchor mask unchanged (the score of doing nothing)
  track   dense optical flow from the anchor through every frame to the far end (temporal.directional_masks, as in
          production, but over the whole half cycle from one side)
  unet    the U-Net on the far frame alone (MC-dropout mean, as in production)

This is a harder test than production, where every untrusted frame lies between two trusted frames and is never
further than half a stretch from one of them; here the far frame is a whole half cycle away. Nothing is chosen from
these results. Reported per split (validation 401-450, test 451-500): mean Dice with a 95% interval from resampling
patients, and frames below Dice 0.80 with the number of patients they come from. Each patient is saved under
patients/ when done; rerunning resumes. Writes frames.csv, summary.json and summary.md.
"""

import argparse
import csv
import json
import time
from pathlib import Path

import numpy as np

from ultrasound import camus

from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT
from echowave_inference.engine import STRUCTURE_LABELS, UNetEngine, resolve_device
from echowave_inference.evaluation import bad_count, patient_bootstrap
from echowave_inference.temporal import directional_masks

METHODS = {"copy": "Copy the anchor", "track": "Optical flow from the anchor", "unet": "U-Net on the far frame"}
DIRECTIONS = {"ED->ES": ("ED", "ES"), "ES->ED": ("ES", "ED")}
SPLITS = {"val": "Validation patients 401-450", "test": "Test patients 451-500"}
BAD_DICE = 0.80
FIELDS = ["split", "patient", "view", "direction", "structure", "method", "frames_tracked", "dice"]


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def score_loop(engine: UNetEngine, split: str, patient: str, view: str, root: Path) -> list[dict]:
    frames, _ = camus.load_sequence(patient, view, root)
    info = camus.read_info(patient, view, root)
    expert = {phase: camus.load_frame(patient, view, phase, root)[1] for phase in camus.PHASES}
    index = {phase: int(info[phase]) - 1 for phase in camus.PHASES}
    unet = {phase: engine.segment_all(frames[index[phase]], STRUCTURE_LABELS.values()) for phase in camus.PHASES}
    rows = []
    for direction, (source, target) in DIRECTIONS.items():
        step = 1 if index[target] > index[source] else -1
        images = list(frames[index[source]:index[target] + step:step] if step > 0 else
                      frames[index[target]:index[source] + 1][::-1])
        for structure, label in STRUCTURE_LABELS.items():
            anchor, truth = expert[source] == label, expert[target] == label
            tracked = directional_masks(images, anchor.astype(np.uint8))[-1]
            for method, mask in (("copy", anchor), ("track", tracked), ("unet", unet[target][label].mask)):
                rows.append({"split": split, "patient": patient, "view": view, "direction": direction,
                             "structure": structure, "method": method, "frames_tracked": len(images) - 1,
                             "dice": round(dice(mask, truth), 6)})
    return rows


def read_rows(path: Path) -> list[dict]:
    with open(path, newline="") as file:
        return [{**row, "frames_tracked": int(row["frames_tracked"]), "dice": float(row["dice"])}
                for row in csv.DictReader(file)]


def write_rows(path: Path, rows: list[dict]) -> None:
    temporary = path.with_name(path.name + ".tmp")
    with open(temporary, "w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    temporary.replace(path)


def by_patient(rows: list[dict]) -> dict[str, list[float]]:
    values: dict[str, list[float]] = {}
    for row in rows:
        values.setdefault(row["patient"], []).append(row["dice"])
    return values


def summarize(rows: list[dict]) -> dict:
    """{split: {structure: {method: {mean, low, high, bad_frames, bad_patients, frames, patients}}}} over both directions."""
    result: dict = {}
    for split in SPLITS:
        split_rows = [r for r in rows if r["split"] == split]
        if not split_rows:
            continue
        result[split] = {}
        for structure in STRUCTURE_LABELS:
            result[split][structure] = {}
            for method in METHODS:
                values = by_patient([r for r in split_rows if r["structure"] == structure and r["method"] == method])
                mean, low, high = patient_bootstrap(values)
                result[split][structure][method] = {
                    "mean": round(mean, 4), "low": round(low, 4), "high": round(high, 4),
                    "frames": sum(map(len, values.values())), "patients": len(values),
                    "bad_frames": sum(v < BAD_DICE for vs in values.values() for v in vs),
                    "bad_patients": sum(any(v < BAD_DICE for v in vs) for vs in values.values()),
                }
    return result


def markdown(rows: list[dict], summary: dict) -> str:
    structures = list(STRUCTURE_LABELS)
    tracked = [r["frames_tracked"] for r in rows if r["method"] == "track"]
    lines = ["# Propagation against the expert masks (CAMUS ED and ES)", "",
             "One expert mask is the only anchor; the far end of the half cycle is compared with the other expert mask, "
             f"in both directions. Frames tracked per loop: {min(tracked)}-{max(tracked)} (median "
             f"{int(np.median(tracked))}). Cells: mean Dice (95% interval over patients); frames below Dice "
             f"{BAD_DICE:.2f} / patients they come from.", ""]
    for split, title in SPLITS.items():
        if split not in summary:
            continue
        lines += [f"## {title}", "", "| Method | " + " | ".join(structures) + " |", "|---|" + "---|" * len(structures)]
        for method, name in METHODS.items():
            cells = []
            for s in structures:
                values = by_patient([r for r in rows if r["split"] == split and r["structure"] == s and r["method"] == method])
                e = summary[split][s][method]
                cells.append(f"{e['mean']:.3f} ({e['low']:.3f}-{e['high']:.3f}); {bad_count(values, BAD_DICE)}")
            lines.append(f"| {name} | " + " | ".join(cells) + " |")
        lines.append("")
    return "\n".join(lines)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "expert_endpoints")
    parser.add_argument("--mc-samples", type=int, default=10)
    parser.add_argument("--limit", type=int, help="only the first N patients of each split (a quick check, not saved)")
    args = parser.parse_args()

    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=args.mc_samples, seed=0)
    print(f"model {engine.model_version} on {engine.device}", flush=True)
    cache = None if args.limit else args.out / "patients"
    if cache is not None:
        cache.mkdir(parents=True, exist_ok=True)
    rows: list[dict] = []
    started = time.perf_counter()
    for split in SPLITS:
        patients = camus.split_patients(split)[:args.limit]
        for number, patient in enumerate(patients, 1):
            saved = None if cache is None else cache / f"{split}_{patient}.csv"
            if saved is not None and saved.exists():
                rows += read_rows(saved)
                continue
            patient_rows = [row for view in camus.VIEWS for row in score_loop(engine, split, patient, view, args.root)]
            if saved is not None:
                write_rows(saved, patient_rows)
            rows += patient_rows
            print(f"{split}: {number}/{len(patients)} patients, {time.perf_counter() - started:.0f} s", flush=True)

    summary = summarize(rows)
    text = markdown(rows, summary)
    args.out.mkdir(parents=True, exist_ok=True)
    if cache is not None:
        write_rows(args.out / "frames.csv", rows)
        (args.out / "summary.json").write_text(json.dumps(
            {"model_version": engine.model_version, "bad_dice": BAD_DICE, "splits": summary}, indent=2), encoding="utf-8")
        (args.out / "summary.md").write_text(text, encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
