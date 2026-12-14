"""Run the first API slice end to end on one CAMUS loop and check what it stored.

    python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --structure LVCavity
    python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --video   # the MP4 from make_videos.py
    python backend/scripts/run_camus_loop.py --review --threshold 0.80 --report outputs/review   # then review, approve, export

Needs the inference service (python -m echowave_inference) and the API
(dotnet run --project backend/src/EchoWave.Api --launch-profile http) running. As the Manager it creates a dataset,
uploads the half-sequence NIfTI, or with --video the loop's MP4 (both decoded through /v1/decode; a video's frame rate
is checked against Info_<view>.cfg), and creates a task. As the Annotator it opens the loop,
makes ED and ES the anchors with their reference masks, starts propagation and waits for the job. Then it checks
every frame's stored mask, U, R and flag, and prints each frame's Dice against the reference mask.
With --report DIR it also writes a review report (outlines of every frame, a score chart and report.md) that
VS Code opens as a preview.

With --review --report DIR the script submits version 1 and prompts a person for each decision on a flagged frame,
in the API queue's order, as the task's Annotator (who checks the flagged frames, DECISIONS 37). The Manager then
approves and exports, and the script scores the exact same non-anchor frame indices.

Passwords come from ECHOWAVE_MANAGER_PASSWORD and ECHOWAVE_ANNOTATOR_PASSWORD, or from the API's user secrets
(Seed:Passwords:Manager and :Annotator). Exits with 1 if a check fails.
"""

import argparse
import csv
import io
import json
import os
import re
import sys
import time
import tempfile
import zipfile
from pathlib import Path
from typing import Any

import cv2
import httpx2
import matplotlib
import numpy as np

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402  (the backend must be chosen first)

from ultrasound import camus

REPO_ROOT = Path(__file__).resolve().parents[2]
API_PROJECT = REPO_ROOT / "backend" / "src" / "EchoWave.Api" / "EchoWave.Api.csproj"
LABELS = {"LVCavity": 1, "Myocardium": 2, "LeftAtrium": 3}
WEIGHT = 0.0  # the backend's Reliability.StartingWeight (DECISIONS 33): R = A when both U and A exist


def user_secret(key: str) -> str | None:
    """A value from the API's dotnet user secrets, read from the secrets file."""
    match = re.search(r"<UserSecretsId>(.+?)</UserSecretsId>", API_PROJECT.read_text())
    if not match:
        return None
    root = (Path(os.environ["APPDATA"]) / "Microsoft" / "UserSecrets"
            if os.name == "nt" and os.environ.get("APPDATA")
            else Path.home() / ".microsoft" / "usersecrets")
    path = root / match.group(1) / "secrets.json"
    return json.loads(path.read_text(encoding="utf-8-sig")).get(key) if path.is_file() else None


def password(role: str) -> str:
    value = os.environ.get(f"ECHOWAVE_{role.upper()}_PASSWORD") or user_secret(f"Seed:Passwords:{role}")
    if not value:
        sys.exit(f"No password for the {role.lower()} account: set ECHOWAVE_{role.upper()}_PASSWORD or Seed:Passwords:{role}.")
    return value


def check(response: httpx2.Response, expected: int) -> Any:
    """The JSON body, after checking the status (exits with the error otherwise)."""
    if response.status_code != expected:
        sys.exit(f"{response.request.method} {response.request.url.path} answered {response.status_code}: {response.text}")
    return response.json() if response.content else {}


def sign_in(url: str, username: str, role: str) -> httpx2.Client:
    client = httpx2.Client(base_url=url, timeout=300)
    login = check(client.post("/api/auth/login", json={"username": username, "password": password(role)}), 200)
    client.headers["Authorization"] = f"Bearer {login['token']}"
    return client


def png(mask: np.ndarray) -> bytes:
    ok, data = cv2.imencode(".png", mask.astype(np.uint8) * 255)
    assert ok
    return data.tobytes()


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--patient", default="patient0451")
    parser.add_argument("--view", default="4CH", choices=camus.VIEWS)
    parser.add_argument("--structure", default="LVCavity", choices=list(LABELS))
    parser.add_argument("--url", default="http://localhost:5278", help="the API")
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--report", type=Path, help="write a review report (images, chart, report.md) under this folder")
    parser.add_argument("--video", nargs="?", const="", metavar="FILE",
                        help="upload a video instead of the NIfTI: outputs/videos/<patient>_<view>.mp4 (make_videos.py) or FILE")
    parser.add_argument("--review", action="store_true", help="run interactive queue-ordered review on the held-out test split")
    parser.add_argument("--threshold", type=float, help="preselected validation threshold for the target structure")
    parser.add_argument("--summarize-review", type=Path, metavar="DIR", help="summarize a complete 20-patient paired review study")
    args = parser.parse_args()
    if args.summarize_review is not None:
        summarize_review(args.summarize_review)
        return
    if args.threshold is not None and not 0 < args.threshold < 1:
        parser.error("--threshold must be between 0 and 1")
    if args.review and (args.report is None or args.threshold is None or args.patient not in camus.split_patients("test")):
        parser.error("--review requires --report, a validation-selected --threshold and a held-out CAMUS test patient")
    if args.review and (run_folder(args) / "paired_review.csv").exists():
        parser.error("A completed review already exists in this report folder. Choose a separate output for another run.")

    if args.video is None:
        upload, content_type = args.root / args.patient / f"{args.patient}_{args.view}_half_sequence.nii.gz", "application/gzip"
    else:
        upload = Path(args.video) if args.video else REPO_ROOT / "outputs" / "videos" / f"{args.patient}_{args.view}.mp4"
        content_type = "video/mp4"
    if not upload.is_file():
        sys.exit(f"{upload} not found" + ("; run services/inference/scripts/make_videos.py first." if args.video is not None else "."))
    _, reference = camus.load_sequence(args.patient, args.view, args.root)
    if reference is None:
        sys.exit(f"{args.patient} {args.view} has no reference masks.")
    truth = reference == LABELS[args.structure]
    info = camus.read_info(args.patient, args.view, args.root)
    ed, es = sorted((int(info["ED"]) - 1, int(info["ES"]) - 1))

    manager = sign_in(args.url, "manager", "Manager")
    annotator = sign_in(args.url, "annotator", "Annotator")
    status = check(annotator.get("/api/propagation-service/status"), 200)
    print(f"model service: {status['modelId']} {status['modelVersion']} on {status['device']}, ready={status['ready']}")

    # Manager: dataset, upload (NIfTI or video, decoded by the inference service), task.
    dataset = check(manager.post("/api/datasets", json={"name": f"CAMUS check {time.strftime('%Y-%m-%d %H:%M:%S')}"}), 201)
    started = time.perf_counter()
    loop = check(manager.post(f"/api/datasets/{dataset['id']}/cine-loops", files=[("files", (upload.name, upload.read_bytes(), content_type))]), 201)
    rate = "" if loop["frameRate"] is None else f" at {loop['frameRate']} fps"
    print(f"uploaded {loop['name']}: {loop['frameCount']} frames of {loop['width']}x{loop['height']}{rate} in {time.perf_counter() - started:.1f} s")
    failures = []
    if args.video is not None:
        # make_videos.py pads an odd size with one black row or column; pad the reference the same way.
        extra_rows, extra_columns = loop["height"] - truth.shape[1], loop["width"] - truth.shape[2]
        if extra_rows not in (0, 1) or extra_columns not in (0, 1):
            sys.exit(f"the video is {loop['width']}x{loop['height']}, the reference {truth.shape[2]}x{truth.shape[1]}")
        truth = np.pad(truth, [(0, 0), (0, extra_rows), (0, extra_columns)])
        stated = float(info.get("FrameRate", "nan"))
        if loop["frameRate"] is None or abs(loop["frameRate"] - stated) > 0.01:
            failures.append(f"frame rate {loop['frameRate']} stored, {stated} in Info_{args.view}.cfg")
    users = {u["username"]: u["id"] for u in check(manager.get("/api/users"), 200)}
    task = check(manager.post("/api/tasks", json={
        "datasetId": dataset["id"], "name": f"{args.structure} {args.patient} {args.view}", "targetStructure": args.structure,
        "annotationType": "Mask", "annotatorId": users["annotator"], "loopIds": [loop["id"]],
        "thresholdOverride": args.threshold,
    }), 201)
    threshold = task["effectiveThreshold"]

    # Annotator: open, ED and ES as anchors with their reference masks, propagate.
    loop_url = f"/api/cine-loops/{loop['id']}"
    check(annotator.post(f"{loop_url}/open"), 200)
    check(annotator.put(f"{loop_url}/anchors", json={"anchors": [ed, es]}), 200)
    for frame in (ed, es):
        check(annotator.put(f"{loop_url}/frames/{frame}/mask", content=png(truth[frame]), headers={"Content-Type": "image/png"}), 200)
    started = time.perf_counter()
    status = check(annotator.get("/api/propagation-service/status"), 200)
    job = check(annotator.post(f"{loop_url}/propagation-jobs"), 202)
    while job["status"] in ("Queued", "Running"):
        time.sleep(0.5)
        job = check(annotator.get(f"/api/propagation-jobs/{job['id']}"), 200)
    job_seconds = time.perf_counter() - started
    print(f"job {job['status']}: {job['intervalsDone']} of {job['intervalsTotal']} interval(s) in {job_seconds:.1f} s")

    # Check every stored frame.
    if job["status"] != "Succeeded":
        failures.append(f"the job ended {job['status']}: {job['intervals']}")
    frames = check(annotator.get(f"{loop_url}/frames"), 200)
    if not args.review:
        print(f"\n{'frame':>5}  {'kind':<6}  {'origin':<10}  {'Dice':>5}  {'U':>5}  {'R':>5}  {'flag':<4}  reason")
    scores = []
    rows: list[dict[str, Any]] = []
    for frame in frames:
        index = frame["index"]
        response = annotator.get(f"{loop_url}/frames/{index}/mask")
        mask = cv2.imdecode(np.frombuffer(response.content, np.uint8), cv2.IMREAD_UNCHANGED) == 255 if response.status_code == 200 else None
        if mask is None or mask.shape != truth[index].shape:
            failures.append(f"frame {index}: no stored mask of frame size")
            continue
        score = dice(mask, truth[index])
        origin = frame["mask"]["origin"]
        result = frame["result"] or {}
        rows.append({"index": index, "anchor": frame["isAnchor"], "origin": origin, "dice": score, "mask": mask,
                     "agreement": result.get("agreement"),
                     "u": result.get("uncertainty"), "r": result.get("score"), "flagged": result.get("isFlagged"),
                     "reason": result.get("flagReason")})
        if frame["isAnchor"]:
            if origin != "Manual" or score != 1.0:
                failures.append(f"anchor {index} changed: {origin}, Dice {score:.3f}")
            if not args.review:
                print(f"{index:>5}  {'anchor':<6}  {origin:<10}  {score:5.3f}  {'-':>5}  {'-':>5}  {'-':<4}  -")
            continue
        scores.append(score)
        if origin != "Propagated" or not result:
            failures.append(f"frame {index}: {origin} without a result")
            continue
        u, a, r = result["uncertainty"], result["agreement"], result["score"]
        expected = 0.0 if not mask.any() else a if u is None else 1 - u if a is None else \
            WEIGHT * (1 - u) + (1 - WEIGHT) * a
        if (r is None) != (expected is None) or (r is not None and expected is not None and abs(r - expected) > 1e-6):
            failures.append(f"frame {index}: R = {r}, expected {expected} from U = {u}, A = {a}")
        below = r is None or r < threshold
        if below and not result["isFlagged"] or not below and result["isFlagged"] and result["flagReason"] != "WeakStretch":
            failures.append(f"frame {index}: flag {result['isFlagged']} ({result['flagReason']}) for R = {r} at threshold {threshold}")
        u_text = "-" if u is None else f"{u:5.3f}"
        r_text = "-" if r is None else f"{r:5.3f}"
        if not args.review:
            print(f"{index:>5}  {'prop':<6}  {origin:<10}  {score:5.3f}  {u_text:>5}  {r_text:>5}  {'yes' if result['isFlagged'] else 'no':<4}  {result['flagReason']}")

    # The ED and ES anchors make one stretch. Scored with A, it is flagged as a whole when any frame is below the
    # threshold (DECISIONS 34); scored by U alone, frame by frame.
    stretch = [row for row in rows if not row["anchor"] and row["flagged"] is not None]
    if any(row["agreement"] is not None for row in stretch):
        weak = any(row["r"] is None or row["r"] < threshold for row in stretch)
        failures += [f"frame {row['index']}: flag {row['flagged']}, but the stretch is {'weak' if weak else 'clear'}"
                     for row in stretch if row["flagged"] != weak]
    if not args.review:
        print(f"\nmean Dice of the {len(scores)} propagated frames: {np.mean(scores):.3f}; threshold {threshold:.2f}")
    if args.review and not failures:
        review_and_export(args, manager, annotator, loop, rows, truth, status, threshold, failures)
    if args.report and not failures:
        uploaded = upload.name + ("" if loop["frameRate"] is None else f", {loop['frameRate']} fps")
        context = {"args": args, "status": status, "job": job, "seconds": job_seconds, "threshold": threshold, "failures": failures,
                   "upload": uploaded}
        report = write_report(args.report, context, rows, truth, annotator, loop_url)
        print(f"review report: {report}")
    if failures:
        print("\nFAILED:\n  " + "\n  ".join(failures))
        sys.exit(1)
    print("all checks passed: anchors unchanged, every other frame has a propagated mask and verified reliability and flag"
          + ("; the review, approval and export checks too" if args.review else ""))


def wait(client: httpx2.Client, job: dict[str, Any]) -> dict[str, Any]:
    while job["status"] in ("Queued", "Running"):
        time.sleep(0.5)
        job = check(client.get(f"/api/propagation-jobs/{job['id']}"), 200)
    return job


def run_folder(args: argparse.Namespace) -> Path:
    source = "_video" if args.video is not None else ""
    return args.report / f"{args.patient}_{args.view}_{args.structure}{source}"


def summarize_review(root: Path) -> None:
    """Require full coverage of the predeclared cohort before reporting review impact."""
    patients = camus.split_patients("test")[20:40]
    expected = {(patient, view, s) for patient in patients for view in camus.VIEWS for s in LABELS}
    groups = {}
    models = set()
    cutoffs: dict[str, set[float]] = {s: set() for s in LABELS}
    for path in sorted(root.rglob("paired_review.csv")):
        with path.open(newline="", encoding="utf-8") as handle:
            rows = list(csv.DictReader(handle))
        sources = {(row["patient"], row["view"], row["structure"]) for row in rows}
        indices = {int(row["frame"]) for row in rows}
        if len(sources) != 1 or len(indices) != len(rows):
            raise SystemExit(f"Invalid or duplicate paired rows in {path}")
        source = sources.pop()
        if source not in expected or source in groups:
            raise SystemExit(f"Unexpected or duplicate run {source} in {path}")
        if not path.with_name("review_actions.csv").is_file() or not path.with_name("export.zip").is_file():
            raise SystemExit(f"Missing review evidence for {path}")
        if any(row["initial_agreement"] == "" for row in rows):
            raise SystemExit(f"Missing temporal agreement in {path}")
        models.update((row["model"], row["model_version"]) for row in rows)
        cutoffs[source[2]].update(float(row["threshold"]) for row in rows)
        groups[source] = np.array([(float(row["before_dice"]), float(row["after_dice"])) for row in rows])
    missing = expected - groups.keys()
    if missing:
        raise SystemExit(f"Study incomplete: {len(groups)}/{len(expected)} runs. First missing runs: {sorted(missing)[:5]}")
    if len(models) != 1 or any(len(values) != 1 for values in cutoffs.values()):
        raise SystemExit("The completed study must use one checkpoint and a fixed threshold per structure.")
    paired = np.concatenate(list(groups.values()))
    patient_deltas = []
    for patient in patients:
        before, after = np.concatenate([values for key, values in groups.items() if key[0] == patient]).mean(axis=0)
        patient_deltas.append(float(after - before))
    print(json.dumps({
        "patients": len(patients), "runs": len(groups), "paired_non_anchor_frames": len(paired),
        "model": list(models)[0], "thresholds": {s: next(iter(values)) for s, values in cutoffs.items()},
        "frame_weighted_before": float(paired[:, 0].mean()), "frame_weighted_after": float(paired[:, 1].mean()),
        "mean_patient_delta": float(np.mean(patient_deltas)),
    }, indent=2))


def review_pending(reviewer: httpx2.Client, loop_url: str) -> list[dict[str, Any]]:
    """Show the queue head's image and current mask. Reference masks and Dice stay out of this step."""
    actions = []
    rejected = set()
    with tempfile.TemporaryDirectory(prefix="echowave-review-") as folder:
        while pending := check(reviewer.get(f"{loop_url}/review-queue"), 200)["pending"]:
            frame = pending[0]
            index = frame["index"]
            url = f"{loop_url}/frames/{index}"
            prefix = f"step-{len(actions) + 1:03d}-frame-{index:03d}"
            for kind in ("image", "mask"):
                response = reviewer.get(f"{url}/{kind}")
                response.raise_for_status()
                (Path(folder) / f"{prefix}-{kind}.png").write_bytes(response.content)
            print(f"Queue head frame {index}, R={frame['score']}. Open {prefix}-image.png and {prefix}-mask.png in {folder}.")
            while True:
                action = input("Accept [a], correct with your binary PNG [c], or reject and re-propagate [r]: ").strip().lower()
                if action in ("a", "c") or (action == "r" and index not in rejected):
                    break
                print("Choose a listed action. A previously rejected frame must be accepted or corrected.")
            if action == "c":
                correction = Path(input("Path to reviewer-created mask PNG: ").strip().strip('"'))
                form = {"decision": (None, "correct"), "mask": ("mask.png", correction.read_bytes(), "image/png")}
                check(reviewer.post(f"{url}/decision", files=form), 200)
            elif action == "r":
                job = wait(reviewer, check(reviewer.post(f"{url}/decision", json={"decision": "reject"}), 202))
                if job["status"] != "Succeeded":
                    raise SystemExit(f"Re-propagation failed for frame {index}: {job['intervals']}")
                rejected.add(index)
            else:
                check(reviewer.post(f"{url}/decision", json={"decision": "accept"}), 200)
            actions.append({"step": len(actions) + 1, "frame": index, "reliability": frame["score"], "action": action})
    return actions


def review_and_export(args: argparse.Namespace, manager: httpx2.Client, annotator: httpx2.Client, loop: dict[str, Any],
                      rows: list[dict[str, Any]], truth: np.ndarray, model: dict[str, Any],
                      threshold: float, failures: list[str]) -> None:
    """Milestone M5 on real data: submit, correct, reject and re-propagate, accept, approve, export, check the ZIP."""
    checker = annotator  # the task's Annotator checks the flagged frames; the Manager approves (DECISIONS 37)
    loop_url = f"/api/cine-loops/{loop['id']}"
    print("\nreview:")
    v1 = check(annotator.post(f"{loop_url}/submissions"), 201)
    print(f"  submitted version {v1['number']} by {v1['createdBy']['displayName']}")
    queue = check(checker.get(f"{loop_url}/review-queue"), 200)
    print(f"  queue: {queue['toReview']} to review, lowest score first {[f['index'] for f in queue['pending']][:8]}...")

    actions = review_pending(checker, loop_url)
    completeness = check(manager.get(f"{loop_url}/completeness"), 200)
    if not completeness["canApprove"]:
        failures.append(f"approval blocked: {[c['message'] for c in completeness['checks'] if c['status'] == 'Failed']}")
        return
    v2 = check(manager.post(f"{loop_url}/approval"), 201)
    versions = [(v["number"], v["kind"]) for v in check(manager.get(f"{loop_url}/versions"), 200)]
    print(f"  approved version {v2['number']}; versions {versions}")
    if versions != [(1, "Submitted"), (2, "Approved")]:
        failures.append(f"versions {versions}")

    # Export and open the package.
    export = check(manager.post("/api/export-jobs", json={"loopIds": [loop["id"]]}), 201)
    response = manager.get(export["fileUrl"])
    response.raise_for_status()
    initial = {row["index"]: row for row in rows if not row["anchor"]}
    with zipfile.ZipFile(io.BytesIO(response.content)) as archive:
        manifest = json.loads(archive.read("manifest.json"))["loops"][0]
        archive.getinfo("review_log.csv")
        final = {frame["index"]: frame for frame in manifest["frames"] if not frame["isAnchor"]}
        if (export["status"] != "Succeeded" or manifest["approvedVersion"] != v2["number"]
                or len(manifest["frames"]) != loop["frameCount"] or initial.keys() != final.keys() or not initial):
            failures.append("The approved export does not match the submitted non-anchor frame indices.")
            return
        paired = []
        for index, row in sorted(initial.items()):
            mask = cv2.imdecode(np.frombuffer(archive.read(final[index]["mask"]), np.uint8), cv2.IMREAD_GRAYSCALE)
            if mask is None or mask.shape != truth[index].shape:
                failures.append(f"Invalid exported mask at frame {index}.")
                return
            paired.append({
                "patient": args.patient, "view": args.view, "structure": args.structure,
                "loop_id": loop["id"], "submitted_version": v1["number"], "approved_version": v2["number"],
                "model": model["modelId"], "model_version": model["modelVersion"], "threshold": threshold,
                "frame": index, "initial_reliability": row["r"], "initial_flagged": row["flagged"],
                "initial_agreement": row["agreement"],
                "before_dice": row["dice"], "after_dice": dice(mask == 255, truth[index]),
            })
    folder = run_folder(args)
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "export.zip").write_bytes(response.content)
    with (folder / "review_actions.csv").open("w", newline="", encoding="utf-8") as output:
        writer = csv.DictWriter(output, fieldnames=["step", "frame", "reliability", "action"])
        writer.writeheader()
        writer.writerows(actions)
    with (folder / "paired_review.csv").open("w", newline="", encoding="utf-8") as output:
        writer = csv.DictWriter(output, fieldnames=list(paired[0]))
        writer.writeheader()
        writer.writerows(paired)
    print(f"  export succeeded. Mean Dice on {len(paired)} paired non-anchor frames: "
          f"{np.mean([row['before_dice'] for row in paired]):.4f} to {np.mean([row['after_dice'] for row in paired]):.4f}")


STRUCTURE_NAMES = {"LVCavity": "LV cavity", "Myocardium": "myocardium", "LeftAtrium": "left atrium"}
RED, GREEN, YELLOW = (40, 40, 230), (60, 200, 60), (0, 215, 255)  # BGR


def outlined(image: np.ndarray, reference: np.ndarray, stored: np.ndarray) -> np.ndarray:
    """The frame with the reference outline in red and the stored mask's outline in green."""
    canvas = cv2.cvtColor(image, cv2.COLOR_GRAY2BGR)
    for mask, colour in ((reference, RED), (stored, GREEN)):
        contours, _ = cv2.findContours(mask.astype(np.uint8), cv2.RETR_LIST, cv2.CHAIN_APPROX_NONE)
        cv2.drawContours(canvas, contours, -1, colour, 2)
    return canvas


def tile(canvas: np.ndarray, label: str, anchor: bool, width: int = 300) -> np.ndarray:
    height = round(canvas.shape[0] * width / canvas.shape[1])
    small = cv2.resize(canvas, (width, height), interpolation=cv2.INTER_AREA)
    band = np.zeros((26, width, 3), np.uint8)
    cv2.putText(band, label, (6, 18), cv2.FONT_HERSHEY_SIMPLEX, 0.5, YELLOW if anchor else (255, 255, 255), 1, cv2.LINE_AA)
    framed = np.vstack([band, small])
    if anchor:
        cv2.rectangle(framed, (0, 0), (width - 1, framed.shape[0] - 1), YELLOW, 3)
    return framed


def write_report(root: Path, context: dict[str, Any], rows: list[dict[str, Any]], truth: np.ndarray,
                 client: httpx2.Client, loop_url: str) -> Path:
    """Images of every stored frame and mask, a score chart and report.md, for review in VS Code."""
    args, status, job, threshold = context["args"], context["status"], context["job"], context["threshold"]
    folder = root / (f"{args.patient}_{args.view}_{args.structure}" + ("_video" if args.video is not None else ""))
    folder.mkdir(parents=True, exist_ok=True)
    images = {}
    for row in rows:
        response = client.get(f"{loop_url}/frames/{row['index']}/image")
        images[row["index"]] = cv2.imdecode(np.frombuffer(response.content, np.uint8), cv2.IMREAD_GRAYSCALE)

    tiles = []
    for row in rows:
        label = f"frame {row['index']}  anchor" if row["anchor"] else (
            f"frame {row['index']}  Dice {row['dice']:.3f}  U {row['u']:.3f}" + ("  flagged" if row["flagged"] else ""))
        tiles.append(tile(outlined(images[row["index"]], truth[row["index"]], row["mask"]), label, row["anchor"]))
    columns = 5
    blank = np.zeros_like(tiles[0])
    tiles += [blank] * (-len(tiles) % columns)
    sheet = np.vstack([np.hstack(tiles[i:i + columns]) for i in range(0, len(tiles), columns)])
    cv2.imwrite(str(folder / "frames.png"), sheet)

    propagated = [row for row in rows if not row["anchor"]]
    worst = min(propagated, key=lambda row: row["dice"])
    cv2.imwrite(str(folder / "lowest_frame.png"), outlined(images[worst["index"]], truth[worst["index"]], worst["mask"]))

    figure, axis = plt.subplots(figsize=(9, 3.6))
    frames = [row["index"] for row in propagated]
    axis.plot(frames, [row["dice"] for row in propagated], "o-", label="Dice against the reference")
    axis.plot(frames, [row["r"] for row in propagated], "s-", label="Reliability R")
    axis.axhline(threshold, color="grey", linestyle="--", label=f"threshold {threshold:.2f} (flag below)")
    for row in rows:
        if row["anchor"]:
            axis.axvspan(row["index"] - 0.4, row["index"] + 0.4, color="goldenrod", alpha=0.35)
    axis.set(xlabel="frame (anchors shaded)", ylabel="score", ylim=(0, 1.02), xlim=(-0.6, len(rows) - 0.4),
             title=f"{args.patient} {args.view}, {STRUCTURE_NAMES[args.structure]}")
    axis.set_xticks(range(0, len(rows), 2 if len(rows) > 15 else 1))
    axis.legend(loc="lower left", fontsize=8)
    axis.grid(alpha=0.3)
    figure.tight_layout()
    figure.savefig(folder / "scores.png", dpi=110)
    plt.close(figure)

    flagged = sum(1 for row in propagated if row["flagged"])
    anchors = ", ".join(str(row["index"]) for row in rows if row["anchor"])
    mean_dice = float(np.mean([row["dice"] for row in propagated]))
    checks = "all passed" if not context["failures"] else "FAILED: " + "; ".join(context["failures"])
    lines = [
        f"# Review: {args.patient} {args.view}, {STRUCTURE_NAMES[args.structure]}",
        "",
        f"Run {time.strftime('%Y-%m-%d %H:%M')}. Model {status['modelId']} {status['modelVersion']} on {status['device']}. "
        f"Job {job['status']} in {context['seconds']:.1f} s.",
        "",
        "| | |",
        "|---|---|",
        f"| Uploaded | {context['upload']} |",
        f"| Frames | {len(rows)}, anchors {anchors} (the CAMUS reference masks for ED and ES) |",
        f"| Mean Dice of the {len(propagated)} propagated frames | {mean_dice:.3f} (lowest {worst['dice']:.3f}, frame {worst['index']}) |",
        f"| Flagged for review (R < {threshold:.2f}) | {flagged} of {len(propagated)} |",
        f"| Checks | {checks} |",
        "",
        "Red outline: the CAMUS reference mask. Green outline: the mask the platform stored. Anchors (yellow) were "
        "drawn by hand, here from the reference, so the two outlines coincide.",
        "",
        "![Every frame](frames.png)",
        "",
        "## Scores per frame",
        "",
        "![Dice and reliability per frame](scores.png)",
        "",
        f"## Lowest Dice: frame {worst['index']} (Dice {worst['dice']:.3f}, U {worst['u']:.3f})",
        "",
        "![Lowest Dice frame](lowest_frame.png)",
        "",
        "## Table",
        "",
        "| Frame | Kind | Origin | Dice | U | R | Flagged | Reason |",
        "|---|---|---|---|---|---|---|---|",
    ]
    for row in rows:
        if row["anchor"]:
            lines.append(f"| {row['index']} | anchor | {row['origin']} | {row['dice']:.3f} | - | - | - | - |")
        else:
            lines.append(f"| {row['index']} | propagated | {row['origin']} | {row['dice']:.3f} | {row['u']:.3f} | "
                         f"{row['r']:.3f} | {'yes' if row['flagged'] else 'no'} | {row['reason']} |")
    (folder / "report.md").write_text("\n".join(lines) + "\n")
    return folder / "report.md"


if __name__ == "__main__":
    main()
