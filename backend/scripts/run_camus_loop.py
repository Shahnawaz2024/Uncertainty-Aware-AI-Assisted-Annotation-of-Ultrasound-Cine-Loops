"""Run the first API slice end to end on one CAMUS loop and check what it stored.

    python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --structure LVCavity

Needs the inference service (python -m echowave_inference) and the API
(dotnet run --project backend/src/EchoWave.Api --launch-profile http) running. As the Manager it creates a dataset,
uploads the half-sequence NIfTI (decoded through /v1/decode) and creates a task. As the Annotator it opens the loop,
makes ED and ES the anchors with their reference masks, starts propagation and waits for the job. Then it checks
every frame's stored mask, U, R and flag, and prints each frame's Dice against the reference mask.

Passwords come from ECHOWAVE_MANAGER_PASSWORD and ECHOWAVE_ANNOTATOR_PASSWORD, or from the API's user secrets
(Seed:Passwords:Manager and Seed:Passwords:Annotator). Exits with 1 if a check fails.
"""

import argparse
import json
import os
import re
import sys
import time
from pathlib import Path
from typing import Any

import cv2
import httpx2
import numpy as np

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
    args = parser.parse_args()

    nifti = args.root / args.patient / f"{args.patient}_{args.view}_half_sequence.nii.gz"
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

    # Manager: dataset, upload (NIfTI decoded by the inference service), task.
    dataset = check(manager.post("/api/datasets", json={"name": f"CAMUS check {time.strftime('%Y-%m-%d %H:%M:%S')}"}), 201)
    started = time.perf_counter()
    loop = check(manager.post(f"/api/datasets/{dataset['id']}/cine-loops", files=[("files", (nifti.name, nifti.read_bytes(), "application/gzip"))]), 201)
    print(f"uploaded {loop['name']}: {loop['frameCount']} frames of {loop['width']}x{loop['height']} in {time.perf_counter() - started:.1f} s")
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
    job = check(annotator.post(f"{loop_url}/propagation-jobs"), 202)
    while job["status"] in ("Queued", "Running"):
        time.sleep(0.5)
        job = check(annotator.get(f"/api/propagation-jobs/{job['id']}"), 200)
    print(f"job {job['status']}: {job['intervalsDone']} of {job['intervalsTotal']} interval(s) in {time.perf_counter() - started:.1f} s")

    # Check every stored frame.
    failures = []
    if job["status"] != "Succeeded":
        failures.append(f"the job ended {job['status']}: {job['intervals']}")
    frames = check(annotator.get(f"{loop_url}/frames"), 200)
    print(f"\n{'frame':>5}  {'kind':<6}  {'origin':<10}  {'Dice':>5}  {'U':>5}  {'R':>5}  {'flag':<4}  reason")
    scores = []
    for frame in frames:
        index = frame["index"]
        response = annotator.get(f"{loop_url}/frames/{index}/mask")
        mask = cv2.imdecode(np.frombuffer(response.content, np.uint8), cv2.IMREAD_UNCHANGED) == 255 if response.status_code == 200 else None
        if mask is None or mask.shape != truth[index].shape:
            failures.append(f"frame {index}: no stored mask of frame size")
            continue
        score = dice(mask, truth[index])
        origin = frame["mask"]["origin"]
        result = frame["result"]
        if frame["isAnchor"]:
            if origin != "Manual" or score != 1.0:
                failures.append(f"anchor {index} changed: {origin}, Dice {score:.3f}")
            print(f"{index:>5}  {'anchor':<6}  {origin:<10}  {score:5.3f}  {'-':>5}  {'-':>5}  {'-':<4}  -")
            continue
        scores.append(score)
        if origin != "Propagated" or result is None:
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
    if failures:
        print("\nFAILED:\n  " + "\n  ".join(failures))
        sys.exit(1)
    print("all checks passed: anchors unchanged, every other frame has a propagated mask with U, R = 1 - U, flag and reason")


if __name__ == "__main__":
    main()
