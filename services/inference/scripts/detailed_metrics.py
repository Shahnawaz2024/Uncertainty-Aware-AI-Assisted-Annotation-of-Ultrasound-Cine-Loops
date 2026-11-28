"""Structure-wise and lesion-wise segmentation metrics on the CAMUS test patients (451-500).

    python services/inference/scripts/detailed_metrics.py [--root ...] [--out outputs/detailed_metrics]

Three sets of masks, each scored per structure (LV cavity, myocardium, left atrium) against the reference masks:
  endpoint          the U-Net, post-processed, on the 200 annotated ED/ES images (as outputs/metrics.csv)
  propagated        the production method on every frame between ED and ES: tracking from both reference anchors,
                    fused with the U-Net (the masks behind outputs/calibration_temporal)
  propagated_unet   the U-Net alone on those same frames (the earlier baseline)

Structure-wise (pixel) metrics of each image: Dice, IoU, sensitivity TP / (TP + FN) and specificity TN / (TN + FP),
reported as mean ± SD over the images. Specificity counts every background pixel of the frame, so it is close to 1
by construction.

Lesion-wise metrics treat each connected region (8-connectivity) of a structure as a lesion, as BraTS 2023 does. Each
reference region is matched with the predicted regions that touch it, and its Dice, IoU and sensitivity are computed
against their union; a reference region that nothing touches is missed and scores 0. Every predicted region that
touches no reference region is a false-positive lesion and adds a 0. Over the test set:
  lesion-wise Dice (IoU) = sum of the reference regions' Dice (IoU) / (reference regions + false-positive regions)
  lesion-wise sensitivity = mean share of each reference region's pixels covered; detection = regions touched / regions
Lesion-wise specificity is not defined (there are no negative lesions to count), so the pixel specificity is reported.

Each patient is saved under patients/ when done; rerunning the same command resumes. Writes frames.csv (one row per
image and structure, with the pixel and region counts), summary.json and summary.md.
"""

import argparse
import csv
import json
import time
from pathlib import Path

import cv2
import numpy as np

from ultrasound import camus
from ultrasound.inference import load_model, predict
from ultrasound.postprocess import clean_prediction

from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT
from echowave_inference.engine import STRUCTURE_LABELS, UNetEngine, resolve_device
from echowave_inference.temporal import bidirectional_masks, fuse_masks

KINDS = {"endpoint": "U-Net on annotated ED/ES images", "propagated": "Propagated frames, current method",
         "propagated_unet": "Propagated frames, U-Net alone (earlier baseline)"}
COUNTS = ["tp", "fp", "fn", "tn", "gt_lesions", "pred_lesions", "detected", "fp_lesions"]
SUMS = ["lesion_dice_sum", "lesion_iou_sum", "lesion_sens_sum"]
FIELDS = ["kind", "patient", "view", "frame", "structure", *COUNTS, *SUMS]


def score(pred: np.ndarray, truth: np.ndarray) -> dict:
    """Pixel counts and the lesion (connected-region) matching of one binary mask against its reference."""
    pred, truth = pred.astype(bool), truth.astype(bool)
    tp = int(np.logical_and(pred, truth).sum())
    fp, fn = int(pred.sum()) - tp, int(truth.sum()) - tp
    n_truth, truth_regions = cv2.connectedComponents(truth.astype(np.uint8), connectivity=8)
    n_pred, pred_regions = cv2.connectedComponents(pred.astype(np.uint8), connectivity=8)
    touched: set[int] = set()
    dice_sum = iou_sum = sens_sum = 0.0
    detected = 0
    for label in range(1, n_truth):
        region = truth_regions == label
        hits = np.unique(pred_regions[region])
        hits = hits[hits > 0]
        if hits.size == 0:
            continue  # missed: Dice, IoU and sensitivity 0
        touched.update(int(hit) for hit in hits)
        matched = np.isin(pred_regions, hits)
        overlap = int(np.logical_and(region, matched).sum())
        dice_sum += 2 * overlap / (int(region.sum()) + int(matched.sum()))
        iou_sum += overlap / int(np.logical_or(region, matched).sum())
        sens_sum += overlap / int(region.sum())
        detected += 1
    return {"tp": tp, "fp": fp, "fn": fn, "tn": pred.size - tp - fp - fn,
            "gt_lesions": n_truth - 1, "pred_lesions": n_pred - 1, "detected": detected,
            "fp_lesions": n_pred - 1 - len(touched),
            "lesion_dice_sum": round(dice_sum, 6), "lesion_iou_sum": round(iou_sum, 6), "lesion_sens_sum": round(sens_sum, 6)}


def score_patient(engine: UNetEngine, model, device, patient: str, root: Path) -> list[dict]:
    rows = []

    def add(kind: str, view: str, frame: int, structure: str, pred: np.ndarray, truth: np.ndarray) -> None:
        rows.append({"kind": kind, "patient": patient, "view": view, "frame": frame, "structure": structure,
                     **score(pred, truth)})

    for view in camus.VIEWS:
        info = camus.read_info(patient, view, root)
        for phase in camus.PHASES:  # the conventional test: the annotated ED and ES images
            image, truth = camus.load_frame(patient, view, phase, root)
            raw, _ = predict(model, image, device)
            cleaned = clean_prediction(raw, image)
            for structure, label in STRUCTURE_LABELS.items():
                add("endpoint", view, int(info[phase]) - 1, structure, cleaned == label, truth == label)

        frames, reference = camus.load_sequence(patient, view, root)
        if reference is None:
            continue
        start, end = sorted((int(info["ED"]) - 1, int(info["ES"]) - 1))
        images = list(frames[start:end + 1])
        tracks = {label: bidirectional_masks(images, {0: (reference[start] == label).astype(np.uint8),
                                                      end - start: (reference[end] == label).astype(np.uint8)})
                  for label in STRUCTURE_LABELS.values()}
        for index in range(start + 1, end):
            results = engine.segment_all(frames[index], STRUCTURE_LABELS.values())
            for structure, label in STRUCTURE_LABELS.items():
                truth = reference[index] == label
                fused, _ = fuse_masks(*tracks[label][index - start], results[label].mask)
                add("propagated", view, index, structure, fused, truth)
                add("propagated_unet", view, index, structure, results[label].mask, truth)
    return rows


def read_rows(path: Path) -> list[dict]:
    with open(path, newline="") as file:
        return [{**row, "frame": int(row["frame"]), **{key: int(row[key]) for key in COUNTS},
                 **{key: float(row[key]) for key in SUMS}} for row in csv.DictReader(file)]


def write_rows(path: Path, rows: list[dict]) -> None:
    temporary = path.with_name(path.name + ".tmp")
    with open(temporary, "w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    temporary.replace(path)


def mean_sd(values: list[float]) -> dict[str, float]:
    return {"mean": float(np.mean(values)), "sd": float(np.std(values))}


def summarise(rows: list[dict]) -> list[dict]:
    result = []
    for kind, name in KINDS.items():
        for structure in STRUCTURE_LABELS:
            group = [r for r in rows if r["kind"] == kind and r["structure"] == structure]
            if not group:
                continue
            dice = [2 * r["tp"] / (2 * r["tp"] + r["fp"] + r["fn"]) if r["tp"] + r["fp"] + r["fn"] else 1.0 for r in group]
            iou = [r["tp"] / (r["tp"] + r["fp"] + r["fn"]) if r["tp"] + r["fp"] + r["fn"] else 1.0 for r in group]
            sensitivity = [r["tp"] / (r["tp"] + r["fn"]) for r in group if r["tp"] + r["fn"]]
            specificity = [r["tn"] / (r["tn"] + r["fp"]) for r in group if r["tn"] + r["fp"]]
            regions = sum(r["gt_lesions"] for r in group)
            false_regions = sum(r["fp_lesions"] for r in group)
            result.append({
                "kind": kind, "set": name, "structure": structure, "images": len(group),
                "dice": mean_sd(dice), "iou": mean_sd(iou),
                "sensitivity": mean_sd(sensitivity), "specificity": mean_sd(specificity),
                "referenceRegions": regions, "falsePositiveRegions": false_regions,
                "imagesWithExtraRegions": sum(r["fp_lesions"] > 0 for r in group),
                "lesionDice": sum(r["lesion_dice_sum"] for r in group) / (regions + false_regions),
                "lesionIou": sum(r["lesion_iou_sum"] for r in group) / (regions + false_regions),
                "lesionSensitivity": sum(r["lesion_sens_sum"] for r in group) / regions,
                "detection": sum(r["detected"] for r in group) / regions,
            })
    return result


def markdown(metrics: list[dict], patients: int) -> str:
    def cell(value: dict) -> str:
        return f"{value['mean']:.3f} ± {value['sd']:.3f}"

    lines = [f"# Structure-wise and lesion-wise metrics ({patients} CAMUS test patients)", "",
             "Structure-wise: pixel metrics of each image, mean ± SD over images. Lesion-wise: each connected region is a "
             "lesion (BraTS 2023 matching); false-positive regions count as 0.", "",
             "| Set | Structure | Images | Dice | IoU | Sensitivity | Specificity | Lesion-wise Dice | Lesion-wise IoU "
             "| Lesion-wise sensitivity | Regions detected | False-positive regions |",
             "|---|---|---|---|---|---|---|---|---|---|---|---|"]
    for m in metrics:
        lines.append(f"| {m['set']} | {m['structure']} | {m['images']} | {cell(m['dice'])} | {cell(m['iou'])} "
                     f"| {cell(m['sensitivity'])} | {cell(m['specificity'])} | {m['lesionDice']:.3f} | {m['lesionIou']:.3f} "
                     f"| {m['lesionSensitivity']:.3f} | {100 * m['detection']:.1f}% | {m['falsePositiveRegions']} "
                     f"(in {m['imagesWithExtraRegions']} images) |")
    return "\n".join(lines) + "\n"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "detailed_metrics")
    parser.add_argument("--mc-samples", type=int, default=10)
    parser.add_argument("--limit", type=int, help="only the first N test patients (a quick check)")
    args = parser.parse_args()

    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=args.mc_samples, seed=0)
    model = load_model(args.model, engine.torch_device)
    model.eval()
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
        patient_rows = score_patient(engine, model, engine.torch_device, patient, args.root)
        write_rows(saved, patient_rows)
        rows += patient_rows
        print(f"test: {number}/{len(patients)} patients, {time.perf_counter() - started:.0f} s", flush=True)

    write_rows(args.out / "frames.csv", rows)
    metrics = summarise(rows)
    (args.out / "summary.json").write_text(json.dumps({"patients": len(patients), "model": engine.model_version,
                                                        "metrics": metrics}, indent=2), encoding="utf-8")
    text = markdown(metrics, len(patients))
    (args.out / "summary.md").write_text(text, encoding="utf-8")
    print(text)


if __name__ == "__main__":
    main()
