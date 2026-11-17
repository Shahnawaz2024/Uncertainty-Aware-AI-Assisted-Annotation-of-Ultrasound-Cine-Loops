"""Run the CAMUS videos through the inference service and score them against the reference masks (Milestone V3).

Needs the videos from make_videos.py and the running service (python -m echowave_inference). From the repo root:

    python services/inference/scripts/evaluate_videos.py

For every loop in outputs/videos/manifest.csv, and twice, once from the MP4 video and once from the NIfTI file:
  1. POST /v1/decode gives the frames. Video frames are cropped back to the original size (make_videos.py pads odd
     sizes by one black row or column); the mean absolute pixel difference to the NIfTI frames shows what the MP4
     compression changed.
  2. POST /v1/propagate runs from ED to ES with the reference ED and ES masks as the anchors, once per structure
     (LV cavity, myocardium, left atrium).
  3. Every frame's mask is scored with Dice against *_half_sequence_gt.nii.gz, next to its U and R = 1 - U.

Results go to outputs/video_eval/: frames.csv (one row per frame, structure and source), loops.csv (one row per
loop), summary.md, and for the loops with the best, median and worst mean video Dice an overlay video (reference
contours green, propagated magenta) and a frame strip PNG. Each loop's results are kept in loops/ and masks/ as it
finishes, so a stopped run carries on where it was (--fresh starts again; --report-only rebuilds the report).
"""

import argparse
import base64
import csv
import json
import statistics
import sys
import time
import uuid
from datetime import datetime
from pathlib import Path
from typing import Any

import cv2
import httpx2
import numpy as np
from numpy.typing import NDArray

from ultrasound import camus

from echowave_inference.app import KEY_HEADER, REQUEST_ID_HEADER
from echowave_inference.config import REPO_ROOT, ConfigError, Settings
from echowave_inference.engine import STRUCTURE_LABELS
from echowave_inference.images import encode_png
from echowave_inference.video import read_video, write_video

DEFAULT_ROOT = REPO_ROOT / "data" / "camus" / "database_nifti"
DEFAULT_VIDEOS = REPO_ROOT / "outputs" / "videos"
DEFAULT_OUT = REPO_ROOT / "outputs" / "video_eval"
SOURCES = ("video", "nifti")
SHORT = {"LVCavity": "LV", "Myocardium": "MYO", "LeftAtrium": "LA"}
BAD_DICE = 0.80  # NFR-AC-03: frames below this Dice should be flagged
THRESHOLD = 0.80  # the platform's default reliability threshold: flagged when R < 0.80
GREEN, MAGENTA, WHITE = (0, 200, 0), (255, 0, 255), (255, 255, 255)  # BGR
FRAME_FIELDS = ["patient", "view", "frame", "structure", "source", "anchor", "dice", "uncertainty", "score"]


class Service:
    """The inference service over HTTP, with one retry for a dropped connection or a server error."""

    def __init__(self, url: str, key: str, timeout: float) -> None:
        self.url = url
        self.client = httpx2.Client(base_url=url, headers={KEY_HEADER: key}, timeout=timeout)

    def health(self) -> dict[str, Any]:
        try:
            response = self.client.get("/v1/health", timeout=10)
        except httpx2.TransportError:
            sys.exit(f"Cannot reach the inference service at {self.url}. Start it with: python -m echowave_inference")
        body = response.json() if response.status_code == 200 else {}
        if not body.get("ready"):
            sys.exit(f"The service is not ready ({response.status_code}): {response.text}")
        return body

    def post(self, path: str, **request: Any) -> dict[str, Any]:
        for attempt in (1, 2):
            try:
                response = self.client.post(path, headers={REQUEST_ID_HEADER: uuid.uuid4().hex}, **request)
            except httpx2.TransportError as error:
                if attempt == 2:
                    raise RuntimeError(f"{path}: {error}") from error
                time.sleep(2)
                continue
            if response.status_code == 200:
                return response.json()
            if response.status_code < 500 or attempt == 2:
                raise RuntimeError(f"{path} answered {response.status_code}: {response.text[:300]}")
            time.sleep(2)
        raise AssertionError("unreachable")

    def decode(self, path: Path) -> tuple[NDArray[np.uint8], float | None]:
        body = self.post("/v1/decode", files={"file": (path.name, path.read_bytes(), "application/octet-stream")})
        frames = [png_to_array(f["png"]) for f in sorted(body["frames"], key=lambda f: f["index"])]
        return np.stack(frames).astype(np.uint8), body["frame_rate"]

    def propagate(self, frames: np.ndarray, truth: NDArray[np.bool_], start: int, end: int, structure: str, model_id: str) -> list[dict[str, Any]]:
        trusted = [start, end]
        params = {"start": start, "end": end, "target_structure": structure, "model_id": model_id, "trusted_indices": trusted}
        files = [("frames", (f"{i:06d}.png", encode_png(frames[i]), "image/png")) for i in range(start, end + 1)]
        files += [("masks", (f"{i:06d}.png", encode_png(truth[i].astype(np.uint8) * 255), "image/png")) for i in trusted]
        return self.post("/v1/propagate", data={"params": json.dumps(params)}, files=files)["frames"]


def png_to_array(text: str) -> np.ndarray:
    image = cv2.imdecode(np.frombuffer(base64.b64decode(text), np.uint8), cv2.IMREAD_UNCHANGED)
    if image is None:
        raise RuntimeError("the service sent a frame that is not a PNG")
    return image


def dice(a: NDArray[np.bool_], b: NDArray[np.bool_]) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def size_of(text: str) -> tuple[int, int]:
    """'630x519' -> (height 519, width 630)."""
    width, height = (int(part) for part in text.split("x"))
    return height, width


# --- one loop ------------------------------------------------------------------------------------

def evaluate_loop(service: Service, model_id: str, row: dict[str, str], root: Path, videos: Path, masks_dir: Path) -> dict[str, Any]:
    patient, view = row["patient"], row["view"]
    height, width = size_of(row["size"])
    started = time.perf_counter()

    video, video_fps = service.decode(videos / row["file"])
    video = video[:, :height, :width]  # drop the padding row or column
    nifti, _ = service.decode(root / patient / f"{patient}_{view}_half_sequence.nii.gz")
    _, reference = camus.load_sequence(patient, view, root)
    if reference is None:
        raise RuntimeError(f"{patient} {view} has no reference masks")
    if video.shape != nifti.shape or nifti.shape != reference.shape:
        raise RuntimeError(f"sizes differ: video {video.shape}, NIfTI {nifti.shape}, reference {reference.shape}")
    pixel_diff = np.abs(video.astype(np.int16) - nifti.astype(np.int16)).mean(axis=(1, 2))

    start, end = sorted((int(row["ed_index"]), int(row["es_index"])))
    rows: list[dict[str, Any]] = []
    predicted: dict[str, NDArray[np.bool_]] = {}
    for source, frames in (("video", video), ("nifti", nifti)):
        for structure, label in STRUCTURE_LABELS.items():
            truth = reference == label
            mask = np.zeros(truth.shape, bool)
            for result in service.propagate(frames, truth, start, end, structure, model_id):
                index = result["index"]
                mask[index] = png_to_array(result["mask_png"]) == 255
                u = result["uncertainty"]
                anchor = bool(result["trusted"])
                score = None if anchor else (0.0 if u is None else 1.0 - u)  # an empty mask gets R = 0
                rows.append({
                    "patient": patient, "view": view, "frame": index, "structure": structure, "source": source,
                    "anchor": anchor, "dice": round(dice(mask[index], truth[index]), 4),
                    "uncertainty": None if u is None else round(u, 4), "score": None if score is None else round(score, 4),
                })
            predicted[f"{source}_{structure}"] = mask
    np.savez_compressed(masks_dir / f"{patient}_{view}.npz", **predicted)  # type: ignore[arg-type]
    return {
        "patient": patient, "view": view, "frames": int(len(video)), "fps": video_fps, "manifest_fps": float(row["fps"]),
        "size": row["size"], "pixel_diff": round(float(pixel_diff.mean()), 4),
        "pixel_diff_frames": [round(float(v), 4) for v in pixel_diff], "seconds": round(time.perf_counter() - started, 2),
        "rows": rows,
    }


# --- report --------------------------------------------------------------------------------------

def mean_sd(values: list[float]) -> str:
    if not values:
        return "-"
    sd = statistics.stdev(values) if len(values) > 1 else 0.0
    return f"{statistics.fmean(values):.3f} ± {sd:.3f}"


def signed(value: float, digits: int) -> str:
    """+0.0002 or -0.0090, and 0.0000 rather than -0.0000."""
    text = f"{value:+.{digits}f}"
    return text[1:] if float(text) == 0 else text


def propagated(rows: list[dict[str, Any]], source: str, structure: str | None = None) -> list[dict[str, Any]]:
    return [r for r in rows if r["source"] == source and not r["anchor"] and (structure is None or r["structure"] == structure)]


def loop_mean(rows: list[dict[str, Any]], source: str = "video") -> float:
    return statistics.fmean(r["dice"] for r in propagated(rows, source))


def write_csvs(out: Path, loops: list[dict[str, Any]]) -> None:
    with (out / "frames.csv").open("w", newline="") as handle:
        writer = csv.DictWriter(handle, fieldnames=FRAME_FIELDS)
        writer.writeheader()
        for loop in loops:
            for row in loop["rows"]:
                writer.writerow({k: ("" if row[k] is None else row[k]) for k in FRAME_FIELDS})
    fields = ["patient", "view", "frames", "fps", "size", "pixel_diff"]
    fields += [f"dice_{source}_{SHORT[s]}" for s in STRUCTURE_LABELS for source in SOURCES]
    with (out / "loops.csv").open("w", newline="") as handle:
        writer = csv.DictWriter(handle, fieldnames=fields)
        writer.writeheader()
        for loop in loops:
            line = {k: loop[k] for k in fields[:6]}
            for structure in STRUCTURE_LABELS:
                for source in SOURCES:
                    line[f"dice_{source}_{SHORT[structure]}"] = round(statistics.fmean(r["dice"] for r in propagated(loop["rows"], source, structure)), 4)
            writer.writerow(line)


def contours(mask: NDArray[np.bool_]) -> list[np.ndarray]:
    found, _ = cv2.findContours(mask.astype(np.uint8), cv2.RETR_LIST, cv2.CHAIN_APPROX_NONE)  # the myocardium has two
    return list(found)


def overlay_frame(image: np.ndarray, truth: dict[str, NDArray[np.bool_]], mask: dict[str, NDArray[np.bool_]],
                  title: str, scores: str) -> np.ndarray:
    canvas = cv2.cvtColor(image, cv2.COLOR_GRAY2BGR)
    for structure in STRUCTURE_LABELS:
        cv2.drawContours(canvas, contours(truth[structure]), -1, GREEN, 2, cv2.LINE_AA)
        cv2.drawContours(canvas, contours(mask[structure]), -1, MAGENTA, 2, cv2.LINE_AA)
    lines = [(title, WHITE), (scores, WHITE), ("green: reference   magenta: propagated", WHITE)]
    for number, (text, colour) in enumerate(lines):
        y = 20 + 20 * number
        cv2.putText(canvas, text, (9, y + 1), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (0, 0, 0), 3, cv2.LINE_AA)
        cv2.putText(canvas, text, (8, y), cv2.FONT_HERSHEY_SIMPLEX, 0.5, colour, 1, cv2.LINE_AA)
    return canvas


def make_overlay(loop: dict[str, Any], rank: str, root: Path, videos: Path, out: Path, overlay_fps: float) -> tuple[str, str]:
    patient, view = loop["patient"], loop["view"]
    height, width = size_of(loop["size"])
    frames, _ = read_video(videos / f"{patient}_{view}.mp4", f"{patient}_{view}.mp4")
    frames = frames[:, :height, :width]
    _, reference = camus.load_sequence(patient, view, root)
    assert reference is not None
    with np.load(out / "masks" / f"{patient}_{view}.npz") as stored:
        predicted = {s: stored[f"video_{s}"] for s in STRUCTURE_LABELS}  # read each array once
    by_frame: dict[tuple[int, str], dict[str, Any]] = {(r["frame"], r["structure"]): r for r in loop["rows"] if r["source"] == "video"}
    count = len(frames)
    canvases = []
    for index in range(count):
        truth = {s: reference[index] == label for s, label in STRUCTURE_LABELS.items()}
        mask = {s: predicted[s][index] for s in STRUCTURE_LABELS}
        anchor = by_frame[(index, "LVCavity")]["anchor"]
        title = f"{patient} {view}  frame {index + 1}/{count}" + ("  (anchor: reference mask)" if anchor else "")
        scores = "Dice  " + "  ".join(f"{SHORT[s]} {by_frame[(index, s)]['dice']:.3f}" for s in STRUCTURE_LABELS)
        canvases.append(overlay_frame(frames[index], truth, mask, title, scores))
    name = f"{rank}_{patient}_{view}"
    write_video(out / "overlays" / f"{name}.mp4", np.stack(canvases), overlay_fps, codec="h264")

    picks = sorted({int(round(i)) for i in np.linspace(0, count - 1, min(8, count))})
    tile_height = 300
    tiles = [cv2.resize(canvases[i], (round(width * tile_height / height), tile_height), interpolation=cv2.INTER_AREA) for i in picks]
    while len(tiles) % 4:
        tiles.append(np.zeros_like(tiles[0]))
    strip = cv2.vconcat([cv2.hconcat(tiles[i:i + 4]) for i in range(0, len(tiles), 4)])
    cv2.imwrite(str(out / "overlays" / f"{name}_strip.png"), strip)
    return f"overlays/{name}.mp4", f"overlays/{name}_strip.png"


def write_summary(out: Path, loops: list[dict[str, Any]], overlays: list[tuple[str, dict[str, Any], str, str]],
                  status: dict[str, Any], seconds: float) -> None:
    rows = [r for loop in loops for r in loop["rows"]]
    nifti_dice = {(r["patient"], r["view"], r["frame"], r["structure"]): r["dice"] for r in rows if r["source"] == "nifti"}
    diffs = [loop["pixel_diff"] for loop in loops]
    frames_total = sum(loop["frames"] for loop in loops)
    patients = len({loop["patient"] for loop in loops})
    lines = [
        "# CAMUS video evaluation",
        "",
        f"{len(loops)} loops ({frames_total} frames) from {patients} test patient{'s' if patients != 1 else ''}, each run twice: "
        "from the MP4 video and from the NIfTI file. Anchors: the reference ED and ES masks. Dice, U and R below are over "
        "the propagated frames only (the anchor frames return the reference mask, Dice 1).",
        "",
        f"Model `{status.get('model_id', '?')}` version `{status.get('model_version', '?')}` on {status.get('device', '?')}; "
        f"written {datetime.now():%Y-%m-%d %H:%M}" + (f"; {seconds / 60:.1f} minutes in this run." if seconds else "."),
        "",
        "## What the MP4 compression changed",
        "",
        f"Mean absolute pixel difference between video and NIfTI frames (0-255 scale): {mean_sd(diffs)} over loops "
        f"(lowest {min(diffs):.2f}, highest {max(diffs):.2f}; highest single frame "
        f"{max(max(l['pixel_diff_frames']) for l in loops):.2f}).",
        "",
        "## Dice per structure",
        "",
        "| Structure | Frames | Dice from video (mean ± SD) | Dice from NIfTI (mean ± SD) | Video − NIfTI (mean, largest) | Dice < 0.80: video / NIfTI | Flagged R < 0.80: video / NIfTI |",
        "|---|---|---|---|---|---|---|",
    ]
    for structure in STRUCTURE_LABELS:
        video, nifti = propagated(rows, "video", structure), propagated(rows, "nifti", structure)
        paired = [r["dice"] - nifti_dice[(r["patient"], r["view"], r["frame"], structure)] for r in video]
        largest = max(paired, key=abs)
        low = [sum(r["dice"] < BAD_DICE for r in group) for group in (video, nifti)]
        flagged = [sum((r["score"] or 0) < THRESHOLD for r in group) for group in (video, nifti)]
        lines.append(
            f"| {structure} | {len(video)} | {mean_sd([r['dice'] for r in video])} | {mean_sd([r['dice'] for r in nifti])} "
            f"| {signed(statistics.fmean(paired), 4)}, {signed(largest, 3)} | {low[0]} / {low[1]} | {flagged[0]} / {flagged[1]} |")
    all_video = propagated(rows, "video")
    lines += [
        "",
        f"Mean U from video {statistics.fmean(r['uncertainty'] or 0 for r in all_video):.3f}, "
        f"from NIfTI {statistics.fmean(r['uncertainty'] or 0 for r in propagated(rows, 'nifti')):.3f}.",
        "",
        "## Worst 5 frames per structure (from video)",
        "",
    ]
    for structure in STRUCTURE_LABELS:
        worst = sorted(propagated(rows, "video", structure), key=lambda r: r["dice"])[:5]
        lines += [f"**{structure}**", "", "| Patient | View | Frame (from 0) | Dice video | Dice NIfTI | U | R |", "|---|---|---|---|---|---|---|"]
        for r in worst:
            u = "-" if r["uncertainty"] is None else f"{r['uncertainty']:.3f}"
            lines.append(f"| {r['patient']} | {r['view']} | {r['frame']} | {r['dice']:.3f} "
                         f"| {nifti_dice[(r['patient'], r['view'], r['frame'], structure)]:.3f} | {u} | {r['score']:.3f} |")
        lines.append("")
    if overlays:
        lines += ["## Best, median and worst loops (mean video Dice over the three structures)", ""]
        for rank, loop, movie, strip in overlays:
            lines += [f"**{rank.capitalize()}: {loop['patient']} {loop['view']}**, mean Dice {loop_mean(loop['rows']):.3f} "
                      f"from video, {loop_mean(loop['rows'], 'nifti'):.3f} from NIfTI. Video: [{Path(movie).name}]({movie})", "",
                      f"![{rank} loop]({strip})", ""]
    lines += [
        "## Files",
        "",
        "- `frames.csv`: one row per frame, structure and source (video or nifti); `anchor` marks the ED and ES frames, "
        "`score` is R = 1 − U (empty for anchors).",
        "- `loops.csv`: one row per loop with its pixel difference and mean Dice per structure and source.",
        "- `overlays/`: overlay videos (H.264, slowed down) and frame strips for the loops above.",
        "",
    ]
    (out / "summary.md").write_text("\n".join(lines))


# --- main ----------------------------------------------------------------------------------------

def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--videos", type=Path, default=DEFAULT_VIDEOS, help="folder with the videos and manifest.csv")
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="CAMUS database_nifti folder")
    parser.add_argument("--out", type=Path, default=DEFAULT_OUT)
    parser.add_argument("--patients", nargs="+", metavar="ID", help="only these patients, e.g. 451 452")
    parser.add_argument("--limit", type=int, help="only the first N loops of the manifest")
    parser.add_argument("--fresh", action="store_true", help="evaluate every loop again instead of reusing loops/")
    parser.add_argument("--report-only", action="store_true", help="rebuild the report from loops/ without the service")
    parser.add_argument("--overlay-fps", type=float, default=5.0, help="frame rate of the overlay videos (slowed for viewing)")
    parser.add_argument("--url", help="service URL (default: http://ECHOWAVE_HOST:ECHOWAVE_PORT from the settings)")
    parser.add_argument("--timeout", type=float, default=300.0, help="seconds to wait for one request")
    args = parser.parse_args()

    manifest = args.videos / "manifest.csv"
    if not manifest.exists():
        sys.exit(f"{manifest} not found; run make_videos.py first.")
    with manifest.open(newline="") as handle:
        entries = list(csv.DictReader(handle))
    if args.patients:
        wanted = {camus.patient_id(int(p.removeprefix("patient"))) for p in args.patients}
        entries = [e for e in entries if e["patient"] in wanted]
    entries = entries[: args.limit] if args.limit else entries
    for folder in ("loops", "masks", "overlays"):
        (args.out / folder).mkdir(parents=True, exist_ok=True)

    status: dict[str, Any] = {}
    status_file = args.out / "loops" / "_service.json"
    if status_file.exists():
        status = json.loads(status_file.read_text())
    service: Service | None = None
    started = time.perf_counter()
    loops: list[dict[str, Any]] = []
    failed: list[str] = []
    for number, entry in enumerate(entries, 1):
        cached = args.out / "loops" / f"{entry['patient']}_{entry['view']}.json"
        if cached.exists() and not args.fresh:
            loops.append(json.loads(cached.read_text()))
            continue
        if args.report_only:
            continue
        if service is None:
            try:
                settings = Settings.from_env()
            except ConfigError as error:
                sys.exit(f"Configuration error: {error}")
            service = Service((args.url or f"http://{settings.host}:{settings.port}").rstrip("/"), settings.service_key, args.timeout)
            status = service.health()
            status_file.write_text(json.dumps(status))
            print(f"service {service.url}: model {status['model_id']} version {status['model_version']} on {status['device']}")
        try:
            loop = evaluate_loop(service, status["model_id"], entry, args.root, args.videos, args.out / "masks")
        except RuntimeError as error:
            failed.append(f"{entry['patient']} {entry['view']}: {error}")
            print(f"[{number}/{len(entries)}] {entry['patient']} {entry['view']} FAILED: {error}", flush=True)
            continue
        cached.write_text(json.dumps(loop))
        loops.append(loop)
        print(f"[{number}/{len(entries)}] {loop['patient']} {loop['view']}: {loop['frames']} frames, pixel diff {loop['pixel_diff']:.2f}, "
              f"mean Dice video {loop_mean(loop['rows']):.3f} / NIfTI {loop_mean(loop['rows'], 'nifti'):.3f}, {loop['seconds']:.1f} s", flush=True)

    if not loops:
        sys.exit("No loop results to report.")
    write_csvs(args.out, loops)
    for old in (args.out / "overlays").iterdir():  # picks change as loops are added
        old.unlink()
    ranked = sorted(loops, key=lambda loop: loop_mean(loop["rows"]))
    picks = [("best", ranked[-1]), ("median", ranked[len(ranked) // 2]), ("worst", ranked[0])]
    overlays = [(rank, loop, *make_overlay(loop, rank, args.root, args.videos, args.out, args.overlay_fps)) for rank, loop in picks]
    write_summary(args.out, loops, overlays, status, time.perf_counter() - started if service else 0.0)
    print(f"\n{len(loops)} loops reported in {args.out}" + (f"; {len(failed)} failed:" if failed else "."))
    for line in failed:
        print("  " + line)


if __name__ == "__main__":
    main()
