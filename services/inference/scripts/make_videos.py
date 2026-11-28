"""Write CAMUS half-sequences as MP4 videos (Milestone V1), with a manifest.

From the repo root, for the 50 test patients and both views:

    python services/inference/scripts/make_videos.py

Each loop is read from *_half_sequence.nii.gz in time order (ED first, ES last, checked against Info_<view>.cfg)
and written to outputs/videos/patientXXXX_<view>.mp4: codec mp4v, 8-bit grayscale, at the FrameRate in
Info_<view>.cfg (25 fps if it is missing, with a warning). Frames are not scaled; an odd width or height gets one
black row or column so the codec accepts it, and the manifest gives both sizes. A second copy in H.264
(patientXXXX_<view>_h264.mp4), which browsers also play, comes from the FFmpeg built into OpenCV.

outputs/videos/manifest.csv: patient, view, frames, fps, fps_source, size, video_size, ed_index, es_index
(0-based frame numbers in the video), file, h264_file. Existing videos are kept unless --overwrite is given; the
manifest is updated for every loop processed and keeps the rows of other loops.
"""

import argparse
import csv
import logging
import sys
from dataclasses import asdict, dataclass
from pathlib import Path

import numpy as np

from ultrasound import camus

from echowave_inference.config import REPO_ROOT
from echowave_inference.video import write_video

DEFAULT_ROOT = REPO_ROOT / "data" / "camus" / "database_nifti"
DEFAULT_OUT = REPO_ROOT / "outputs" / "videos"
FALLBACK_FPS = 25.0

log = logging.getLogger("make_videos")


@dataclass
class ManifestRow:
    patient: str
    view: str
    frames: int
    fps: float
    fps_source: str  # "Info.cfg" or "fallback"
    size: str  # original width x height
    video_size: str  # width x height in the file (even)
    ed_index: int
    es_index: int
    file: str
    h264_file: str


def frame_rate(info: dict[str, str], where: str, fallback: float) -> tuple[float, str]:
    try:
        fps = float(info["FrameRate"])
        if fps > 0:
            return fps, "Info.cfg"
    except (KeyError, ValueError):
        pass
    log.warning("%s: no usable FrameRate, using %.1f fps", where, fallback)
    return fallback, "fallback"


def chronological(frames: np.ndarray, info: dict[str, str], where: str) -> tuple[np.ndarray, int, int]:
    """Frames from ED to ES and the 0-based ED and ES indices; a loop stored ES first is reversed."""
    count = len(frames)
    stated = int(info.get("NbFrame", count))
    if stated != count:
        log.warning("%s: Info.cfg says %d frames, the NIfTI holds %d", where, stated, count)
    ed, es = int(info["ED"]) - 1, int(info["ES"]) - 1  # Info.cfg counts from 1
    if ed > es:
        log.warning("%s: ES comes before ED in the file; reversing so the video starts at ED", where)
        frames, ed, es = frames[::-1], count - 1 - ed, count - 1 - es
    if (ed, es) != (0, count - 1):
        log.warning("%s: ED is frame %d and ES frame %d of %d; the half sequence usually spans ED to ES", where, ed, es, count)
    return np.ascontiguousarray(frames), ed, es


def parse_patients(values: list[str]) -> list[str]:
    """Accept 451, 0451 or patient0451."""
    return [camus.patient_id(int(value.removeprefix("patient"))) for value in values]


def read_manifest(path: Path) -> dict[tuple[str, str], dict[str, str]]:
    if not path.exists():
        return {}
    with path.open(newline="") as handle:
        return {(row["patient"], row["view"]): row for row in csv.DictReader(handle)}


def write_manifest(path: Path, rows: dict[tuple[str, str], dict[str, str]]) -> None:
    fields = list(ManifestRow.__dataclass_fields__)
    partial = path.with_name(f".{path.name}.partial")
    with partial.open("w", newline="") as handle:
        writer = csv.DictWriter(handle, fieldnames=fields)
        writer.writeheader()
        for key in sorted(rows):
            writer.writerow(rows[key])
    partial.replace(path)


def make_one(patient: str, view: str, root: Path, out: Path, overwrite: bool, h264: bool, fallback_fps: float) -> ManifestRow:
    where = f"{patient} {view}"
    frames, _ = camus.load_sequence(patient, view, root)
    info = camus.read_info(patient, view, root)
    frames, ed, es = chronological(frames, info, where)
    fps, source = frame_rate(info, where, fallback_fps)
    height, width = frames.shape[1:]
    video_height, video_width = height + height % 2, width + width % 2
    targets = [("mp4v", out / f"{patient}_{view}.mp4")]
    if h264:
        targets.append(("h264", out / f"{patient}_{view}_h264.mp4"))
    for codec, path in targets:
        if path.exists() and not overwrite:
            continue
        write_video(path, frames, fps, codec)
    log.info("%s: %d frames, %dx%d, %.1f fps (%s)", where, len(frames), width, height, fps, source)
    return ManifestRow(
        patient=patient, view=view, frames=len(frames), fps=fps, fps_source=source,
        size=f"{width}x{height}", video_size=f"{video_width}x{video_height}", ed_index=ed, es_index=es,
        file=targets[0][1].name, h264_file=targets[1][1].name if h264 else "",
    )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--patients", nargs="+", metavar="ID", help="patients to convert, e.g. 451 452 or patient0451 (default: the split)")
    parser.add_argument("--split", default="test", choices=[*camus.SPLITS, "all"], help="patients to convert when --patients is not given")
    parser.add_argument("--views", nargs="+", default=list(camus.VIEWS), choices=camus.VIEWS)
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="CAMUS database_nifti folder")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT, help="folder for the videos and manifest.csv")
    parser.add_argument("--overwrite", action="store_true", help="write videos again even if they exist")
    parser.add_argument("--no-h264", action="store_true", help="skip the H.264 copies")
    parser.add_argument("--fallback-fps", type=float, default=FALLBACK_FPS, help="frame rate when Info.cfg has none")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")

    if args.patients:
        patients = parse_patients(args.patients)
    elif args.split == "all":
        patients = [p for split in camus.SPLITS for p in camus.split_patients(split)]
    else:
        patients = camus.split_patients(args.split)
    if not args.root.is_dir():
        sys.exit(f"CAMUS not found at {args.root}; see 'Getting the data' in the README.")
    args.out.mkdir(parents=True, exist_ok=True)

    manifest_path = args.out / "manifest.csv"
    rows = read_manifest(manifest_path)
    for patient in patients:
        for view in args.views:
            row = make_one(patient, view, args.root, args.out, args.overwrite, not args.no_h264, args.fallback_fps)
            rows[(patient, view)] = {key: str(value) for key, value in asdict(row).items()}
    write_manifest(manifest_path, rows)
    fallbacks = sum(1 for row in rows.values() if row["fps_source"] == "fallback")
    print(f"{len(patients) * len(args.views)} loops written or kept in {args.out}; manifest has {len(rows)} rows, "
          f"{fallbacks} with the fallback frame rate.")


if __name__ == "__main__":
    main()
