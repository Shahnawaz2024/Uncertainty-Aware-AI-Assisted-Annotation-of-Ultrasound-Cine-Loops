"""Collect the CAMUS videos and their evaluation for the mentor, and zip them (Milestone V4).

Run make_videos.py and evaluate_videos.py first. From the repo root:

    python services/inference/scripts/package_mentor.py

Builds outputs/mentor_package/ (videos, manifest, results, overlays and a plain-English README.md) and zips it as
outputs/EchoWave_CAMUS_video_results.zip. Everything stays under outputs/, which git ignores: the package contains
CAMUS data and is for the mentor only.
"""

import argparse
import csv
import shutil
import statistics
import sys
import zipfile
from collections import defaultdict
from datetime import date
from pathlib import Path
from typing import Any

from echowave_inference.config import REPO_ROOT

OUTPUTS = REPO_ROOT / "outputs"
STRUCTURES = {"LVCavity": "LV cavity", "Myocardium": "Myocardium", "LeftAtrium": "Left atrium"}
PROSE = {"LV cavity": "LV cavity", "Myocardium": "myocardium", "Left atrium": "left atrium"}


def read_csv(path: Path) -> list[dict[str, str]]:
    with path.open(newline="") as handle:
        return list(csv.DictReader(handle))


def results_table(frames: list[dict[str, str]]) -> tuple[list[str], dict[str, Any]]:
    """Markdown rows per structure, and the overall means used in the text."""
    dice: dict[tuple[str, str], list[float]] = defaultdict(list)
    for row in frames:
        if row["anchor"] == "False":
            dice[(row["structure"], row["source"])].append(float(row["dice"]))
    lines = [
        "| Structure | Frames scored | Mean Dice from the video (± SD) | Mean Dice from the original NIfTI (± SD) | Frames with Dice below 0.80 (video) |",
        "|---|---|---|---|---|",
    ]
    for key, name in STRUCTURES.items():
        video, nifti = dice[(key, "video")], dice[(key, "nifti")]
        lines.append(f"| {name} | {len(video)} | {statistics.fmean(video):.3f} ± {statistics.stdev(video):.3f} "
                     f"| {statistics.fmean(nifti):.3f} ± {statistics.stdev(nifti):.3f} | {sum(d < 0.80 for d in video)} |")
    all_video = [d for (_, source), values in dice.items() if source == "video" for d in values]
    all_nifti = [d for (_, source), values in dice.items() if source == "nifti" for d in values]
    means = {name: statistics.fmean(dice[(key, "video")]) for key, name in STRUCTURES.items()}
    return lines, {"video": statistics.fmean(all_video), "nifti": statistics.fmean(all_nifti),
                   "best": max(means, key=lambda n: means[n]), "worst": min(means, key=lambda n: means[n])}


def effect(difference: float) -> str:
    """The video-minus-NIfTI difference in mean Dice, in words."""
    if abs(difference) < 0.01:
        return f"so the MP4 compression changes the result by less than a hundredth ({difference:+.4f})"
    return f"so the MP4 compression {'raises' if difference > 0 else 'lowers'} the mean Dice by {abs(difference):.3f}"


def readme(manifest: list[dict[str, str]], loops: list[dict[str, str]], frames: list[dict[str, str]], overlays: list[str]) -> str:
    fps = [float(row["fps"]) for row in manifest]
    common = statistics.mode(fps)
    fallback = sum(row["fps_source"] == "fallback" for row in manifest)
    padded = sum(row["size"] != row["video_size"] for row in manifest)
    counts = [int(row["frames"]) for row in manifest]
    seconds = [int(row["frames"]) / float(row["fps"]) for row in manifest]
    diffs = [float(row["pixel_diff"]) for row in loops]
    table, overall = results_table(frames)
    patients = len({row["patient"] for row in manifest})
    first, last = min(row["patient"] for row in manifest), max(row["patient"] for row in manifest)
    lines = [
        "# EchoWave: CAMUS cine loops as video, with segmentation results",
        "",
        f"Prepared by the EchoWave team on {date.today():%d %B %Y}.",
        "",
        "> **CAMUS data. For the mentor only: please do not share, upload or publish these files.** The videos are made",
        "> from the CAMUS dataset (Creatis, Université de Lyon; Leclerc et al., IEEE TMI 2019) and are shared only so you",
        "> can review our project.",
        "",
        "## What is in this folder",
        "",
        f"- `videos/`: {len(manifest)} videos, the {patients} CAMUS test patients ({first} to {last}) in both views "
        "(2-chamber `2CH` and 4-chamber `4CH`). Each loop is there twice with the same frames: `patientXXXX_4CH.mp4` "
        "(MPEG-4, the format asked for) and `patientXXXX_4CH_h264.mp4` (H.264, which also plays in web browsers and on "
        "phones). `manifest.csv` lists every video with its frame count, frame rate and size.",
        "- `results/summary.md`: the full results, including the worst frames. `results/frames.csv` has one row per "
        "frame, structure and source; `results/loops.csv` one row per loop.",
        "- `overlays/`: the loops with the best, median and worst result. Each has a video (slowed to 5 frames per "
        "second) and a picture of 8 frames, with the reference outline in green and our outline in magenta.",
        "",
        "## How the videos were made",
        "",
        "1. **Frame order.** Each CAMUS loop file holds one contraction of the heart, from end-diastole (ED) to end-systole (ES), "
        "in the order the frames were recorded. We checked this against the ED and ES frame numbers in each patient's "
        f"`Info_2CH.cfg` / `Info_4CH.cfg`: all {len(manifest)} loops start at ED and end at ES, so the frames are used "
        "in their stored order.",
        f"2. **Frame rate.** The original rate from the `FrameRate` line of the same file: {min(fps):.1f} to "
        f"{max(fps):.1f} frames per second, most often {common:.1f}. "
        + ("No loop needed the 25 fps fallback." if not fallback else f"{fallback} loops had none and use 25 fps."),
        f"   A loop has {min(counts)} to {max(counts)} frames, so a video lasts {min(seconds):.2f} to {max(seconds):.2f} "
        "seconds (one contraction, from ED to ES).",
        "3. **Format.** Python with OpenCV (`cv2.VideoWriter`), codec `mp4v`, 8-bit grayscale, original size, no "
        f"resizing. MP4 needs an even width and height; {padded} loops are one pixel short, so one black row (bottom) or "
        "column (right) was added. `manifest.csv` gives both sizes.",
        f"4. **Compression.** MP4 is lossy. Compared with the original frames, the pixels differ by "
        f"{statistics.fmean(diffs):.1f} grey levels on average (of 0 to 255; {min(diffs):.1f} to {max(diffs):.1f} per loop).",
        "",
        "## How the results were made",
        "",
        "Each video went through our platform's inference service: it decodes the video into frames, then runs "
        "propagation from the ED frame to the ES frame, with the CAMUS reference outlines of ED and ES as the two "
        "anchors, once for each structure (LV cavity, myocardium, left atrium). Every frame's outline was then compared "
        "with the CAMUS reference outline using the Dice score (1 = identical, 0 = no overlap).",
        "",
        "**What propagation is today.** At this stage the propagation step is our CAMUS U-Net segmenting each frame on "
        "its own. The anchor outlines are kept unchanged, but the frames in between do not use them yet. In a later phase "
        "SAM 2 / MedSAM2 will carry the anchor outlines through the video, which is what propagation is meant to be. The "
        "anchor frames themselves are left out of the numbers below, since they return the reference outline.",
        "",
        "To see what the video compression changes, the same loops were also run from the original NIfTI files.",
        "",
        "## Results",
        "",
        *table,
        "",
        f"Over all three structures the mean Dice is {overall['video']:.3f} from the videos and {overall['nifti']:.3f} "
        f"from the original files, {effect(overall['video'] - overall['nifti'])}. Of the three structures the "
        f"{PROSE[overall['best']]} is segmented best and the {PROSE[overall['worst']]} worst. Details and the worst "
        "frames are in `results/summary.md`.",
        "",
        "Overlay examples: " + ", ".join(f"`overlays/{name}`" for name in overlays) + ".",
        "",
    ]
    return "\n".join(lines)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--videos", type=Path, default=OUTPUTS / "videos")
    parser.add_argument("--evaluation", type=Path, default=OUTPUTS / "video_eval")
    parser.add_argument("--out", type=Path, default=OUTPUTS / "mentor_package")
    parser.add_argument("--zip", type=Path, default=OUTPUTS / "EchoWave_CAMUS_video_results.zip")
    args = parser.parse_args()

    needed = [args.videos / "manifest.csv", args.evaluation / "frames.csv", args.evaluation / "loops.csv", args.evaluation / "summary.md"]
    missing = [str(path) for path in needed if not path.exists()]
    if missing:
        sys.exit("Missing: " + ", ".join(missing) + ". Run make_videos.py and evaluate_videos.py first.")
    manifest = read_csv(args.videos / "manifest.csv")
    loops = read_csv(args.evaluation / "loops.csv")
    frames = read_csv(args.evaluation / "frames.csv")
    if len(loops) != len(manifest):
        sys.exit(f"The evaluation covers {len(loops)} of {len(manifest)} loops; finish evaluate_videos.py first.")

    if args.out.exists():
        shutil.rmtree(args.out)
    for folder in ("videos", "results", "overlays"):
        (args.out / folder).mkdir(parents=True)
    shutil.copy2(args.videos / "manifest.csv", args.out / "videos")
    for row in manifest:
        for name in (row["file"], row["h264_file"]):
            if name:
                shutil.copy2(args.videos / name, args.out / "videos")
    for name in ("frames.csv", "loops.csv", "summary.md"):
        shutil.copy2(args.evaluation / name, args.out / "results")
    overlays = sorted(path.name for path in (args.evaluation / "overlays").iterdir())
    for name in overlays:
        shutil.copy2(args.evaluation / "overlays" / name, args.out / "overlays")
    # summary.md links to overlays/ next to it; in the package they sit one folder up.
    summary = args.out / "results" / "summary.md"
    summary.write_text(summary.read_text().replace("](overlays/", "](../overlays/"))
    (args.out / "README.md").write_text(readme(manifest, loops, frames, [n for n in overlays if n.endswith(".mp4")]))

    partial = args.zip.with_name(f".{args.zip.name}.partial")
    with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED) as archive:
        for path in sorted(args.out.rglob("*")):
            if path.is_file():
                # Videos are compressed already; storing them saves time without growing the archive.
                kind = zipfile.ZIP_STORED if path.suffix == ".mp4" else zipfile.ZIP_DEFLATED
                archive.write(path, Path(args.out.name) / path.relative_to(args.out), compress_type=kind)
    partial.replace(args.zip)
    files = sum(1 for path in args.out.rglob("*") if path.is_file())
    print(f"{args.out}: {files} files; {args.zip}: {args.zip.stat().st_size / 1e6:.1f} MB")


if __name__ == "__main__":
    main()
