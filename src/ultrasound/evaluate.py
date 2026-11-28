"""Evaluate a trained model on the CAMUS test patients and draw figures.

    python -m ultrasound.evaluate --model models/camus_unet.pt

Writes to outputs/: metrics.csv (every frame), summary.md (per-class mean +/- std,
before and after post-processing) and figures/ (overlays and an opacity comparison).
"""

import argparse
import csv
from pathlib import Path

import matplotlib.pyplot as plt
import numpy as np

from ultrasound import CLASS_NAMES, FOREGROUND_CLASSES, camus
from ultrasound.inference import best_device, load_model, predict
from ultrasound.metrics import dice_iou
from ultrasound.postprocess import clean_prediction
from ultrasound.visualize import comparison_figure, opacity_figure


def summarise(rows: list[dict], stage: str) -> list[str]:
    lines = [f"### {stage}", "", "| Class | Dice (mean ± std) | IoU (mean ± std) |", "|---|---|---|"]
    for cls in FOREGROUND_CLASSES:
        name = CLASS_NAMES[cls]
        dice = [r[f"{name} dice"] for r in rows if r["stage"] == stage]
        iou = [r[f"{name} iou"] for r in rows if r["stage"] == stage]
        lines.append(f"| {name} | {np.mean(dice):.3f} ± {np.std(dice):.3f} | {np.mean(iou):.3f} ± {np.std(iou):.3f} |")
    return lines + [""]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=camus.DEFAULT_ROOT)
    parser.add_argument("--model", type=Path, default=Path("models/camus_unet.pt"))
    parser.add_argument("--out", type=Path, default=Path("outputs"))
    parser.add_argument("--split", default="test")
    parser.add_argument("--figures", type=int, default=6, help="number of patients to draw")
    parser.add_argument("--mc-samples", type=int, default=10, help="MC-dropout passes for the uncertainty maps")
    args = parser.parse_args()

    device = best_device()
    model = load_model(args.model, device)
    figures = args.out / "figures"
    figures.mkdir(parents=True, exist_ok=True)

    rows = []
    patients = camus.split_patients(args.split)
    for i, patient in enumerate(patients):
        for view in camus.VIEWS:
            for phase in camus.PHASES:
                image, gt = camus.load_frame(patient, view, phase, args.root)
                raw, _ = predict(model, image, device)
                cleaned = clean_prediction(raw, image)
                for stage, pred in (("raw", raw), ("post-processed", cleaned)):
                    row: dict[str, str | float] = {
                        "patient": patient,
                        "view": view,
                        "phase": phase,
                        "stage": stage,
                    }
                    for cls, s in dice_iou(pred, gt).items():
                        row[f"{CLASS_NAMES[cls]} dice"] = s["dice"]
                        row[f"{CLASS_NAMES[cls]} iou"] = s["iou"]
                    rows.append(row)

                if i < args.figures and phase == "ED":
                    _, entropy = predict(model, image, device, mc_samples=args.mc_samples)
                    name = f"{patient}_{view}_{phase}"
                    fig = comparison_figure(image, gt, cleaned, dice_iou(cleaned, gt), name, uncertainty=entropy)
                    fig.savefig(figures / f"{name}.png", dpi=110)
                    plt.close(fig)
                    if i == 0:
                        fig = opacity_figure(image, cleaned, f"{name}: prediction at different opacities")
                        fig.savefig(figures / f"opacity_comparison_{name}.png", dpi=110)
                        plt.close(fig)
                        fig = comparison_figure(image, gt, raw, dice_iou(raw, gt), f"{name} (before post-processing)")
                        fig.savefig(figures / f"{name}_raw.png", dpi=110)
                        plt.close(fig)

    with open(args.out / "metrics.csv", "w", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)

    summary = [f"# CAMUS {args.split} set: {len(patients)} patients, {len(rows) // 2} frames (2CH + 4CH, ED + ES)", ""]
    summary += summarise(rows, "raw") + summarise(rows, "post-processed")
    (args.out / "summary.md").write_text("\n".join(summary))
    print("\n".join(summary))


if __name__ == "__main__":
    main()
