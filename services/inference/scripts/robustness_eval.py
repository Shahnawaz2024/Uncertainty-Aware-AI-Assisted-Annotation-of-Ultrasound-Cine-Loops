"""Baselines and degraded-anchor robustness of anchor tracking on the CAMUS test patients (451-500).

    python services/inference/scripts/robustness_eval.py [--root ...] [--out outputs/robustness]

For every test half-sequence the ED and ES frames are the anchors and every frame between them is scored against its
reference mask. Nothing is chosen from these results (the weight and the threshold come from the validation patients,
DECISIONS 33), so they are reported on the test patients.

Methods with the reference anchors ("clean"):
  unet            the U-Net on each frame alone (MC-dropout mean, as in production)
  copy            the mask of the nearest anchor, copied unchanged
  forward         optical flow from the first anchor only (one-directional tracking)
  nearest_track   optical flow from both anchors, keeping the track that started nearer
  fused           the production method: both tracks, the U-Net where they disagree; R = A

Fused with degraded anchors, as a less exact annotator would draw them (the same frames and U-Net masks):
  erode3 / dilate3  anchors shrunk / grown by 3 px
  shift5            anchors moved 5 px in one random direction per loop and structure
  mixed             each of the two anchors independently shrunk or grown by 0-3 px and moved by up to 3 px

R = A (the agreement of the two tracks); a frame is flagged when R < 0.80. The Dice of each degraded anchor with the
reference says how strong the degradation was. Each patient is saved under patients/ when done; rerunning resumes.
Writes frames.csv and summary.md.
"""

import argparse
import csv
import math
import time
from pathlib import Path

import cv2
import numpy as np
from scipy.stats import beta

from ultrasound import camus

from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT
from echowave_inference.engine import STRUCTURE_LABELS, UNetEngine, resolve_device
from echowave_inference.temporal import bidirectional_masks, directional_masks, fuse_masks

THRESHOLD = 0.80
BAD_DICE = 0.80
BASELINES = ("unet", "copy", "forward", "nearest_track", "fused")
DEGRADED = ("erode3", "dilate3", "shift5", "mixed")
FIELDS = ["patient", "view", "frame", "structure", "method", "anchor_dice", "dice", "agreement"]


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def morph(mask: np.ndarray, radius: int) -> np.ndarray:
    """Grow (radius > 0) or shrink (radius < 0) a mask by |radius| pixels."""
    if radius == 0:
        return mask.copy()
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * abs(radius) + 1, 2 * abs(radius) + 1))
    operation = cv2.dilate if radius > 0 else cv2.erode
    return operation(mask.astype(np.uint8), kernel).astype(bool)


def shift(mask: np.ndarray, dx: int, dy: int) -> np.ndarray:
    """Move a mask by (dx, dy) pixels; what leaves the image is lost."""
    moved = np.zeros_like(mask)
    height, width = mask.shape
    moved[max(dy, 0):height + min(dy, 0), max(dx, 0):width + min(dx, 0)] = \
        mask[max(-dy, 0):height + min(-dy, 0), max(-dx, 0):width + min(-dx, 0)]
    return moved


def degrade(mask: np.ndarray, kind: str, rng: np.random.Generator) -> np.ndarray:
    if kind == "erode3":
        return morph(mask, -3)
    if kind == "dilate3":
        return morph(mask, 3)
    if kind == "shift5":
        angle = rng.uniform(0, 2 * math.pi)
        return shift(mask, round(5 * math.cos(angle)), round(5 * math.sin(angle)))
    if kind == "mixed":
        return shift(morph(mask, int(rng.integers(-3, 4))), int(rng.integers(-3, 4)), int(rng.integers(-3, 4)))
    raise ValueError(kind)


def score_loop(engine: UNetEngine, patient: str, view: str, root: Path) -> list[dict]:
    frames, reference = camus.load_sequence(patient, view, root)
    if reference is None:
        return []
    info = camus.read_info(patient, view, root)
    start, end = sorted((int(info["ED"]) - 1, int(info["ES"]) - 1))
    images = list(frames[start:end + 1])
    last = end - start
    unet = {index: engine.segment_all(frames[index], STRUCTURE_LABELS.values()) for index in range(start + 1, end)}
    rows = []
    for structure, label in STRUCTURE_LABELS.items():
        truth = {index: reference[index] == label for index in range(start, end + 1)}
        first, final = truth[start], truth[end]
        # One generator per loop and structure, so every run degrades the same anchors the same way.
        seed = int(patient[-4:]) * 100 + camus.VIEWS.index(view) * 10 + label
        anchor_sets = {"fused": (first, final, 1.0, 1.0)}
        for kind in DEGRADED:
            rng = np.random.default_rng([seed, DEGRADED.index(kind)])
            a, b = degrade(first, kind, rng), degrade(final, kind, rng)
            anchor_sets[kind] = (a, b, dice(a, first), dice(b, final))
        tracks = {name: bidirectional_masks(images, {0: a.astype(np.uint8), last: b.astype(np.uint8)})
                  for name, (a, b, _, _) in anchor_sets.items()}
        forward = directional_masks(images[:-1], first.astype(np.uint8))

        def add(index: int, method: str, mask: np.ndarray, agreement: float | None = None, anchor_dice: float = 1.0) -> None:
            rows.append({"patient": patient, "view": view, "frame": index, "structure": structure, "method": method,
                         "anchor_dice": round(anchor_dice, 6), "dice": round(dice(mask, truth[index]), 6),
                         "agreement": None if agreement is None else round(agreement, 6)})

        for index in range(start + 1, end):
            step = index - start
            segmentation = unet[index][label].mask
            fwd, bwd = tracks["fused"][step]
            add(index, "unet", segmentation)
            add(index, "copy", first if step <= last - step else final)
            add(index, "forward", forward[step])
            add(index, "nearest_track", fwd if step <= last - step else bwd)
            for name, (_, _, dice_a, dice_b) in anchor_sets.items():
                mask, agreement = fuse_masks(*tracks[name][step], segmentation)
                add(index, name, mask, agreement, (dice_a + dice_b) / 2)
    return rows


def read_rows(path: Path) -> list[dict]:
    with open(path, newline="") as file:
        return [{**row, "frame": int(row["frame"]), "anchor_dice": float(row["anchor_dice"]), "dice": float(row["dice"]),
                 "agreement": None if row["agreement"] == "" else float(row["agreement"])} for row in csv.DictReader(file)]


def write_rows(path: Path, rows: list[dict]) -> None:
    temporary = path.with_name(path.name + ".tmp")
    with open(temporary, "w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    temporary.replace(path)


def interval(caught: int, total: int) -> str:
    """Caught / total with the 95% Clopper-Pearson interval."""
    if total == 0:
        return "none bad"
    low = 0.0 if caught == 0 else float(beta.ppf(0.025, caught, total - caught + 1))
    high = 1.0 if caught == total else float(beta.ppf(0.975, caught + 1, total - caught))
    return f"{caught} / {total} (95% CI {100 * low:.0f}-{100 * high:.0f}%)"


def summary(rows: list[dict]) -> str:
    structures = list(STRUCTURE_LABELS)
    group = {(r["method"], r["structure"]): [] for r in rows}
    for r in rows:
        group[(r["method"], r["structure"])].append(r)
    names = {"unet": "U-Net alone", "copy": "Copy nearest anchor", "forward": "Optical flow, one direction",
             "nearest_track": "Optical flow, nearer of two tracks", "fused": "Fused (production)"}
    patients = len({r["patient"] for r in rows})
    lines = ["# Baselines and degraded anchors (CAMUS test patients)", "",
             f"{patients} test patients, both views; ED and ES are the anchors, every frame between them is scored. "
             "Nothing here was used to choose a setting.", "",
             "## Baselines with the reference anchors", "",
             "Mean Dice of the propagated frames (frames below Dice 0.80 in brackets).", "",
             "| Method | " + " | ".join(structures) + " |", "|---|" + "---|" * len(structures)]
    for method in BASELINES:
        cells = []
        for s in structures:
            values = [r["dice"] for r in group[(method, s)]]
            cells.append(f"{np.mean(values):.3f} ({sum(v < BAD_DICE for v in values)})")
        lines.append(f"| {names[method]} | " + " | ".join(cells) + " |")
    lines += ["", "## Fused with degraded anchors", "",
              "R = A, flagged when R < 0.80. Anchor Dice: the degraded anchors against the reference.", "",
              "| Anchors | Structure | Anchor Dice | Mean Dice | Below 0.80 | Flagged | Below 0.80 caught |",
              "|---|---|---|---|---|---|---|"]
    for method in ("fused", *DEGRADED):
        for s in structures:
            g = group[(method, s)]
            bad = [r for r in g if r["dice"] < BAD_DICE]
            flagged = [r for r in g if r["agreement"] is None or r["agreement"] < THRESHOLD]
            caught = sum(r["agreement"] is None or r["agreement"] < THRESHOLD for r in bad)
            label = "reference" if method == "fused" else method
            lines.append(f"| {label} | {s} | {np.mean([r['anchor_dice'] for r in g]):.3f} | {np.mean([r['dice'] for r in g]):.3f} "
                         f"| {len(bad)} | {len(flagged)} / {len(g)} ({100 * len(flagged) / len(g):.0f}%) | {interval(caught, len(bad))} |")
    return "\n".join(lines) + "\n"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "robustness")
    parser.add_argument("--mc-samples", type=int, default=10)
    parser.add_argument("--limit", type=int, help="only the first N test patients (a quick check)")
    args = parser.parse_args()

    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=args.mc_samples, seed=0)
    print(f"model {engine.model_version} on {engine.device}", flush=True)
    cache = args.out / "patients"
    cache.mkdir(parents=True, exist_ok=True)
    patients = camus.split_patients("test")[:args.limit]
    rows: list[dict] = []
    started = time.perf_counter()
    for number, patient in enumerate(patients, 1):
        saved = cache / f"{patient}.csv"
        if saved.exists():
            rows += read_rows(saved)
            print(f"test: {number}/{len(patients)} patients (saved earlier)", flush=True)
            continue
        patient_rows = [row for view in camus.VIEWS for row in score_loop(engine, patient, view, args.root)]
        write_rows(saved, patient_rows)
        rows += patient_rows
        print(f"test: {number}/{len(patients)} patients, {time.perf_counter() - started:.0f} s", flush=True)

    write_rows(args.out / "frames.csv", rows)
    text = summary(rows)
    (args.out / "summary.md").write_text(text, encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
