"""Figures and propagation timing for the mentor's results request, with the production method.

    python services/inference/scripts/mentor_results.py figures --out outputs/mentor_results
    python services/inference/scripts/mentor_results.py timing --out outputs/mentor_results

figures: for chosen test loops, one figure with a row each for the original frames, the anchors and the propagated
masks (R and flag per frame), the MC-dropout uncertainty map, where the forward and backward tracks disagree (the
source of A), and the result after review. No independent expert has corrected frames yet, so the review row uses the
CAMUS in-between reference mask as a stand-in for a correction, and says so. Plus a per-frame score chart.

timing: runs the inference service's propagation steps (bidirectional tracking from the ED and ES reference masks,
U-Net with 10 MC-dropout passes, fusion, largest region, contour uncertainty) on every test loop for one structure
and writes timing.csv and timing.json. It runs in process, so it leaves out the HTTP and API overhead.
"""

import argparse
import csv
import json
import statistics
import time
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402
import numpy as np  # noqa: E402

from ultrasound import camus  # noqa: E402

from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT  # noqa: E402
from echowave_inference.engine import STRUCTURE_LABELS, UNET_CLASSES, UNetEngine, resolve_device  # noqa: E402
from echowave_inference.quality import contour_uncertainty  # noqa: E402
from echowave_inference.temporal import bidirectional_masks, fuse_masks  # noqa: E402

THRESHOLD = 0.80
NAMES = {"LVCavity": "LV cavity", "Myocardium": "myocardium", "LeftAtrium": "left atrium"}
DEFAULT_LOOPS = ["patient0451:4CH:LVCavity", "patient0484:2CH:LeftAtrium"]


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def propagate(engine: UNetEngine, frames: np.ndarray, reference: np.ndarray, start: int, end: int, label: int) -> dict:
    """What the service does for one structure and one stretch between the ED and ES anchors."""
    images = list(frames[start:end + 1])
    tracks = bidirectional_masks(images, {0: (reference[start] == label).astype(np.uint8),
                                          end - start: (reference[end] == label).astype(np.uint8)})
    out = {}
    for offset in range(1, end - start):
        segmentation = engine.segment(images[offset], label)
        forward, backward = tracks[offset]
        mask, agreement = fuse_masks(forward, backward, segmentation.mask)
        u = contour_uncertainty(segmentation.entropy, mask, UNET_CLASSES) if segmentation.entropy is not None else None
        out[start + offset] = {"mask": mask, "forward": forward, "backward": backward, "entropy": segmentation.entropy,
                               "u": u, "a": agreement}
    return out


def overlay(ax, image: np.ndarray, mask: np.ndarray | None, colour: tuple[float, float, float], alpha: float = 0.45) -> None:
    ax.imshow(image, cmap="gray")
    if mask is not None and mask.any():
        rgba = np.zeros((*mask.shape, 4))
        rgba[mask] = (*colour, alpha)
        ax.imshow(rgba)


def figure(engine: UNetEngine, root: Path, out: Path, patient: str, view: str, structure: str) -> dict:
    label = STRUCTURE_LABELS[structure]
    frames, reference = camus.load_sequence(patient, view, root)
    assert reference is not None
    info = camus.read_info(patient, view, root)
    start, end = sorted((int(info["ED"]) - 1, int(info["ES"]) - 1))
    results = propagate(engine, frames, reference, start, end, label)
    flagged_stretch = any(r["a"] < THRESHOLD for r in results.values())  # DECISIONS 34: one stretch, flagged as a whole
    truth = {i: reference[i] == label for i in range(start, end + 1)}

    inner = sorted(results)
    worst = min(inner, key=lambda i: dice(results[i]["mask"], truth[i]))
    picks = sorted(set([inner[round(k * (len(inner) - 1) / 4)] for k in range(5)] + [worst]))[:6]
    columns = [start, *picks, end]
    rows = ["Original frame", "Anchors (reference) / propagated", "MC-dropout uncertainty",
            "Track disagreement (A)", "After review"]
    fig, axes = plt.subplots(len(rows), len(columns), figsize=(2.3 * len(columns), 2.35 * len(rows)))
    for c, index in enumerate(columns):
        image = frames[index]
        anchor = index in (start, end)
        r = results.get(index)
        for row in range(len(rows)):
            ax = axes[row, c]
            ax.set_xticks([])
            ax.set_yticks([])
            if c == 0:
                ax.set_ylabel(rows[row], fontsize=8)
        axes[0, c].imshow(image, cmap="gray")
        axes[0, c].set_title(f"frame {index}" + (" (ED)" if index == int(info["ED"]) - 1 else " (ES)" if index == int(info["ES"]) - 1 else ""), fontsize=8)
        if anchor:
            overlay(axes[1, c], image, truth[index], (1.0, 0.85, 0.1))
            axes[1, c].set_title("anchor", fontsize=8)
            for row in (2, 3, 4):
                overlay(axes[row, c], image, truth[index], (1.0, 0.85, 0.1))
                axes[row, c].set_title("anchor (trusted)", fontsize=7)
            continue
        assert r is not None
        d = dice(r["mask"], truth[index])
        overlay(axes[1, c], image, r["mask"], (0.2, 0.85, 0.45))
        axes[1, c].set_title(f"R {r['a']:.2f}{'  FLAG' if flagged_stretch else ''}\nDice {d:.2f}", fontsize=7,
                             color="#B91C1C" if flagged_stretch else "black")
        axes[2, c].imshow(image, cmap="gray")
        if r["entropy"] is not None:
            axes[2, c].imshow(r["entropy"], cmap="magma", alpha=0.55)
        axes[2, c].set_title(f"U {r['u']:.2f}" if r["u"] is not None else "U n/a", fontsize=7)
        both, only_f, only_b = r["forward"] & r["backward"], r["forward"] & ~r["backward"], r["backward"] & ~r["forward"]
        axes[3, c].imshow(image, cmap="gray")
        for mask, colour in ((both, (0.2, 0.85, 0.45)), (only_f, (0.95, 0.25, 0.25)), (only_b, (0.25, 0.5, 1.0))):
            rgba = np.zeros((*mask.shape, 4))
            rgba[mask] = (*colour, 0.55)
            axes[3, c].imshow(rgba)
        axes[3, c].set_title(f"A {r['a']:.2f}", fontsize=7)
        if flagged_stretch:
            overlay(axes[4, c], image, truth[index], (0.1, 0.8, 0.95))
            axes[4, c].set_title(f"corrected*: Dice {d:.2f}→1.00", fontsize=7)
        else:
            overlay(axes[4, c], image, r["mask"], (0.2, 0.85, 0.45))
            axes[4, c].set_title("kept (not flagged)", fontsize=7)
    fig.suptitle(f"{patient} {view}, {NAMES[structure]}: production method (tracking from both anchors fused with the "
                 f"U-Net); R = A, flagged when R < {THRESHOLD:.2f} (whole stretch)", fontsize=9)
    fig.text(0.5, 0.005, "Row 4: green = both tracks, red = forward track only, blue = backward track only.  "
             "*No independent expert has corrected frames yet: the 'after review' row shows the CAMUS in-between "
             "reference mask as a stand-in for an expert correction.", ha="center", fontsize=7)
    fig.tight_layout(rect=(0, 0.02, 1, 0.97))
    name = f"{patient}_{view}_{structure}"
    fig.savefig(out / f"{name}_panels.png", dpi=130)
    plt.close(fig)

    xs = inner
    fig, ax = plt.subplots(figsize=(7, 3))
    ax.plot(xs, [results[i]["a"] for i in xs], "o-", label="R (= agreement A)")
    ax.plot(xs, [results[i]["u"] for i in xs], "s--", label="uncertainty U (shown, not in R)")
    ax.plot(xs, [dice(results[i]["mask"], truth[i]) for i in xs], "^-", label="Dice vs reference")
    ax.axhline(THRESHOLD, color="#B91C1C", lw=1, ls=":", label=f"threshold {THRESHOLD:.2f}")
    ax.set_xlabel("frame")
    ax.set_ylim(0, 1.02)
    ax.set_title(f"{patient} {view}, {NAMES[structure]}: {'stretch flagged' if flagged_stretch else 'nothing flagged'}", fontsize=9)
    ax.legend(fontsize=7, loc="lower left")
    fig.tight_layout()
    fig.savefig(out / f"{name}_scores.png", dpi=130)
    plt.close(fig)
    return {"loop": name, "frames": end - start + 1, "propagated": len(inner), "flagged": len(inner) if flagged_stretch else 0,
            "meanDice": statistics.fmean(dice(results[i]["mask"], truth[i]) for i in inner),
            "minR": min(r["a"] for r in results.values())}


def timing(engine: UNetEngine, root: Path, out: Path, structure: str) -> None:
    label = STRUCTURE_LABELS[structure]
    rows = []
    for patient in camus.split_patients("test"):
        for view in camus.VIEWS:
            frames, reference = camus.load_sequence(patient, view, root)
            if reference is None:
                continue
            info = camus.read_info(patient, view, root)
            start, end = sorted((int(info["ED"]) - 1, int(info["ES"]) - 1))
            began = time.perf_counter()
            propagate(engine, frames, reference, start, end, label)
            seconds = time.perf_counter() - began
            rows.append({"patient": patient, "view": view, "frames": end - start + 1, "propagated": end - start - 1,
                         "seconds": round(seconds, 3)})
        print(f"{patient}: {rows[-1]['seconds']:.1f} s", flush=True)
    with open(out / "timing.csv", "w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)
    seconds = [r["seconds"] for r in rows]
    per_frame = [r["seconds"] / r["propagated"] for r in rows]
    summary = {"structure": structure, "loops": len(rows), "device": str(engine.device),
               "loopSeconds": {"mean": statistics.fmean(seconds), "median": statistics.median(seconds),
                               "p95": float(np.percentile(seconds, 95)), "min": min(seconds), "max": max(seconds)},
               "secondsPerPropagatedFrame": {"mean": statistics.fmean(per_frame), "median": statistics.median(per_frame)},
               "framesPerLoop": statistics.fmean(r["frames"] for r in rows)}
    (out / "timing.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(json.dumps(summary, indent=2))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("what", choices=["figures", "timing"])
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "mentor_results")
    parser.add_argument("--loops", nargs="*", default=DEFAULT_LOOPS, help="patient:view:structure")
    parser.add_argument("--structure", default="LVCavity", choices=list(STRUCTURE_LABELS), help="for timing")
    args = parser.parse_args()
    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=10, seed=0)
    args.out.mkdir(parents=True, exist_ok=True)
    if args.what == "timing":
        timing(engine, args.root, args.out, args.structure)
        return
    made = [figure(engine, args.root, args.out, *loop.split(":")) for loop in args.loops]
    (args.out / "figures.json").write_text(json.dumps(made, indent=2), encoding="utf-8")
    print(json.dumps(made, indent=2))


if __name__ == "__main__":
    main()
