"""Run the first API slice end to end on one CAMUS loop and check what it stored.

    python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --structure LVCavity
    python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --video   # the MP4 from make_videos.py
    python backend/scripts/run_camus_loop.py --review --report outputs/review           # then review, approve, export

Needs the inference service (python -m echowave_inference) and the API
(dotnet run --project backend/src/EchoWave.Api --launch-profile http) running. As the Manager it creates a dataset,
uploads the half-sequence NIfTI, or with --video the loop's MP4 (both decoded through /v1/decode; a video's frame rate
is checked against Info_<view>.cfg), and creates a task. As the Annotator it opens the loop,
makes ED and ES the anchors with their reference masks, starts propagation and waits for the job. Then it checks
every frame's stored mask, U, R and flag, and prints each frame's Dice against the reference mask.
With --report DIR it also writes a review report (outlines of every frame, a score chart and report.md) that
VS Code opens as a preview.

With --review it goes on as Annotator and Expert Reviewer (Milestone M5): submits version 1, corrects the frame with
the lowest Dice with its reference mask, rejects the lowest-scoring frame and waits for the re-propagation, accepts
the rest, approves version 2, exports the loop and checks the ZIP (one mask per frame, manifest.json,
review_log.csv). With --report the ZIP is saved in the report folder.

Passwords come from ECHOWAVE_MANAGER_PASSWORD, ECHOWAVE_ANNOTATOR_PASSWORD and ECHOWAVE_REVIEWER_PASSWORD, or from
the API's user secrets (Seed:Passwords:Manager, :Annotator and :Reviewer). Exits with 1 if a check fails.
"""

import argparse
import io
import json
import os
import re
import sys
import time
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


def user_secret(key: str) -> str | None:
    """A value from the API's dotnet user secrets, read from the secrets file."""
    match = re.search(r"<UserSecretsId>(.+?)</UserSecretsId>", API_PROJECT.read_text())
    if not match:
        return None
    path = Path.home() / ".microsoft" / "usersecrets" / match.group(1) / "secrets.json"
    return json.loads(path.read_text()).get(key) if path.is_file() else None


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
    parser.add_argument("--review", action="store_true", help="then submit, review (correct, reject, accept), approve and export")
    args = parser.parse_args()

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
        "annotationType": "Mask", "annotatorId": users["annotator"], "reviewerId": users["reviewer"], "loopIds": [loop["id"]],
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
                     "u": result.get("uncertainty"), "r": result.get("score"), "flagged": result.get("isFlagged"),
                     "reason": result.get("flagReason")})
        if frame["isAnchor"]:
            if origin != "Manual" or score != 1.0:
                failures.append(f"anchor {index} changed: {origin}, Dice {score:.3f}")
            print(f"{index:>5}  {'anchor':<6}  {origin:<10}  {score:5.3f}  {'-':>5}  {'-':>5}  {'-':<4}  -")
            continue
        scores.append(score)
        if origin != "Propagated" or not result:
            failures.append(f"frame {index}: {origin} without a result")
            continue
        u, r = result["uncertainty"], result["score"]
        if u is not None and abs(r - (1 - u)) > 1e-6:
            failures.append(f"frame {index}: R = {r} but 1 - U = {1 - u}")
        if result["isFlagged"] != (r < threshold):
            failures.append(f"frame {index}: flag {result['isFlagged']} for R = {r} at threshold {threshold}")
        if result["agreement"] is not None or result["flagReason"] not in ("AgreementUnavailable", "EmptyMask"):
            failures.append(f"frame {index}: agreement {result['agreement']}, reason {result['flagReason']}")
        u_text = "-" if u is None else f"{u:5.3f}"
        print(f"{index:>5}  {'prop':<6}  {origin:<10}  {score:5.3f}  {u_text:>5}  {r:5.3f}  {'yes' if result['isFlagged'] else 'no':<4}  {result['flagReason']}")

    print(f"\nmean Dice of the {len(scores)} propagated frames: {np.mean(scores):.3f}; threshold {threshold:.2f}")
    if args.review and not failures:
        review_and_export(args, manager, annotator, loop, rows, truth, failures)
    if args.report:
        uploaded = upload.name + ("" if loop["frameRate"] is None else f", {loop['frameRate']} fps")
        context = {"args": args, "status": status, "job": job, "seconds": job_seconds, "threshold": threshold, "failures": failures,
                   "upload": uploaded}
        report = write_report(args.report, context, rows, truth, annotator, loop_url)
        print(f"review report: {report}")
    if failures:
        print("\nFAILED:\n  " + "\n  ".join(failures))
        sys.exit(1)
    print("all checks passed: anchors unchanged, every other frame has a propagated mask with U, R = 1 - U, flag and reason"
          + ("; the review, approval and export checks too" if args.review else ""))


def wait(client: httpx2.Client, job: dict[str, Any]) -> dict[str, Any]:
    while job["status"] in ("Queued", "Running"):
        time.sleep(0.5)
        job = check(client.get(f"/api/propagation-jobs/{job['id']}"), 200)
    return job


def review_and_export(args: argparse.Namespace, manager: httpx2.Client, annotator: httpx2.Client, loop: dict[str, Any],
                      rows: list[dict[str, Any]], truth: np.ndarray, failures: list[str]) -> None:
    """Milestone M5 on real data: submit, correct, reject and re-propagate, accept, approve, export, check the ZIP."""
    reviewer = sign_in(args.url, "reviewer", "Reviewer")
    loop_url = f"/api/cine-loops/{loop['id']}"
    print("\nreview:")
    v1 = check(annotator.post(f"{loop_url}/submissions"), 201)
    print(f"  submitted version {v1['number']} by {v1['createdBy']['displayName']}")
    queue = check(reviewer.get(f"{loop_url}/review-queue"), 200)
    print(f"  queue: {queue['toReview']} to review, lowest score first {[f['index'] for f in queue['pending']][:8]}...")

    # Correct the frame with the lowest Dice with its reference mask: an expert's correction.
    worst = min((row for row in rows if not row["anchor"]), key=lambda row: row["dice"])
    form = {"decision": (None, "correct"), "mask": ("mask.png", png(truth[worst["index"]]), "image/png")}
    corrected = check(reviewer.post(f"{loop_url}/frames/{worst['index']}/decision", files=form), 200)
    print(f"  corrected frame {worst['index']} (Dice {worst['dice']:.3f}) with the reference: revision {corrected['revisionNo']}")

    # Reject the lowest-scoring frame still pending; only the frames between its nearest trusted frames change.
    before = {f["index"]: f for f in check(reviewer.get(f"{loop_url}/review-queue"), 200)["frames"]}
    rejected = next(f["index"] for f in check(reviewer.get(f"{loop_url}/review-queue"), 200)["pending"])
    started = time.perf_counter()
    job = wait(reviewer, check(reviewer.post(f"{loop_url}/frames/{rejected}/decision", json={"decision": "reject"}), 202))
    start, end = job["intervals"][0]["start"], job["intervals"][0]["end"]
    print(f"  rejected frame {rejected}: re-propagated frames {start}-{end}, job {job['status']} in {time.perf_counter() - started:.1f} s")
    if job["status"] != "Succeeded":
        failures.append(f"the re-propagation ended {job['status']}: {job['intervals']}")
        return
    after = check(reviewer.get(f"{loop_url}/review-queue"), 200)
    for frame in after["frames"]:
        index = frame["index"]
        inside = start < index < end
        if inside and frame["scope"] != "Review":
            failures.append(f"frame {index} inside {start}-{end} was not regenerated")
        if not inside and index != rejected and frame != before[index]:
            failures.append(f"frame {index} outside {start}-{end} changed")
    if next(f for f in after["frames"] if f["index"] == rejected)["decision"] != "Repropagated":
        failures.append(f"frame {rejected} is not marked Re-propagated")

    for frame in after["pending"]:
        check(reviewer.post(f"{loop_url}/frames/{frame['index']}/decision", json={"decision": "accept"}), 200)
    completeness = check(reviewer.get(f"{loop_url}/completeness"), 200)
    if not completeness["canApprove"]:
        failures.append(f"approval blocked: {[c['message'] for c in completeness['checks'] if c['status'] == 'Failed']}")
        return
    v2 = check(reviewer.post(f"{loop_url}/approval"), 201)
    versions = [(v["number"], v["kind"]) for v in check(manager.get(f"{loop_url}/versions"), 200)]
    print(f"  approved version {v2['number']}; versions {versions}")
    if versions != [(1, "Submitted"), (2, "Approved")]:
        failures.append(f"versions {versions}")

    # Export and open the package.
    export = check(manager.post("/api/export-jobs", json={"loopIds": [loop["id"]]}), 201)
    response = manager.get(export["fileUrl"])
    archive = zipfile.ZipFile(io.BytesIO(response.content))
    names = archive.namelist()
    manifest = json.loads(archive.read("manifest.json"))
    exported = manifest["loops"][0]["frames"]
    masks = sorted(n for n in names if n.startswith("masks/"))
    log = archive.read("review_log.csv").decode().splitlines()
    dices = []
    for frame in exported:
        mask = cv2.imdecode(np.frombuffer(archive.read(frame["mask"]), np.uint8), cv2.IMREAD_UNCHANGED) == 255
        dices.append(dice(mask, truth[frame["index"]]))
    fixed = exported[worst["index"]]
    print(f"  export {export['status']}: {len(response.content) / 1024:.0f} KB, {len(masks)} masks, manifest of {len(exported)} frames, "
          f"review_log.csv with {len(log) - 1} rows; mean Dice of the exported masks {np.mean(dices):.3f}")
    if len(masks) != loop["frameCount"] or len(exported) != loop["frameCount"] or {"manifest.json", "review_log.csv"} - set(names):
        failures.append(f"the ZIP holds {len(masks)} masks and {sorted(set(names) - set(masks))}")
    if fixed["origin"] != "ExpertCorrected" or fixed["decision"] != "Corrected" or dices[worst["index"]] != 1.0:
        failures.append(f"exported frame {worst['index']}: {fixed['origin']}, {fixed['decision']}, Dice {dices[worst['index']]:.3f}")
    if args.report:
        folder = args.report / (f"{args.patient}_{args.view}_{args.structure}" + ("_video" if args.video is not None else ""))
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "export.zip").write_bytes(response.content)
        print(f"  saved {folder / 'export.zip'}")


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
    axis.plot(frames, [row["r"] for row in propagated], "s-", label="Reliability R = 1 - U")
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
