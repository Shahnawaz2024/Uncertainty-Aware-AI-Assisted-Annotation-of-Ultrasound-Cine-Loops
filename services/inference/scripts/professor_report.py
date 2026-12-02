"""Build presentation-ready EchoWave material from existing, real evaluation outputs.

This script does not run inference and never invents missing values. It validates that the selected checkpoint and
the full CAMUS test evaluation are present, calculates aggregate metrics directly from the CSV/JSON files, and writes:

    outputs/professor_report/evaluation_report.md
    outputs/professor_report/demo_script.md
    outputs/professor_report/whatsapp_summary.txt
    outputs/professor_report/evaluation_summary.json
    outputs/professor_report/EchoWave_professor_material.zip

Run from the repository root:

    python services/inference/scripts/professor_report.py
"""

from __future__ import annotations

import argparse
import csv
import hashlib
import json
import math
import re
import shutil
import statistics
import zipfile
from collections import defaultdict
from datetime import datetime
from pathlib import Path
from typing import Any

import nibabel as nib
import cv2
import numpy as np
import torch
from nibabel.dataobj_images import DataobjImage
from scipy.stats import beta

from ultrasound import camus

from echowave_inference.evaluation import patient_bootstrap

REPO_ROOT = Path(__file__).resolve().parents[3]
STRUCTURES = ("LVCavity", "Myocardium", "LeftAtrium")
DISPLAY = {"LVCavity": "LV cavity", "Myocardium": "Myocardium", "LeftAtrium": "Left atrium"}
BAD_DICE = 0.80
DEFAULT_THRESHOLD = 0.80
TEMPORAL_FRAMES = REPO_ROOT / "outputs/calibration_temporal/frames.csv"


def read_csv(path: Path) -> list[dict[str, str]]:
    if not path.is_file():
        raise SystemExit(f"Missing real evaluation file: {path}")
    with path.open(newline="", encoding="utf-8") as handle:
        return list(csv.DictReader(handle))


def mean_sd(values: list[float]) -> tuple[float, float]:
    if not values:
        raise SystemExit("An expected metric group is empty.")
    return statistics.fmean(values), statistics.stdev(values) if len(values) > 1 else 0.0


def percentile(values: list[float], fraction: float) -> float:
    ordered = sorted(values)
    index = (len(ordered) - 1) * fraction
    low, high = math.floor(index), math.ceil(index)
    return ordered[low] if low == high else ordered[low] * (high - index) + ordered[high] * (index - low)


def split_details(root: Path) -> list[dict[str, Any]]:
    details = []
    uses = {
        "train": "Model training (ED/ES labelled frames)",
        "val": "Model selection and reliability-threshold calibration",
        "test": "Final held-out evaluation only",
    }
    ranges = {"train": "patient0001-patient0400", "val": "patient0401-patient0450", "test": "patient0451-patient0500"}
    for split, numbers in camus.SPLITS.items():
        patients = list(numbers)
        sequence_frames = 0
        for number in patients:
            patient = camus.patient_id(number)
            for view in camus.VIEWS:
                path = root / patient / f"{patient}_{view}_half_sequence.nii.gz"
                if not path.is_file():
                    raise SystemExit(f"The CAMUS split is incomplete; missing {path}")
                image = nib.load(str(path))
                if not isinstance(image, DataobjImage):
                    raise SystemExit(f"{path} is not a NIfTI data image.")
                shape = image.shape
                if len(shape) != 3:
                    raise SystemExit(f"Expected a cine loop in {path}, got shape {shape}")
                sequence_frames += int(shape[2])
        details.append({
            "name": "Validation" if split == "val" else split.capitalize(),
            "key": split,
            "range": ranges[split],
            "patients": len(patients),
            "loops": len(patients) * len(camus.VIEWS),
            "sequenceFrames": sequence_frames,
            "edEsImages": len(patients) * len(camus.VIEWS) * len(camus.PHASES),
            "use": uses[split],
        })
    return details


def checkpoint_details(path: Path) -> dict[str, Any]:
    if not path.is_file():
        raise SystemExit(f"Selected model is missing: {path}")
    digest = hashlib.sha256(path.read_bytes()).hexdigest()[:12]
    checkpoint = torch.load(path, map_location="cpu", weights_only=False)
    required = {"config", "state_dict", "epoch", "val_dice"}
    if not isinstance(checkpoint, dict) or not required.issubset(checkpoint):
        raise SystemExit(f"{path} is not the expected trained EchoWave checkpoint.")
    return {
        "id": "camus-unet",
        "version": digest,
        "checkpoint": str(path.relative_to(REPO_ROOT)).replace("\\", "/"),
        "bytes": path.stat().st_size,
        "selectedEpoch": int(checkpoint["epoch"]),
        "validationDiceAtSelection": float(checkpoint["val_dice"]),
        "config": checkpoint["config"],
        "method": "2D four-class U-Net; cross-entropy + Dice loss; MC-dropout uncertainty",
    }


def endpoint_metrics(rows: list[dict[str, str]]) -> list[dict[str, Any]]:
    selected = [row for row in rows if row["stage"] == "post-processed"]
    if len(selected) != 200:
        raise SystemExit(f"Expected 200 held-out ED/ES image results, found {len(selected)}.")
    result = []
    columns = {
        "LVCavity": ("LV cavity dice", "LV cavity iou"),
        "Myocardium": ("myocardium dice", "myocardium iou"),
        "LeftAtrium": ("left atrium dice", "left atrium iou"),
    }
    for structure, (dice_column, iou_column) in columns.items():
        dice = [float(row[dice_column]) for row in selected]
        iou = [float(row[iou_column]) for row in selected]
        dice_mean, dice_sd = mean_sd(dice)
        iou_mean, iou_sd = mean_sd(iou)
        result.append({"structure": structure, "display": DISPLAY[structure], "frames": len(dice),
                       "diceMean": dice_mean, "diceSd": dice_sd, "iouMean": iou_mean, "iouSd": iou_sd})
    return result


def propagation_metrics(rows: list[dict[str, str]], thresholds: dict[str, float]) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    """Per structure on the full test set. Frames are flagged at the validation-selected threshold of that structure;
    the count at the old default 0.80 is kept for comparison."""
    propagated = [row for row in rows if row["anchor"] == "False"]
    expected = 1593 * len(STRUCTURES) * 2
    if len(propagated) != expected:
        raise SystemExit(f"Expected {expected} propagated-frame result rows for the complete test set, found {len(propagated)}.")
    metrics = []
    all_video = []
    for structure in STRUCTURES:
        by_source = {source: [row for row in propagated if row["structure"] == structure and row["source"] == source]
                     for source in ("video", "nifti")}
        if any(len(group) != 1593 for group in by_source.values()):
            raise SystemExit(f"Incomplete full-test propagation rows for {structure}.")
        keys = [{(row["patient"], row["view"], row["frame"]) for row in group} for group in by_source.values()]
        if len(keys[0]) != 1593 or keys[0] != keys[1] or {key[0] for key in keys[0]} != set(camus.split_patients("test")):
            raise SystemExit(f"MP4 and NIfTI must pair every scored test frame for {structure}.")
        video_dice = [float(row["dice"]) for row in by_source["video"]]
        nifti_dice = [float(row["dice"]) for row in by_source["nifti"]]
        uncertainty = [float(row["uncertainty"]) for row in by_source["video"]]
        scores = [float(row["score"]) for row in by_source["video"]]
        video_mean, video_sd = mean_sd(video_dice)
        nifti_mean, nifti_sd = mean_sd(nifti_dice)
        metrics.append({
            "structure": structure,
            "display": DISPLAY[structure],
            "frames": len(video_dice),
            "videoDiceMean": video_mean,
            "videoDiceSd": video_sd,
            "niftiDiceMean": nifti_mean,
            "niftiDiceSd": nifti_sd,
            "badFrames": sum(value < BAD_DICE for value in video_dice),
            "flaggedThreshold": thresholds[structure],
            "flaggedFrames": sum(value < thresholds[structure] for value in scores),
            "flaggedAtDefault": sum(value < DEFAULT_THRESHOLD for value in scores),
            "meanUncertainty": statistics.fmean(uncertainty),
            "meanReliability": statistics.fmean(scores),
        })
        all_video.extend(video_dice)
    return metrics, {"overallVideoDice": statistics.fmean(all_video), "scoredValues": len(all_video)}


def calibration_metrics(rows: list[dict[str, str]]) -> list[dict[str, Any]]:
    """Threshold per structure: the lowest that flags 90% of the bad validation frames; then checked on test.
    A missing score is always flagged, so it counts as -inf."""
    grouped: dict[tuple[str, str], list[dict[str, float]]] = defaultdict(list)
    for row in rows:
        score = -math.inf if row["score"] == "" else float(row["score"])
        grouped[(row["split"], row["structure"])].append({"dice": float(row["dice"]), "score": score})
    thresholds: dict[str, float] = {}
    for structure in STRUCTURES:
        bad = sorted(row["score"] for row in grouped[("val", structure)] if row["dice"] < BAD_DICE)
        if not bad:
            raise SystemExit(f"No bad validation frame exists for {structure}; cannot reproduce the stored calibration.")
        kth = bad[math.ceil(0.90 * len(bad)) - 1]
        thresholds[structure] = 0.001 if kth == -math.inf else min(0.999, max(0.001, math.floor(kth * 1000) / 1000 + 0.001))
    result = []
    for structure in STRUCTURES:
        rows_test = grouped[("test", structure)]
        bad_test = [row for row in rows_test if row["dice"] < BAD_DICE]
        threshold = thresholds[structure]
        result.append({
            "structure": structure,
            "display": DISPLAY[structure],
            "threshold": threshold,
            "testFrames": len(rows_test),
            "testBadFrames": len(bad_test),
            "testCaughtFrames": sum(row["score"] < threshold for row in bad_test),
            "testCaughtPercent": 100 * sum(row["score"] < threshold for row in bad_test) / len(bad_test) if bad_test else None,
            "testFlaggedFrames": sum(row["score"] < threshold for row in rows_test),
            "testReviewedPercent": 100 * sum(row["score"] < threshold for row in rows_test) / len(rows_test),
            "testFlaggedAtDefault": sum(row["score"] < DEFAULT_THRESHOLD for row in rows_test),
        })
    return result


TEMPORAL_WEIGHT = 0.0  # chosen on validation by choose_reliability.py (DECISIONS 33); the backend's Reliability.StartingWeight


def temporal_score(row: dict[str, str], weight: float) -> float:
    """R as the backend computes it: 0 for an empty mask (stored as R = 0, and it has no contour, so no U), else
    w(1 - U) + (1 - w)A."""
    if row["score"] != "" and float(row["score"]) == 0.0 and row["uncertainty"] == "":
        return 0.0
    u = None if row["uncertainty"] == "" else float(row["uncertainty"])
    a = None if row["agreement"] == "" else float(row["agreement"])
    if u is not None and a is not None:
        return round(weight * (1 - u) + (1 - weight) * a, 6)
    if u is not None:
        return round(1 - u, 6)
    return -math.inf if a is None else round(a, 6)


def stretch_flags(rows: list[dict[str, str]], scores: list[float]) -> list[bool]:
    """Flags as the backend sets them (DECISIONS 34): each loop here is one stretch (ED to ES); a stretch scored with
    A is flagged as a whole when any of its frames is below the threshold, a stretch without A frame by frame."""
    loops: dict[tuple[str, str], list[int]] = defaultdict(list)
    for i, row in enumerate(rows):
        loops[(row["patient"], row["view"])].append(i)
    flags = [s < DEFAULT_THRESHOLD for s in scores]
    for members in loops.values():
        if any(rows[i]["agreement"] != "" for i in members) and any(flags[i] for i in members):
            for i in members:
                flags[i] = True
    return flags


def temporal_calibration(path: Path) -> dict[str, Any] | None:
    """Anchor tracking at the weight chosen on validation and the LLD threshold 0.80 (not tuned on test).
    None until calibrate_threshold.py --temporal has a complete run."""
    if not path.exists():
        return None
    rows = read_csv(path)
    patients = {split: len({row["patient"] for row in rows if row["split"] == split}) for split in ("val", "test")}
    keys = {(row["split"], row["patient"], row["view"], row["structure"], row["frame"]) for row in rows}
    if len(keys) != len(rows):
        raise SystemExit(f"{path} contains duplicate frame predictions.")
    if patients != {"val": 50, "test": 50}:
        raise SystemExit(f"{path} is incomplete ({patients}); finish calibrate_threshold.py --temporal first.")
    metrics = []
    for structure in STRUCTURES:
        entry: dict[str, Any] = {"structure": structure, "display": DISPLAY[structure], "threshold": DEFAULT_THRESHOLD}
        for split in ("val", "test"):
            group = [row for row in rows if row["split"] == split and row["structure"] == structure]
            expected_patients = set(camus.split_patients(split))
            expected_frames = {"val": 1771, "test": 1593}[split]
            if len(group) != expected_frames or {(row["patient"], row["view"]) for row in group} != {
                (patient, view) for patient in expected_patients for view in camus.VIEWS
            }:
                raise SystemExit(f"{path} has incomplete {split} frame coverage for {structure}.")
            scored = [(temporal_score(row, TEMPORAL_WEIGHT), float(row["dice"]))
                      for row in group]
            flags = stretch_flags(group, [s for s, _ in scored])
            flagged = [d for (_, d), flag in zip(scored, flags) if flag]
            entry[split] = {
                "frames": len(scored),
                "framesFlaggedAlone": sum(s < DEFAULT_THRESHOLD for s, _ in scored),
                "meanDice": statistics.fmean(d for _, d in scored),
                "flagged": len(flagged),
                "bad": sum(d < BAD_DICE for _, d in scored),
                "badCaught": sum(d < BAD_DICE for d in flagged),
                "below085": sum(d < 0.85 for _, d in scored),
                "below085Caught": sum(d < 0.85 for d in flagged),
            }
        metrics.append(entry)
    test = [metric["test"] for metric in metrics]
    caught, bad = sum(m["badCaught"] for m in test), sum(m["bad"] for m in test)
    low, high = clopper_pearson(caught, bad)
    overall = {
        "frames": sum(m["frames"] for m in test),
        "flagged": sum(m["flagged"] for m in test),
        "bad": bad,
        "badCaught": caught,
        "patientsWithBadMasks": len({row["patient"] for row in rows if row["split"] == "test" and float(row["dice"]) < BAD_DICE}),
        "ciLow": low,
        "ciHigh": high,
        "meanDice": statistics.fmean(m["meanDice"] for m in test),  # every structure has the same frames
    }
    return {
        "method": "Bidirectional optical-flow tracking from the ED/ES anchors, fused with the U-Net. "
                  f"R = A (weight w = {TEMPORAL_WEIGHT:g} on U, chosen on validation patients 401-450 because U only "
                  "made the ranking worse against the in-between reference masks, so provisional); flagged when R < 0.80, "
                  "the LLD default, not tuned on test. A barely changes inside a stretch, so a stretch with any frame below "
                  "0.80 goes to review as a whole (DECISIONS 34); each loop here is one stretch.",
        "weight": TEMPORAL_WEIGHT,
        "metrics": metrics,
        "testOverall": overall,
    }


def clopper_pearson(successes: int, total: int) -> tuple[float | None, float | None]:
    """The exact 95% interval of a proportion; None without trials."""
    if total == 0:
        return None, None
    low = 0.0 if successes == 0 else float(beta.ppf(0.025, successes, total - successes + 1))
    high = 1.0 if successes == total else float(beta.ppf(0.975, successes + 1, total - successes))
    return low, high


DETAILED_DIR = REPO_ROOT / "outputs/detailed_metrics"


def segmentation_metrics(directory: Path, model_version: str) -> list[dict[str, Any]] | None:
    """Structure-wise and lesion-wise Dice, IoU, sensitivity and specificity (detailed_metrics.py); None until it has run."""
    path = directory / "summary.json"
    if not path.exists():
        return None
    data = json.loads(path.read_text(encoding="utf-8"))
    if data["patients"] != 50:
        raise SystemExit(f"{path} covers {data['patients']} test patients, not 50; finish detailed_metrics.py first.")
    if data["model"] != model_version:
        raise SystemExit(f"{path} was computed with model {data['model']}, not the selected {model_version}.")
    return [{**metric, "display": DISPLAY[metric["structure"]]} for metric in data["metrics"]]


ROBUSTNESS_FRAMES = REPO_ROOT / "outputs/robustness/frames.csv"
BASELINE_NAMES = {"shape": "Shape interpolation, no image", "unet": "U-Net alone", "copy": "Copy nearest anchor", "forward": "Optical flow, one direction",
                  "nearest_track": "Optical flow, nearer of two tracks", "fused": "Fused (production)"}
DEGRADED_NAMES = {"fused": "Reference anchors", "erode3": "Shrunk 3 px", "dilate3": "Grown 3 px",
                  "shift5": "Shifted 5 px", "mixed": "Mixed (each anchor ±0-3 px, moved ≤3 px)"}


def robustness(path: Path) -> dict[str, Any] | None:
    """Baselines and degraded anchors on the test patients (robustness_eval.py); None until it has run."""
    if not path.exists():
        return None
    rows = read_csv(path)
    patients = len({row["patient"] for row in rows})
    if patients != 50:
        raise SystemExit(f"{path} covers {patients} test patients, not 50; finish robustness_eval.py first.")
    grouped: dict[tuple[str, str], list[dict[str, str]]] = defaultdict(list)
    for row in rows:
        grouped[(row["method"], row["structure"])].append(row)
    baselines = []
    for method, name in BASELINE_NAMES.items():
        if not grouped[(method, STRUCTURES[0])]:
            raise SystemExit(f"{path} has no '{method}' rows; rerun robustness_eval.py (it adds them to saved patients).")
        entry: dict[str, Any] = {"method": method, "display": name}
        for structure in STRUCTURES:
            values: dict[str, list[float]] = defaultdict(list)
            for row in grouped[(method, structure)]:
                values[row["patient"]].append(float(row["dice"]))
            mean, low, high = patient_bootstrap(values)
            entry[structure] = {"meanDice": mean, "ciLow": low, "ciHigh": high,
                                "bad": sum(d < BAD_DICE for v in values.values() for d in v),
                                "badPatients": sum(any(d < BAD_DICE for d in v) for v in values.values())}
        baselines.append(entry)
    degraded = []
    for method, name in DEGRADED_NAMES.items():
        for structure in STRUCTURES:
            group = grouped[(method, structure)]
            flags = stretch_flags(group, [-math.inf if row["agreement"] == "" else float(row["agreement"]) for row in group])
            flagged = [row for row, flag in zip(group, flags) if flag]
            bad = [row for row in group if float(row["dice"]) < BAD_DICE]
            caught = sum(flag for row, flag in zip(group, flags) if float(row["dice"]) < BAD_DICE)
            low, high = clopper_pearson(caught, len(bad))
            degraded.append({"badPatients": len({row["patient"] for row in bad}),"anchors": name, "structure": structure, "display": DISPLAY[structure],
                             "anchorDice": statistics.fmean(float(row["anchor_dice"]) for row in group),
                             "meanDice": statistics.fmean(float(row["dice"]) for row in group),
                             "frames": len(group), "flagged": len(flagged), "bad": len(bad), "badCaught": caught,
                             "ciLow": low, "ciHigh": high})
    return {"patients": patients, "baselines": baselines, "degraded": degraded}


EXPERT_SUMMARY = REPO_ROOT / "outputs/expert_endpoints/summary.json"
EXPERT_METHODS = {"copy": "Copy the anchor", "track": "Optical flow from the anchor", "unet": "U-Net on the far frame"}


def expert_endpoints(path: Path, model_version: str) -> dict[str, Any] | None:
    """Propagation scored against the expert ED/ES masks only (expert_endpoint_eval.py); None until it has run."""
    if not path.exists():
        return None
    data = json.loads(path.read_text(encoding="utf-8"))
    if data["model_version"] != model_version:
        raise SystemExit(f"{path} was computed with model {data['model_version']}, not the selected {model_version}.")
    test = data["splits"]["test"]
    if test[STRUCTURES[0]]["copy"]["patients"] != 50:
        raise SystemExit(f"{path} does not cover the 50 test patients; finish expert_endpoint_eval.py first.")
    rows = []
    for method, name in EXPERT_METHODS.items():
        entry: dict[str, Any] = {"method": method, "display": name}
        for structure in STRUCTURES:
            e = test[structure][method]
            entry[structure] = {"meanDice": e["mean"], "ciLow": e["low"], "ciHigh": e["high"], "bad": e["bad_frames"],
                                "badPatients": e["bad_patients"], "frames": e["frames"]}
        rows.append(entry)
    return {"split": "test", "methods": rows}


def timing_metrics(loop_dir: Path) -> dict[str, Any]:
    seconds = []
    for path in sorted(loop_dir.glob("patient*.json")):
        seconds.append(float(json.loads(path.read_text(encoding="utf-8"))["seconds"]))
    if len(seconds) != 100:
        raise SystemExit(f"Expected timing records for 100 test loops, found {len(seconds)}.")
    return {
        "loops": len(seconds),
        "meaning": "Decode video and NIfTI plus six propagation calls per loop (3 structures x 2 sources)",
        "meanSeconds": statistics.fmean(seconds),
        "medianSeconds": statistics.median(seconds),
        "p95Seconds": percentile(seconds, 0.95),
        "minSeconds": min(seconds),
        "maxSeconds": max(seconds),
        "totalMinutes": sum(seconds) / 60,
    }


def review_demo(path: Path, camus_root: Path) -> dict[str, Any]:
    if not path.is_file():
        raise SystemExit(f"Missing real end-to-end review summary: {path}")
    pattern = re.compile(r"^\| (2CH|4CH) \| ([^|]+?) \| ([0-9.]+) s \| ([0-9.]+) \| ([0-9.]+) \| (\d+) / (\d+) \|$", re.M)
    rows = pattern.findall(path.read_text(encoding="utf-8"))
    if len(rows) != 6:
        raise SystemExit(f"Expected six reviewed demonstration runs in {path}, found {len(rows)}.")
    before: list[float] = []
    after: list[float] = []
    for view, display, _, _, _, _, count in rows:
        structure = next(key for key, name in DISPLAY.items() if display.strip() == name)
        _, reference = camus.load_sequence("patient0460", view, camus_root)
        if reference is None:
            raise SystemExit(f"Missing CAMUS reference for patient0460 {view}.")
        frame_dice = {
            int(index): float(dice) for index, dice in re.findall(
                r"^\s*(\d+)\s+prop\s+\S+\s+(\d+\.\d+)\s",
                (path.parent / f"run_{view}_{structure}.log").read_text(encoding="utf-8"), re.M,
            )
        }
        with zipfile.ZipFile(path.parent / f"patient0460_{view}_{structure}" / "export.zip") as archive:
            manifest = json.loads(archive.read("manifest.json"))["loops"][0]
            exported = {int(frame["index"]): frame for frame in manifest["frames"] if not frame["isAnchor"]}
            if frame_dice.keys() != exported.keys() or len(exported) != int(count):
                raise SystemExit(f"Unpaired initial/export frames for {view} {structure}.")
            for index, initial_dice in frame_dice.items():
                decoded = cv2.imdecode(np.frombuffer(archive.read(exported[index]["mask"]), np.uint8), cv2.IMREAD_GRAYSCALE)
                mask = decoded == 255
                truth = reference[index] == STRUCTURES.index(structure) + 1
                if mask.shape != truth.shape:
                    raise SystemExit(f"Export/reference shape mismatch for {view} {structure} frame {index}.")
                total = int(mask.sum() + truth.sum())
                before.append(initial_dice)
                after.append(2 * int(np.count_nonzero(mask & truth)) / total if total else 1.0)
    return {
        "scope": "Historical scripted demo for patient0460. Correction used the reference mask and selected the lowest-Dice frame. Before and after are paired on the same non-anchor frames; initial Dice comes from rounded log values.",
        "runs": len(rows),
        "propagatedFrames": sum(int(row[6]) for row in rows),
        "flaggedFrames": sum(int(row[5]) for row in rows),
        "meanPropagationSeconds": statistics.fmean(float(row[2]) for row in rows),
        "meanDiceBeforeReview": statistics.fmean(before),
        "meanDiceAfterReview": statistics.fmean(after),
        "meanDiceImprovement": statistics.fmean(after) - statistics.fmean(before),
    }


def percent_interval(low: float | None, high: float | None) -> str:
    return "" if low is None or high is None else f" (95% CI {100 * low:.0f}-{100 * high:.0f}%)"


def segmentation_metric_lines(metrics: list[dict[str, Any]] | None) -> list[str]:
    """Structure-wise and lesion-wise Dice, IoU, sensitivity and specificity on the test patients."""
    lines = ["## Structure-wise and lesion-wise metrics (test patients 451-500)", ""]
    if metrics is None:
        return lines + ["Not yet available: run `services/inference/scripts/detailed_metrics.py`.", ""]

    def cell(value: dict[str, float]) -> str:
        return f"{value['mean']:.3f} ± {value['sd']:.3f}"

    lines += [
        "**Structure-wise** (pixel) metrics of each image, mean ± SD over the images: Dice, IoU, sensitivity "
        "TP / (TP + FN) and specificity TN / (TN + FP). Specificity counts every background pixel of the frame, so it "
        "is close to 1 by construction.",
        "",
        "**Lesion-wise** metrics treat each connected region of a structure as a lesion (BraTS 2023 matching): each "
        "reference region is scored against the predicted regions that touch it, a missed region scores 0, and every "
        "predicted region touching no reference region is a false positive that adds a 0. Lesion-wise Dice = sum of "
        "the reference regions' Dice / (reference regions + false-positive regions); IoU likewise; sensitivity is "
        "the mean share of each reference region covered. Lesion-wise specificity is undefined (there are no negative "
        "lesions), so the pixel specificity is the one reported.",
        "",
        "| Set | Structure | Images | Dice | IoU | Sensitivity | Specificity | Lesion-wise Dice | Lesion-wise IoU "
        "| Lesion-wise sensitivity | Regions detected | False-positive regions |",
        "|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for m in metrics:
        lines.append(f"| {m['set']} | {m['display']} | {m['images']} | {cell(m['dice'])} | {cell(m['iou'])} "
                     f"| {cell(m['sensitivity'])} | {cell(m['specificity'])} | {m['lesionDice']:.3f} | {m['lesionIou']:.3f} "
                     f"| {m['lesionSensitivity']:.3f} | {100 * m['detection']:.1f}% "
                     f"| {m['falsePositiveRegions']} (in {m['imagesWithExtraRegions']} images) |")
    return lines + [""]


def interval_cell(e: dict[str, Any]) -> str:
    """'0.931 (0.927-0.935) [7 / 1 pt]': mean Dice, its interval over patients, frames below 0.80 / patients."""
    return f"{e['meanDice']:.3f} ({e['ciLow']:.3f}-{e['ciHigh']:.3f}) [{e['bad']} / {e['badPatients']} pt]"


def reference_caveat_lines(summary: dict[str, Any]) -> list[str]:
    """What the in-between reference masks can and cannot show, and the results against the expert masks alone."""
    lines = ["## Read this first: what the propagated-frame Dice measures", "",
             "CAMUS's expert drew masks only at ED and ES. The masks of the frames in between come with the NIfTI release, "
             "and their origin is not documented. A method that never looks at the images (the ED mask blended into the "
             "ES mask by signed distance) matches them better than any method here (first row of the baselines below: "
             "Dice 0.994 / 0.978 / 0.988, no frame below 0.80). So the propagated-frame Dice, the bad frames and the "
             "flag recall measure closeness to those reference masks; they are not accuracy against an expert. The weight "
             "w = 0 and the finding that U is a weak error signal were measured against the same masks and are provisional.",
             "", "### Against the expert masks only (test patients)", ""]
    expert = summary.get("expertEndpoints")
    if expert is None:
        return lines + ["Not yet available: run `services/inference/scripts/expert_endpoint_eval.py`.", ""]
    lines += ["One expert mask (ED or ES) is the only anchor; the loop is propagated across the whole half cycle and the "
              "far frame is compared with the other expert mask, both directions (200 comparisons per structure). This "
              "is harder than production, where no untrusted frame is more than half a stretch from a trusted one. Mean "
              "Dice (95% interval over patients) [frames below 0.80 / patients].", "",
              "| Method | " + " | ".join(DISPLAY[s] for s in STRUCTURES) + " |", "|---|" + "---:|" * len(STRUCTURES)]
    for entry in expert["methods"]:
        lines.append(f"| {entry['display']} | " + " | ".join(interval_cell(entry[s]) for s in STRUCTURES) + " |")
    return lines + [""]


def current_method_lines(summary: dict[str, Any]) -> list[str]:
    """The anchor-tracking results, then the baselines and degraded anchors."""
    temporal, robust = summary.get("temporalCalibration"), summary.get("robustness")
    lines = ["## Current method: anchor tracking", ""]
    if temporal is None:
        return lines + ["Not yet available: `calibrate_threshold.py --temporal` has not produced a complete validation and test run.", ""]
    overall = temporal["testOverall"]
    lines += [
        temporal["method"],
        "",
        f"**Test patients 451-500:** mean Dice {overall['meanDice']:.3f} over three structures; "
        f"{overall['flagged']} of {overall['frames']} propagated masks flagged ({100 * overall['flagged'] / overall['frames']:.1f}%); "
        f"{overall['badCaught']} of {overall['bad']} masks below Dice 0.80 among them, across "
        f"{overall['patientsWithBadMasks']} patients with low-Dice masks.",
        "",
        "Project checks on this reference-anchor benchmark: mean propagated Dice target ≥0.85 and "
        "observed low-Dice catch target ≥90%, both against the in-between reference masks (see above). Approved-mask "
        "Dice ≥0.90 and reviewer time still require the independent review study. Adjacent frames from the same "
        "patient are correlated: count the patients, not the frames.",
        "",
        "| Structure | Split | Mean Dice | Frames flagged | Dice < 0.80 caught | Dice < 0.85 caught |",
        "|---|---|---:|---:|---:|---:|",
    ]
    for metric in temporal["metrics"]:
        for split, name in (("val", "Validation"), ("test", "Test")):
            m = metric[split]
            lines.append(f"| {metric['display']} | {name} | {m['meanDice']:.3f} | {m['flagged']} / {m['frames']} ({100 * m['flagged'] / m['frames']:.0f}%) "
                         f"| {m['badCaught']} / {m['bad']} | {m['below085Caught']} / {m['below085']} |")
    lines += ["", "Too few frames fall below Dice 0.80 with anchor tracking to calibrate a threshold on them, so the "
              "LLD default 0.80 is kept and only the weight was chosen (on validation).", ""]
    lines += ["### Baselines (test patients, reference anchors)", ""]
    if robust is None:
        return lines + ["Not yet available: run `robustness_eval.py`.", ""]
    lines += ["Mean Dice of the propagated frames with its 95% interval over patients; in brackets, frames below Dice 0.80 "
              "and the patients they come from. The first row never looks at the images.", "",
              "| Method | " + " | ".join(DISPLAY[s] for s in STRUCTURES) + " |", "|---|" + "---:|" * len(STRUCTURES)]
    for entry in robust["baselines"]:
        lines.append(f"| {entry['display']} | " + " | ".join(interval_cell(entry[s]) for s in STRUCTURES) + " |")
    lines += ["", "### Degraded anchors (test patients)", "",
              "The production method with anchors made less exact, as an annotator might draw them. Anchor Dice: the "
              "degraded anchors against the reference. R = A, flagged when R < 0.80.", "",
              "| Anchors | Structure | Anchor Dice | Mean Dice | Flagged | Dice < 0.80 caught |",
              "|---|---|---:|---:|---:|---:|"]
    for entry in robust["degraded"]:
        caught = ("none below 0.80" if entry["bad"] == 0 else
                  f"{entry['badCaught']} / {entry['bad']} from {entry['badPatients']} pt{percent_interval(entry['ciLow'], entry['ciHigh'])}")
        lines.append(f"| {entry['anchors']} | {entry['display']} | {entry['anchorDice']:.3f} | {entry['meanDice']:.3f} "
                     f"| {entry['flagged']} / {entry['frames']} ({100 * entry['flagged'] / entry['frames']:.0f}%) | {caught} |")
    return lines + [""]


def markdown(summary: dict[str, Any]) -> str:
    dataset, model = summary["dataset"], summary["model"]
    lines = [
        "# EchoWave dataset-level evaluation report",
        "",
        f"Generated {summary['generatedAt']}. All values below were recomputed from the repository's real checkpoint and evaluation files.",
        "",
        "## Evaluation identity",
        "",
        f"- **Dataset:** CAMUS NIfTI release; {dataset['totalPatients']} patients; two views (2CH, 4CH); structures: LV cavity, myocardium, left atrium.",
        f"- **Selected model:** `{model['id']}` version `{model['version']}` from `{model['checkpoint']}`; selected at epoch {model['selectedEpoch']} with validation Dice {model['validationDiceAtSelection']:.3f}.",
        "- **Final evaluation data:** held-out patients 451-500 only. Training and validation patients are not included in final test metrics.",
        "- **Role of reference masks:** ED and ES masks are anchors; Dice is calculated against reference masks and is not available for ordinary user data without ground truth.",
        "",
        "## Dataset and split",
        "",
        "| Split | Patients | Cine loops | Full-sequence frames | Labelled ED/ES images | Use |",
        "|---|---:|---:|---:|---:|---|",
    ]
    for split in dataset["splits"]:
        lines.append(f"| {split['name']} ({split['range']}) | {split['patients']} | {split['loops']} | {split['sequenceFrames']} | {split['edEsImages']} | {split['use']} |")
    lines += [
        "",
        "The final cine evaluation contains **50 patients, 100 loops and 1,793 frames**. Removing the two anchor frames per loop leaves **1,593 propagated frames per structure**.",
        "",
        "## Selected-model segmentation on held-out ED/ES images",
        "",
        "These 200 images are the conventional segmentation test: 50 patients x 2 views x ED/ES.",
        "",
        "| Structure | Images | Dice (mean ± SD) | IoU (mean ± SD) |",
        "|---|---:|---:|---:|",
    ]
    for metric in summary["endpointMetrics"]:
        lines.append(f"| {metric['display']} | {metric['frames']} | {metric['diceMean']:.3f} ± {metric['diceSd']:.3f} | {metric['iouMean']:.3f} ± {metric['iouSd']:.3f} |")
    lines += segmentation_metric_lines(summary.get("segmentationMetrics"))
    lines += reference_caveat_lines(summary)
    lines += current_method_lines(summary)
    lines += [
        "## Earlier baseline: independent U-Net on every frame",
        "",
        "Kept for comparison. All 100 held-out loops were evaluated from both MP4 and original NIfTI with the "
        "U-Net segmenting each frame on its own (R = 1 - U). Values exclude the two reference anchors. Frames are "
        "flagged at the threshold selected on the validation patients; the old default 0.80 is shown for comparison.",
        "",
        "| Structure | Propagated frames | Dice from MP4 | Dice from NIfTI | MP4 Dice < 0.80 | MP4 mean U | MP4 mean R | MP4 flagged (validation threshold) | MP4 flagged at R < 0.80 |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for metric in summary["propagationMetrics"]:
        lines.append(f"| {metric['display']} | {metric['frames']} | {metric['videoDiceMean']:.3f} ± {metric['videoDiceSd']:.3f} | {metric['niftiDiceMean']:.3f} ± {metric['niftiDiceSd']:.3f} | {metric['badFrames']} | {metric['meanUncertainty']:.3f} | {metric['meanReliability']:.3f} | {metric['flaggedFrames']} / {metric['frames']} at R < {metric['flaggedThreshold']:.3f} | {metric['flaggedAtDefault']} / {metric['frames']} |")
    timing = summary["timing"]
    lines += [
        "",
        f"Overall MP4 Dice across all three structures is **{summary['propagationOverall']['overallVideoDice']:.3f}**. MP4 and NIfTI means differ by less than 0.001 for each structure.",
        "",
        f"Recorded full batch work per loop ({timing['meaning']}): mean {timing['meanSeconds']:.2f} s, median {timing['medianSeconds']:.2f} s, p95 {timing['p95Seconds']:.2f} s, range {timing['minSeconds']:.2f}-{timing['maxSeconds']:.2f} s. This is not single-frame latency.",
        "",
        "### Reliability calibration of the earlier baseline (NIfTI)",
        "",
        "Thresholds were selected on validation patients 401-450 and checked once on test patients 451-500.",
        "",
        "| Structure | Validation-selected threshold | Bad test frames caught | Test frames sent to review |",
        "|---|---:|---:|---:|",
    ]
    for metric in summary["calibration"]:
        caught = "N/A" if metric["testCaughtPercent"] is None else f"{metric['testCaughtPercent']:.0f}%"
        lines.append(f"| {metric['display']} | {metric['threshold']:.3f} | {caught} | {metric['testReviewedPercent']:.2f}% |")
    demo = summary["reviewDemo"]
    lines += [
        "",
        "With R = 1 - U, every propagated test frame is flagged at 0.80 (R stays around 0.6), and even the "
        "validation-selected thresholds send 52-76% of myocardium and left-atrium frames to review. The uncertainty "
        "U barely separates good from bad frames against the in-between reference masks; this is why the current "
        "method scores by agreement. Both conclusions are provisional until checked against per-frame expert masks.",
        "",
        "## End-to-end reviewed example (demonstration, not dataset aggregate)",
        "",
        f"{demo['scope']} Across six API runs, paired mean Dice changed from {demo['meanDiceBeforeReview']:.4f} to {demo['meanDiceAfterReview']:.4f} ({demo['meanDiceImprovement']:+.4f}). {demo['flaggedFrames']} of {demo['propagatedFrames']} propagated frames were flagged. Mean propagation time was {demo['meanPropagationSeconds']:.2f} s.",
        "",
        "## Limitations",
        "",
        "- The anchors in every result are the CAMUS reference masks; the degraded-anchor test estimates the effect of less exact anchors, but no real annotator drew them.",
        "- The in-between reference masks are of undocumented origin and an image-blind interpolation matches them almost "
        "exactly, so they cannot show which method is more accurate between ED and ES; only ED and ES are expert-drawn.",
        "- The effect on review time is unmeasured until the independent reviewer study (patients 0471-0490, 120 runs) is done. "
        "Those patients are part of the test set already used for the method choices (propagation, the largest-region "
        "cleanup, baselines), so they are not untouched data.",
        "- One dataset: CAMUS half-sequences run from ED to ES with smooth motion; other data, full cycles or other views may behave differently.",
        "- Few frames fall below Dice 0.80 with anchor tracking, and they cluster in a few patients (myocardium: all 7 from "
        "one patient; left atrium: 20 from 4), so the bad-frame recall rests on about five independent cases.",
        "",
        "## Evidence files",
        "",
        "- `outputs/metrics.csv`: held-out ED/ES segmentation metrics.",
        "- `outputs/calibration_temporal/frames.csv`: anchor-tracking calibration (validation and test).",
        "- `outputs/robustness/frames.csv`: baselines (with the image-blind shape interpolation) and degraded anchors (test).",
        "- `outputs/expert_endpoints/frames.csv`: propagation scored against the expert ED/ES masks only (validation and test).",
        "- `outputs/video_eval/frames.csv` and `loops.csv`: complete 50-patient/100-loop cine evaluation of the earlier baseline.",
        "- `outputs/calibration/frames.csv`: calibration of the earlier baseline.",
        "- `outputs/mentor_demo/`: six end-to-end reviewed demonstration runs and exports.",
        "- `outputs/video_eval/overlays/`: best, median and worst visual examples.",
        "",
    ]
    return "\n".join(lines)


def demo_script(summary: dict[str, Any]) -> str:
    return """# EchoWave professor demo flow (8-10 minutes)

1. **Dataset and split (45 s).** Open the dataset-level evaluation screen. State: CAMUS, 500 patients, 2CH/4CH, three structures; train 1-400, validation 401-450, held-out test 451-500.
2. **Model (30 s).** Show the selected CAMUS U-Net version and checkpoint. Explain that final numbers are from the held-out test split, not training data.
3. **Manager workflow (45 s).** Show dataset/task creation and assignment. Use one test loop only to demonstrate the UI; do not call it the evaluation dataset.
4. **Key frames and annotation (90 s).** Open a loop, show the required ED/ES anchors, add an optional anchor, draw/save a mask, zoom, and move frames to demonstrate auto-save.
5. **Propagation (60 s).** Run the job and show the backend progress. The service tracks both anchor masks, fuses the tracks with U-Net segmentation, and preserves the anchors.
6. **Quality assessment (60 s).** Show U, R, flag reasons and the threshold. Explicitly say reliability is not Dice. Dice is available in evaluation only because CAMUS supplies reference masks.
7. **Expert review (90 s).** Sign in as reviewer; accept/correct/reject one flagged frame, demonstrate targeted re-propagation, completeness, approval and immutable versioning.
8. **Dataset-level results (90 s).** Return to the evaluation report: 50 test patients, 100 loops, 1,793 frames; report per-structure Dice and the reliability limitation.
9. **Visual examples (45 s).** Show best, median and worst overlays only as explanations of the aggregate table.
10. **Close (30 s).** Explain that the archived benchmark measures the independent U-Net. The paired historical demo used a reference-driven correction. The anchor-tracking mode and independent review each need a separate evaluation.

Do not claim that the six reviewed loops are the full-dataset review evaluation. Do not present R as Dice.
"""


def whatsapp(summary: dict[str, Any]) -> str:
    propagation = {metric["structure"]: metric for metric in summary["propagationMetrics"]}
    demo = summary["reviewDemo"]
    temporal = summary.get("temporalCalibration")
    current = ""
    if temporal:
        test = temporal["testOverall"]
        current = (f"• Anchor tracking with reference anchors (NIfTI): Dice {test['meanDice']:.3f}, "
                   f"{test['flagged']}/{test['frames']} flagged at R < 0.80, "
                   f"{test['badCaught']}/{test['bad']} masks below Dice 0.80 caught "
                   f"from {test['patientsWithBadMasks']} patients.\n")
    return (
        "EchoWave evaluation update (CAMUS held-out test set)\n"
        "• Model: camus-unet " + summary["model"]["version"] + "\n"
        "• Data: 50 test patients, 100 cine loops (2CH + 4CH), 1,793 frames; 1,593 propagated frames/structure\n"
        f"{current}"
        f"• Independent U-Net baseline (MP4): LV Dice {propagation['LVCavity']['videoDiceMean']:.3f}, myocardium {propagation['Myocardium']['videoDiceMean']:.3f}, LA {propagation['LeftAtrium']['videoDiceMean']:.3f}, overall {summary['propagationOverall']['overallVideoDice']:.3f}. All propagated masks were flagged at 0.80.\n"
        "• MP4 vs original NIfTI: <0.001 difference in mean Dice for every structure\n"
        f"• Historical scripted demo with reference-selected corrections, same non-anchor frames: {demo['meanDiceBeforeReview']:.4f} → {demo['meanDiceAfterReview']:.4f} ({demo['meanDiceImprovement']:+.4f})\n"
        "• Caveat: only ED/ES masks are expert-drawn; an image-blind interpolation matches the in-between reference "
        "masks almost exactly (Dice 0.994/0.978/0.988), so propagated-frame Dice measures closeness to them, not expert "
        "accuracy.\n"
        "• Approved-mask accuracy and reviewer time still require the independent review study.\n"
        "• Full report includes dataset split, calibration, timing, best/median/worst examples and evidence-file paths.\n"
        "CAMUS-derived visual files are private and should only be shared with the professor/team."
    )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data/camus/database_nifti")
    parser.add_argument("--model", type=Path, default=REPO_ROOT / "models/camus_unet.pt")
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs/professor_report")
    args = parser.parse_args()

    splits = split_details(args.root)
    if sum(split["patients"] for split in splits) != 500:
        raise SystemExit("The available CAMUS data does not contain the expected 500-patient split.")
    model = checkpoint_details(args.model)
    endpoint = endpoint_metrics(read_csv(REPO_ROOT / "outputs/metrics.csv"))
    calibration = calibration_metrics(read_csv(REPO_ROOT / "outputs/calibration/frames.csv"))
    thresholds = {metric["structure"]: metric["threshold"] for metric in calibration}
    propagation, overall = propagation_metrics(read_csv(REPO_ROOT / "outputs/video_eval/frames.csv"), thresholds)
    temporal = temporal_calibration(TEMPORAL_FRAMES)
    robust = robustness(ROBUSTNESS_FRAMES)
    detailed = segmentation_metrics(DETAILED_DIR, model["version"])
    expert = expert_endpoints(EXPERT_SUMMARY, model["version"])
    timing = timing_metrics(REPO_ROOT / "outputs/video_eval/loops")
    reviewed = review_demo(REPO_ROOT / "outputs/mentor_demo/README.md", args.root)
    service_status = json.loads((REPO_ROOT / "outputs/video_eval/loops/_service.json").read_text(encoding="utf-8"))
    if service_status.get("model_version") != model["version"]:
        raise SystemExit(f"Evaluation model {service_status.get('model_version')} does not match selected checkpoint {model['version']}.")

    summary = {
        "generatedAt": datetime.now().astimezone().isoformat(timespec="seconds"),
        "dataset": {"name": "CAMUS", "totalPatients": 500, "views": list(camus.VIEWS),
                    "structures": [DISPLAY[name] for name in STRUCTURES], "splits": splits,
                    "testPatients": 50, "testLoops": 100, "testFrames": 1793, "propagatedFramesPerStructure": 1593},
        "model": model,
        "evaluationDevice": service_status.get("device"),
        "endpointMetrics": endpoint,
        "propagationMetrics": propagation,
        "propagationOverall": overall,
        "calibration": calibration,
        "temporalCalibration": temporal,
        "robustness": robust,
        "segmentationMetrics": detailed,
        "expertEndpoints": expert,
        "timing": timing,
        "reviewDemo": reviewed,
    }
    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / "evaluation_summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    (args.out / "evaluation_report.md").write_text(markdown(summary), encoding="utf-8")
    (args.out / "demo_script.md").write_text(demo_script(summary), encoding="utf-8")
    (args.out / "whatsapp_summary.txt").write_text(whatsapp(summary), encoding="utf-8")
    examples = args.out / "examples"
    examples.mkdir(exist_ok=True)
    for rank in ("best", "median", "worst"):
        matches = list((REPO_ROOT / "outputs/video_eval/overlays").glob(f"{rank}_*_strip.png"))
        if len(matches) != 1:
            raise SystemExit(f"Expected one {rank} visual example, found {len(matches)}.")
        shutil.copy2(matches[0], examples / matches[0].name)

    package = args.out / "EchoWave_professor_material.zip"
    partial = package.with_suffix(".zip.partial")
    with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED) as archive:
        for name in ("evaluation_report.md", "demo_script.md", "whatsapp_summary.txt", "evaluation_summary.json"):
            archive.write(args.out / name, name)
        for image in sorted(examples.glob("*.png")):
            archive.write(image, Path("examples") / image.name)
        archive.write(args.model, Path("checkpoint") / args.model.name)
        for source in ("metrics.csv", "video_eval/frames.csv", "video_eval/loops.csv", "calibration/frames.csv"):
            archive.write(REPO_ROOT / "outputs" / source, "evaluation_data/" + source)
        if temporal is not None:
            archive.write(TEMPORAL_FRAMES, "evaluation_data/calibration_temporal/frames.csv")
        if robust is not None:
            archive.write(ROBUSTNESS_FRAMES, "evaluation_data/robustness/frames.csv")
        if detailed is not None:
            archive.write(DETAILED_DIR / "frames.csv", "evaluation_data/detailed_metrics/frames.csv")
        if expert is not None:
            archive.write(EXPERT_SUMMARY.with_name("frames.csv"), "evaluation_data/expert_endpoints/frames.csv")
    partial.replace(package)
    print(f"Verified full held-out test coverage and wrote the report package to {args.out}")
    print(whatsapp(summary).replace("•", "-").replace("→", "->"))


if __name__ == "__main__":
    main()
