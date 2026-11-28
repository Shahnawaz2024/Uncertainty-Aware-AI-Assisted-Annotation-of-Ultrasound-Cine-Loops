"""Send one CAMUS half-sequence through the running inference service and score it against the reference masks.

Start the service in one terminal (python -m echowave_inference), then from the repo root:

    python services/inference/scripts/propagate_camus.py --patient patient0451 --view 4CH --structure LVCavity

The ED and ES reference masks are the anchors. The service segments every frame between them. For each frame
the script prints the Dice against its reference mask next to the uncertainty U, and the score R = 1 - U the
platform would give it (the U-Net has no agreement A). Use --structure all for the three structures.
"""

import argparse
import base64
import json
import sys
import time
import uuid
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

DEFAULT_ROOT = REPO_ROOT / "data" / "camus" / "database_nifti"
BAD_DICE = 0.80  # NFR-AC-03: at least 90% of frames below this Dice should be flagged


def dice(a: NDArray[np.bool_], b: NDArray[np.bool_]) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def mask_from_png(text: str) -> NDArray[np.bool_]:
    return cv2.imdecode(np.frombuffer(base64.b64decode(text), np.uint8), cv2.IMREAD_UNCHANGED) == 255


def ed_es(patient: str, view: str, root: Path) -> tuple[int, int]:
    """The interval from ED to ES, as 0-based frame indices (Info_*.cfg counts from 1)."""
    info = camus.read_info(patient, view, root)
    ed, es = int(info["ED"]) - 1, int(info["ES"]) - 1
    return min(ed, es), max(ed, es)


def propagate(url: str, key: str, frames: np.ndarray, truth: NDArray[np.bool_], start: int, end: int,
              structure: str, model_id: str, timeout: float) -> dict[str, Any]:
    trusted = [start, end]
    params = {"start": start, "end": end, "target_structure": structure, "model_id": model_id, "trusted_indices": trusted}
    files = [("frames", (f"{i:06d}.png", encode_png(frames[i]), "image/png")) for i in range(start, end + 1)]
    files += [("masks", (f"{i:06d}.png", encode_png(truth[i].astype(np.uint8) * 255), "image/png")) for i in trusted]
    headers = {KEY_HEADER: key, REQUEST_ID_HEADER: uuid.uuid4().hex}
    response = httpx2.post(f"{url}/v1/propagate", headers=headers, data={"params": json.dumps(params)}, files=files, timeout=timeout)
    if response.status_code != 200:
        sys.exit(f"The service answered {response.status_code}: {response.text}")
    return response.json()


def report(body: dict[str, Any], truth: NDArray[np.bool_], threshold: float) -> dict[str, Any]:
    """Print one row per frame and return the summary numbers."""
    print(f"{'frame':>5}  {'kind':<10}  {'Dice':>5}  {'U':>5}  {'R=1-U':>5}  flagged")
    scores, flagged, bad, bad_flagged = [], [], [], []
    for result in body["frames"]:
        index = result["index"]
        score = dice(mask_from_png(result["mask_png"]), truth[index])
        if result["trusted"]:
            print(f"{index:>5}  {'anchor':<10}  {score:5.3f}  {'-':>5}  {'-':>5}  -")
            continue
        u = result["uncertainty"]
        r = 0.0 if u is None else 1.0 - u  # an empty mask always gets R = 0
        is_flagged = r < threshold
        u_text = "-" if u is None else f"{u:5.3f}"
        print(f"{index:>5}  {'propagated':<10}  {score:5.3f}  {u_text:>5}  {r:5.3f}  {'yes' if is_flagged else 'no'}")
        scores.append(score)
        if is_flagged:
            flagged.append(index)
        if score < BAD_DICE:
            bad.append(index)
            if is_flagged:
                bad_flagged.append(index)
    worst = int(np.argmin(scores))
    print(f"mean Dice of the {len(scores)} propagated frames: {np.mean(scores):.3f} "
          f"(lowest {scores[worst]:.3f}, frame {body['frames'][1 + worst]['index']})")
    print(f"flagged with R < {threshold:.2f}: {len(flagged)} of {len(scores)} {flagged or ''}".rstrip())
    print(f"frames with Dice < {BAD_DICE:.2f}: {len(bad)}" + (f", of which flagged: {len(bad_flagged)}" if bad else ""))
    return {"mean_dice": float(np.mean(scores)), "flagged": len(flagged), "frames": len(scores)}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--patient", default="patient0451", help="CAMUS patient; the test split is patient0451 to patient0500")
    parser.add_argument("--view", default="4CH", choices=camus.VIEWS)
    parser.add_argument("--structure", default="LVCavity", choices=[*STRUCTURE_LABELS, "all"])
    parser.add_argument("--url", help="service URL (default: http://ECHOWAVE_HOST:ECHOWAVE_PORT from the settings)")
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="CAMUS database_nifti folder")
    parser.add_argument("--threshold", type=float, default=0.80, help="reliability threshold for the flagged column")
    parser.add_argument("--timeout", type=float, default=120.0, help="seconds to wait for one request")
    args = parser.parse_args()

    try:
        settings = Settings.from_env()
    except ConfigError as error:
        sys.exit(f"Configuration error: {error}")
    url = (args.url or f"http://{settings.host}:{settings.port}").rstrip("/")
    try:
        health = httpx2.get(f"{url}/v1/health", headers={KEY_HEADER: settings.service_key}, timeout=10)
    except httpx2.TransportError:
        sys.exit(f"Cannot reach the inference service at {url}. Start it with: python -m echowave_inference")
    if health.status_code != 200 or not health.json().get("ready"):
        sys.exit(f"The service is not ready ({health.status_code}): {health.text}")
    status = health.json()

    frames, reference = camus.load_sequence(args.patient, args.view, args.root)
    if reference is None:
        sys.exit(f"{args.patient} {args.view} has no reference masks.")
    start, end = ed_es(args.patient, args.view, args.root)
    structures = list(STRUCTURE_LABELS) if args.structure == "all" else [args.structure]
    print(f"{args.patient} {args.view}: {len(frames)} frames of {frames.shape[2]}x{frames.shape[1]}, anchors ED {start} and ES {end}")
    print(f"service {url}: model {status['model_id']} version {status['model_version']} on {status['device']}")

    summary = {}
    for structure in structures:
        truth = reference == STRUCTURE_LABELS[structure]
        print(f"\n{structure}")
        started = time.perf_counter()
        body = propagate(url, settings.service_key, frames, truth, start, end, structure, status["model_id"], args.timeout)
        round_trip = time.perf_counter() - started
        summary[structure] = report(body, truth, args.threshold)
        print(f"time: {body['seconds']:.2f} s in the service, {round_trip:.2f} s round trip (request id {body['request_id']})")

    if len(summary) > 1:
        print("\nstructure     mean Dice  flagged")
        for structure, numbers in summary.items():
            print(f"{structure:<12}  {numbers['mean_dice']:9.3f}  {numbers['flagged']:>3} of {numbers['frames']}")


if __name__ == "__main__":
    main()
