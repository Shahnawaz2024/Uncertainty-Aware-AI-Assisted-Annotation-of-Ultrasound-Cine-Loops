"""Check the anchor proposal on CAMUS loops through the API (Milestone M7, TC-EW-KF01).

    python backend/scripts/check_anchor_proposal.py                       # patients 451-455, both views: 10 loops
    python backend/scripts/check_anchor_proposal.py --patients 451 460 --views 4CH

Needs the inference service and the API running (as for run_camus_loop.py). As the Manager it uploads the loops into
a new dataset with one task; as the Annotator it asks GET /api/cine-loops/{id}/anchor-proposal for each loop. For each
loop it then:

- recomputes every change score from the stored frames with this script's own code (128 x 128, blur, Farneback
  motion, 1 - SSIM, shares, equal weights) and requires them to match the service's (TC-EW-KF01's reference);
- applies the proposal rule with this script's copy of it, checked against the API's answer, to the LLD 3.2 score
  (mean absolute difference of the same prepared frames), for comparison;
- finds the frame where the reference LV cavity area is halfway between ED and ES, to see whether image change
  follows the contraction.

Writes outputs/anchor_check/report.md, results.json and one chart per loop. CAMUS data: the results stay under
outputs/, which git ignores. Exits with 1 if a check fails.
"""

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

import cv2
import matplotlib
import numpy as np
from scipy.stats import spearmanr
from skimage.metrics import structural_similarity

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402  (the backend must be chosen first)
from matplotlib.ticker import MaxNLocator  # noqa: E402

from run_camus_loop import REPO_ROOT, check, sign_in  # noqa: E402  (a script in the same folder)
from ultrasound import camus  # noqa: E402

SIZE, BLUR_KERNEL, BLUR_SIGMA = 128, (5, 5), 1.0
FARNEBACK = (0.5, 3, 15, 3, 5, 1.2, 0)
MOTION_FLOOR, APPEARANCE_FLOOR = 0.01, 1e-4
LV = 1


def prepare(frame: np.ndarray) -> np.ndarray:
    return cv2.GaussianBlur(cv2.resize(frame, (SIZE, SIZE), interpolation=cv2.INTER_AREA), BLUR_KERNEL, BLUR_SIGMA)


def reference_scores(frames: list[np.ndarray]) -> dict[str, np.ndarray]:
    """The change score as brief M7 defines it, written out again here, plus the LLD 3.2 mean absolute difference."""
    prepared = [prepare(frame) for frame in frames]
    motion, appearance, mad = (np.zeros(len(frames)) for _ in range(3))
    for i in range(1, len(frames)):
        flow = cv2.calcOpticalFlowFarneback(prepared[i - 1], prepared[i], None, *FARNEBACK)  # pyright: ignore[reportCallIssue, reportArgumentType]
        m = float(np.sqrt((flow ** 2).sum(axis=2)).mean())
        a = 1.0 - float(structural_similarity(prepared[i - 1], prepared[i], data_range=255))  # pyright: ignore[reportArgumentType]
        motion[i] = m if m >= MOTION_FLOOR else 0.0
        appearance[i] = a if a >= APPEARANCE_FLOOR else 0.0
        mad[i] = float(np.abs(prepared[i].astype(float) - prepared[i - 1].astype(float)).mean())

    def share(values: np.ndarray) -> np.ndarray:
        return values / values.sum() if values.sum() > 0 else np.zeros_like(values)

    return {"motion": motion, "appearance": appearance, "score": 0.5 * share(motion) + 0.5 * share(appearance), "mad": share(mad)}


def propose(scores: list[float]) -> list[int]:
    """AnchorProposal.Propose (LLD 3.2), copied for the comparison: checked against the API on every loop."""
    count = len(scores)
    anchors = {0, count - 1}
    limit = max(2, count // 5)

    def change(start: int, end: int) -> float:
        return float(sum(scores[start + 1:end + 1]))

    total = change(0, count - 1)
    while len(anchors) < limit and total > 0:
        ordered = sorted(anchors)
        candidates = [(a, b) for a, b in zip(ordered, ordered[1:]) if b - a >= 2 and change(a, b) > 0.25 * total]
        if not candidates:
            break
        start, end = max(candidates, key=lambda interval: (change(*interval), -interval[0]))
        half, built, pick = change(start, end) / 2, 0.0, end - 1
        for frame in range(start + 1, end):
            built += scores[frame]
            if built >= half:
                pick = frame
                break
        anchors.add(pick)
    return sorted(anchors)


def lv_halfway(reference: np.ndarray) -> int:
    """The first frame by which the LV cavity area has covered half of its change from the first frame to the last."""
    area = (reference == LV).reshape(len(reference), -1).sum(axis=1).astype(float)
    target = (area[0] + area[-1]) / 2
    shrinking = area[-1] < area[0]
    for index, value in enumerate(area):
        if (value <= target) if shrinking else (value >= target):
            return index
    return len(area) - 1


def chart(path: Path, name: str, result: dict[str, Any], reference: dict[str, np.ndarray]) -> None:
    frames = np.arange(len(result["score"]))
    figure, axis = plt.subplots(figsize=(8, 3.2))
    motion = reference["motion"] / reference["motion"].sum() if reference["motion"].sum() else reference["motion"]
    appearance = reference["appearance"] / reference["appearance"].sum() if reference["appearance"].sum() else reference["appearance"]
    axis.plot(frames, result["score"], "o-", color="black", label="change score (API)")
    axis.plot(frames, motion, "--", color="tab:blue", label="motion share")
    axis.plot(frames, appearance, "--", color="tab:orange", label="appearance share (1 - SSIM)")
    axis.plot(frames, reference["mad"], ":", color="grey", label="LLD 3.2 mean absolute difference")
    for anchor in result["proposed"]:
        axis.axvline(anchor, color="tab:green", alpha=0.6)
    axis.axvline(result["lv_halfway"], color="tab:red", linestyle="-.", alpha=0.7, label="LV area halfway ED to ES")
    axis.set(xlabel="frame (green: proposed anchors)", ylabel="share of the loop's change", title=name, xlim=(-0.5, len(frames) - 0.5))
    axis.xaxis.set_major_locator(MaxNLocator(integer=True))
    axis.legend(fontsize=7, loc="upper right")
    axis.grid(alpha=0.3)
    figure.tight_layout()
    figure.savefig(path, dpi=110)
    plt.close(figure)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--patients", nargs=2, type=int, default=[451, 455], metavar=("FIRST", "LAST"))
    parser.add_argument("--views", nargs="+", default=list(camus.VIEWS), choices=camus.VIEWS)
    parser.add_argument("--url", default="http://localhost:5278")
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "anchor_check")
    args = parser.parse_args()

    manager = sign_in(args.url, "manager", "Manager")
    annotator = sign_in(args.url, "annotator", "Annotator")
    dataset = check(manager.post("/api/datasets", json={"name": f"Anchor check {time.strftime('%Y-%m-%d %H:%M:%S')}"}), 201)
    loops = []
    for number in range(args.patients[0], args.patients[1] + 1):
        patient = camus.patient_id(number)
        for view in args.views:
            path = args.root / patient / f"{patient}_{view}_half_sequence.nii.gz"
            loop = check(manager.post(f"/api/datasets/{dataset['id']}/cine-loops",
                                      files=[("files", (path.name, path.read_bytes(), "application/gzip"))]), 201)
            loops.append((patient, view, loop))
    users = {u["username"]: u["id"] for u in check(manager.get("/api/users"), 200)}
    check(manager.post("/api/tasks", json={
        "datasetId": dataset["id"], "name": "Anchor check", "targetStructure": "LVCavity", "annotationType": "Mask",
        "annotatorId": users["annotator"], "reviewerId": users["reviewer"], "loopIds": [loop["id"] for _, _, loop in loops],
    }), 201)

    args.out.mkdir(parents=True, exist_ok=True)
    results, failures = [], []
    for patient, view, loop in loops:
        name = f"{patient} {view}"
        started = time.perf_counter()
        proposal = check(annotator.get(f"/api/cine-loops/{loop['id']}/anchor-proposal"), 200)
        seconds = time.perf_counter() - started
        frames = []
        for index in range(loop["frameCount"]):
            response = annotator.get(f"/api/cine-loops/{loop['id']}/frames/{index}/image")
            frames.append(cv2.imdecode(np.frombuffer(response.content, np.uint8), cv2.IMREAD_GRAYSCALE))
        reference = reference_scores(frames)
        api_scores = [f["score"] for f in proposal["frames"]]
        difference = float(np.abs(np.array(api_scores) - reference["score"]).max())
        if difference > 1e-6:
            failures.append(f"{name}: change scores differ from the reference by {difference:.2e}")
        if propose(api_scores) != proposal["proposed"]:
            failures.append(f"{name}: this script's copy of the rule gives {propose(api_scores)}, the API {proposal['proposed']}")
        proposed = proposal["proposed"]
        if proposed[0] != 0 or proposed[-1] != loop["frameCount"] - 1 or len(proposed) > proposal["maxAnchors"]:
            failures.append(f"{name}: proposal {proposed} breaks the rules")
        _, labels = camus.load_sequence(patient, view, args.root)
        halfway = lv_halfway(labels) if labels is not None else -1
        extra = [a for a in proposed[1:-1]]
        rho = spearmanr(reference["motion"][1:], reference["appearance"][1:]).statistic  # pyright: ignore[reportAttributeAccessIssue]
        result = {
            "loop": name, "frames": loop["frameCount"], "proposed": proposed, "extra": extra, "max_anchors": proposal["maxAnchors"],
            "shares": [round(i["share"], 3) for i in proposal["intervals"]], "mad_proposed": propose(list(reference["mad"])),
            "lv_halfway": halfway, "nearest_extra_to_lv_halfway": min((abs(a - halfway) for a in extra), default=None),
            "spearman_motion_appearance": round(float(rho), 3), "seconds": round(seconds, 3), "score": api_scores,
            "max_difference": difference,
        }
        results.append(result)
        chart(args.out / f"{patient}_{view}.png", name, result, reference)
        print(f"{name}: {loop['frameCount']} frames, anchors {proposed} (max {proposal['maxAnchors']}), shares {result['shares']}, "
              f"MAD {result['mad_proposed']}, LV halfway {halfway}, rho {result['spearman_motion_appearance']}, {seconds:.2f} s")

    (args.out / "results.json").write_text(json.dumps(results, indent=2))
    report = write_report(args.out, results, failures)
    print(f"\nreport: {report}")
    if failures:
        print("FAILED:\n  " + "\n  ".join(failures))
        sys.exit(1)
    print(f"all checks passed: {len(results)} loops, scores match the reference, proposals follow the rule")


def write_report(out: Path, results: list[dict[str, Any]], failures: list[str]) -> Path:
    at_cap = sum(len(r["proposed"]) == r["max_anchors"] for r in results)
    same_as_mad = sum(r["proposed"] == r["mad_proposed"] for r in results)
    distances = [r["nearest_extra_to_lv_halfway"] for r in results if r["nearest_extra_to_lv_halfway"] is not None]
    seconds = [r["seconds"] for r in results]
    peaks = [max(r["score"][1:]) / float(np.mean(r["score"][1:])) for r in results]
    spreads = [float(np.std(r["score"][1:]) / np.mean(r["score"][1:])) for r in results]
    middles = sum(abs(r["lv_halfway"] - (r["frames"] - 1) / 2) <= 1 for r in results)
    lines = [
        "# Anchor proposal on CAMUS loops (Milestone M7)",
        "",
        f"Run {time.strftime('%Y-%m-%d %H:%M')}. {len(results)} loops (half sequences, ED to ES). Change score: per frame, the "
        "equal-weight mean of its share of the loop's Farneback motion and of its 1 - SSIM change, on frames shrunk to "
        "128 x 128 and blurred. Rule (LLD 3.2): the first and last frames, then an extra anchor where half the change of "
        "a stretch holding more than 25% of it has built up, within 20% of the frames.",
        "",
        f"- Anchors per loop: {min(len(r['proposed']) for r in results)} to {max(len(r['proposed']) for r in results)}; "
        f"{at_cap} of {len(results)} loops reach the 20% cap (a loop under 15 frames allows no extra anchor).",
        f"- The LLD 3.2 score (mean absolute difference) proposes the same anchors in {same_as_mad} of {len(results)} loops.",
        f"- The extra anchor nearest the frame where the LV cavity area is halfway between ED and ES is "
        f"{np.median(distances):.0f} frames away (median; {min(distances)} to {max(distances)})." if distances else "- No extra anchors.",
        f"- The change is spread almost evenly over each loop: the largest frame score is {min(peaks):.2f} to {max(peaks):.2f} "
        f"times the mean (coefficient of variation {min(spreads):.2f} to {max(spreads):.2f}). So half of a stretch's change "
        f"builds up near its middle and the proposal is close to evenly spaced anchors. The LV area is halfway within one "
        f"frame of the loop's middle in {middles} of {len(results)} loops, so its agreement with the anchors says little on its own.",
        f"- Motion and appearance agree: Spearman {np.median([r['spearman_motion_appearance'] for r in results]):.2f} (median, "
        f"{min(r['spearman_motion_appearance'] for r in results):.2f} to {max(r['spearman_motion_appearance'] for r in results):.2f}).",
        f"- Time per proposal through the API: {np.median(seconds):.2f} s (median; {min(seconds):.2f} to {max(seconds):.2f}).",
        f"- Checks: {'all passed (scores match the reference to within 1e-6; the rule is followed)' if not failures else 'FAILED: ' + '; '.join(failures)}",
        "",
        "| Loop | Frames | Proposed anchors | Where (fraction of the loop) | Share of change per stretch | LLD 3.2 score proposes | LV area halfway | Spearman motion/appearance |",
        "|---|---|---|---|---|---|---|---|",
    ]
    for r in results:
        where = ", ".join(f"{a / (r['frames'] - 1):.2f}" for a in r["proposed"])
        lines.append(f"| {r['loop']} | {r['frames']} | {r['proposed']} | {where} | {r['shares']} | {r['mad_proposed']} | "
                     f"{r['lv_halfway']} | {r['spearman_motion_appearance']:.2f} |")
    lines += ["", "## Charts", ""]
    lines += [f"![{r['loop']}]({r['loop'].replace(' ', '_')}.png)" for r in results]
    path = out / "report.md"
    path.write_text("\n".join(lines) + "\n")
    return path


if __name__ == "__main__":
    main()
