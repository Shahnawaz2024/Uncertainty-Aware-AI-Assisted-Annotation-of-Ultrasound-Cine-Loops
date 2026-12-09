"""Where should the anchors go? Anchor placements compared on every CAMUS validation and test loop, random ones too.

    python services/inference/scripts/anchor_placement_eval.py                 # validation and test, all 200 loops
    python services/inference/scripts/anchor_placement_eval.py --limit 2       # a quick check on 2 patients per split

So far every result used the CAMUS ED and ES frames, the first and last frames of a half cycle, as the only anchors.
This script asks how propagation behaves when the anchors are elsewhere, and which rule for placing them works best.
For each loop and structure it places k = 2, 3 or 4 anchors with each strategy, propagates the rest as the service
does, and scores every propagated frame.

Strategies (anchor frames of an n-frame loop; frame 0 is ED and frame n-1 is ES):
  ends       the first and last frames, and for k > 2 frames evenly spaced between them (today's fixed anchors)
  proposal   the app's proposal before DECISIONS 36 (2026-12-09): the ends plus a frame where half the change of a stretch holding over 25% of
             the loop's change has built up, while the anchors stay within 20% of the frames (AnchorProposal.Propose).
             It chooses its own k, reported under k = its anchor count
  random     k distinct frames drawn at random, anywhere; 5 draws per loop (seeded)
  even       the middles of k equal parts of the loop, so the outer frames are not anchors
  change     like even, but the parts hold equal shares of the loop's image change (the change score of the service)
  uncertain  the k frames where the U-Net is least sure of this structure (highest U), at least n / 2k frames apart
  adaptive   the ends, then repeatedly the propagated frame with the lowest R (a frame the app would flag first) is
             added as the next anchor, until there are k

Propagation is the service's: between two anchors both tracks, fused with the U-Net, largest region, A = Dice of the
two tracks (temporal.fuse_masks). Frames outside the outer anchors can only be tracked from one side: the mask is that
track (the U-Net mask if the track is lost), largest region, and there is no A, so R = 1 - U (DECISIONS 33). The stretch
rule of DECISIONS 34 applies: a stretch scored with A is flagged as a whole when any frame in it is below 0.80;
one-sided frames are flagged one by one. An empty mask scores R = 0.

Anchors take the CAMUS reference mask of their frame. Only ED and ES have expert masks; the frames in between have
masks of undocumented origin (DECISIONS, "The in-between reference masks"), and Dice is measured against them too.

Chosen on validation (patients 401-450), reported on test (451-500); the rule was fixed before any result existed:
effort = anchors + flagged frames per loop and structure. For each k, the strategy with the lowest effort among those
that leave no more bad frames (Dice < 0.80) unflagged than `ends`, with mean Dice as the tie-break. Random placements
are reported for robustness, not chosen.

Each patient is saved under patients/ when done, so a rerun resumes. Writes frames.csv, summary.json and summary.md.
"""

import argparse
import csv
import ctypes
import json
import os
import statistics
import time
from collections import defaultdict
from pathlib import Path

import cv2
import numpy as np

from ultrasound import camus

from echowave_inference.change import change_scores
from echowave_inference.config import DEFAULT_MODEL_PATH, REPO_ROOT
from echowave_inference.engine import UNET_CLASSES, UNetEngine, resolve_device
from echowave_inference.evaluation import clopper_pearson, patient_bootstrap
from echowave_inference.quality import contour_uncertainty
from echowave_inference.temporal import bidirectional_masks, fuse_masks, largest_region

THRESHOLD = 0.80
STRUCTURES = {"LVCavity": 1, "Myocardium": 2, "LeftAtrium": 3}
BUDGETS = (2, 3, 4)
RANDOM_DRAWS = 5
STRATEGIES = ("ends", "proposal", "random", "even", "change", "uncertain", "adaptive")
FIELDS = ["split", "patient", "view", "structure", "strategy", "k", "draw", "anchors", "frames", "frame", "side",
          "dice", "agreement", "uncertainty", "r", "flagged", "edge_agreement"]


def dice(a: np.ndarray, b: np.ndarray) -> float:
    total = int(a.sum() + b.sum())
    return 1.0 if total == 0 else 2.0 * int(np.logical_and(a, b).sum()) / total


class Flows:
    """The dense optical flow between neighbouring frames, computed once per loop.

    Tracking a mask then only moves it along these flows, which gives exactly temporal.directional_masks (checked on
    the first loop) without recomputing the flow for every anchor placement."""

    def __init__(self, frames: np.ndarray) -> None:
        self.n, self.height, self.width = frames.shape
        scale = min(1.0, 256 / max(self.height, self.width))
        self.fw, self.fh = max(1, round(self.width * scale)), max(1, round(self.height * scale))
        small = [cv2.resize(f, (self.fw, self.fh), interpolation=cv2.INTER_AREA) for f in frames]
        self.grid_x, self.grid_y = np.meshgrid(np.arange(self.width, dtype=np.float32), np.arange(self.height, dtype=np.float32))
        farneback = (None, 0.5, 3, 21, 3, 5, 1.2, 0)
        # Frame i+1 samples frame i when moving forwards, and frame i samples frame i+1 when moving backwards.
        self.forward = [cv2.calcOpticalFlowFarneback(small[i + 1], small[i], *farneback) for i in range(self.n - 1)]  # pyright: ignore[reportCallIssue, reportArgumentType]
        self.backward = [cv2.calcOpticalFlowFarneback(small[i], small[i + 1], *farneback) for i in range(self.n - 1)]  # pyright: ignore[reportCallIssue, reportArgumentType]

    def _move(self, mask: np.ndarray, flow: np.ndarray) -> np.ndarray:
        flow = cv2.resize(flow, (self.width, self.height), interpolation=cv2.INTER_LINEAR)
        return cv2.remap(mask, self.grid_x + flow[..., 0] * (self.width / self.fw),
                         self.grid_y + flow[..., 1] * (self.height / self.fh), cv2.INTER_NEAREST)

    def track(self, anchor_mask: np.ndarray, start: int, stop: int) -> dict[int, np.ndarray]:
        """The anchor mask of frame `start` moved frame by frame to `stop` (either direction), start excluded."""
        mask, out, step = anchor_mask.astype(np.uint8), {}, 1 if stop > start else -1
        for i in range(start, stop, step):
            mask = self._move(mask, self.forward[i] if step == 1 else self.backward[i - 1])
            out[i + step] = mask.astype(bool)
        return out


def propagate(flows: Flows, anchors: list[int], reference: np.ndarray, unet: list[np.ndarray],
              entropy: list[np.ndarray | None]) -> dict[int, dict]:
    """Every non-anchor frame: mask, A (None one-sided), U, R, flag, Dice and the side it lies on."""
    n, results = flows.n, {}
    anchors = sorted(anchors)
    for a, b in zip(anchors, anchors[1:]):
        if b - a < 2:
            continue
        forward, backward = flows.track(reference[a], a, b - 1), flows.track(reference[b], b, a + 1)
        stretch = {}
        for i in range(a + 1, b):
            mask, agreement = fuse_masks(forward[i], backward[i], unet[i])
            stretch[i] = {"mask": mask, "agreement": agreement, "side": "between"}
        results.update(stretch)
    for start, stop in ((anchors[0], 0), (anchors[-1], n - 1)):
        if start == stop:
            continue
        for i, tracked in flows.track(reference[start], start, stop).items():
            mask = largest_region(tracked) if tracked.any() else largest_region(unet[i])
            results[i] = {"mask": mask, "agreement": None, "side": "edge", "edge_agreement": dice(tracked, unet[i])}
    for i, r in results.items():
        mask = r["mask"]
        u = None if entropy[i] is None or not mask.any() else contour_uncertainty(entropy[i], mask, UNET_CLASSES)
        r["uncertainty"] = u
        if not mask.any():
            r["r"] = 0.0
        elif r["agreement"] is not None:
            r["r"] = r["agreement"]  # w = 0: R = A when A exists
        else:
            r["r"] = None if u is None else 1.0 - u
        r["flagged"] = r["r"] is None or r["r"] < THRESHOLD
        r["dice"] = dice(mask, reference[i])
    for a, b in zip(anchors, anchors[1:]):  # DECISIONS 34: a stretch scored with A is flagged as a whole
        inner = [results[i] for i in range(a + 1, b)]
        if any(r["flagged"] for r in inner):
            for r in inner:
                r["flagged"] = True
    return results


def proposal(scores: np.ndarray) -> list[int]:
    """AnchorProposal.Propose of the backend, ported line by line."""
    n = len(scores)
    change = lambda a, b: float(scores[a + 1:b + 1].sum())  # noqa: E731
    anchors, total, limit = {0, n - 1}, change(0, n - 1), max(2, n // 5)
    while len(anchors) < limit and total > 0:
        ordered = sorted(anchors)
        candidates = [(a, b) for a, b in zip(ordered, ordered[1:]) if b - a >= 2 and change(a, b) > 0.25 * total]
        if not candidates:
            break
        a, b = sorted(candidates, key=lambda ab: (-change(*ab), ab[0]))[0]
        half, built, chosen = change(a, b) / 2, 0.0, b - 1
        for f in range(a + 1, b):
            built += scores[f]
            if built >= half:
                chosen = f
                break
        anchors.add(chosen)
    return sorted(anchors)


def ends(n: int, k: int) -> list[int]:
    return sorted({round(j * (n - 1) / (k - 1)) for j in range(k)})


def even(n: int, k: int) -> list[int]:
    return sorted({min(n - 1, int((2 * j + 1) * n / (2 * k))) for j in range(k)})


def by_change(scores: np.ndarray, k: int) -> list[int]:
    """The frames where the cumulative change crosses the middles of k equal shares."""
    built = np.cumsum(scores)
    if built[-1] <= 0:
        return even(len(scores), k)
    built = built / built[-1]
    picks = [int(np.searchsorted(built, (2 * j + 1) / (2 * k))) for j in range(k)]
    out: list[int] = []
    for p in picks:  # keep them distinct and in order
        p = min(max(p, out[-1] + 1 if out else 0), len(scores) - 1)
        out.append(p)
    return sorted(set(out))


def uncertain(u: list[float | None], k: int) -> list[int]:
    n, gap = len(u), max(1, len(u) // (2 * k))
    order = sorted(range(n), key=lambda i: -(value if (value := u[i]) is not None else 2.0))  # no contour: least sure of all
    out: list[int] = []
    for i in order:
        if all(abs(i - j) >= gap for j in out):
            out.append(i)
        if len(out) == k:
            break
    return sorted(out)


def check_tracking(flows: Flows, frames: np.ndarray, reference: np.ndarray) -> None:
    """The cached-flow tracking must give exactly what the service's tracking gives."""
    n = len(frames)
    expected = bidirectional_masks(list(frames), {0: reference[0].astype(np.uint8), n - 1: reference[-1].astype(np.uint8)})
    forward, backward = flows.track(reference[0], 0, n - 2), flows.track(reference[-1], n - 1, 1)
    for i, (f, b) in expected.items():
        if not (np.array_equal(f, forward[i]) and np.array_equal(b, backward[i])):
            raise AssertionError(f"cached-flow tracking differs from temporal.bidirectional_masks at frame {i}")


def score_loop(engine: UNetEngine, split: str, patient: str, view: str, root: Path, checked: list[bool]) -> list[dict]:
    frames, reference = camus.load_sequence(patient, view, root)
    assert reference is not None
    n = len(frames)
    flows = Flows(frames)
    passes = [engine.segment_all(frame, STRUCTURES.values()) for frame in frames]
    scores = change_scores(list(frames)).score
    rng = np.random.default_rng([int(patient[-4:]), camus.VIEWS.index(view)])
    random_sets = {k: [sorted(rng.choice(n, size=k, replace=False).tolist()) for _ in range(RANDOM_DRAWS)] for k in BUDGETS}
    rows = []
    for structure, label in STRUCTURES.items():
        truth = reference == label
        if not checked[0]:
            check_tracking(flows, frames, truth)
            checked[0] = True
        unet = [p[label].mask for p in passes]
        entropy = [p[label].entropy for p in passes]
        u = [p[label].uncertainty for p in passes]
        placements: list[tuple[str, int, int, list[int]]] = []
        for k in BUDGETS:
            placements += [("ends", k, 0, ends(n, k)), ("even", k, 0, even(n, k)), ("change", k, 0, by_change(scores, k)),
                           ("uncertain", k, 0, uncertain(u, k))]
            placements += [("random", k, d, anchors) for d, anchors in enumerate(random_sets[k])]
        proposed = proposal(scores)
        placements.append(("proposal", len(proposed), 0, proposed))
        anchors = ends(n, 2)
        results: dict[int, dict] = {}
        for k in BUDGETS:
            if k > 2:
                worst = min(results, key=lambda i: (results[i]["r"] if results[i]["r"] is not None else -1.0, i))
                anchors = sorted(anchors + [worst])
            results = propagate(flows, anchors, truth, unet, entropy)
            placements.append(("adaptive", k, 0, list(anchors)))
        for strategy, k, draw, anchors in placements:
            results = propagate(flows, anchors, truth, unet, entropy)
            for i, r in sorted(results.items()):
                rows.append({"split": split, "patient": patient, "view": view, "structure": structure,
                             "strategy": strategy, "k": k, "draw": draw, "anchors": " ".join(map(str, anchors)),
                             "frames": n, "frame": i, "side": r["side"], "dice": round(r["dice"], 5),
                             "agreement": None if r["agreement"] is None else round(r["agreement"], 5),
                             "uncertainty": None if r["uncertainty"] is None else round(r["uncertainty"], 5),
                             "r": None if r["r"] is None else round(r["r"], 5), "flagged": int(r["flagged"]),
                             "edge_agreement": None if r.get("edge_agreement") is None else round(r["edge_agreement"], 5)})
    return rows


def read_rows(path: Path) -> list[dict]:
    def value(key: str, text: str):
        if key in ("split", "patient", "view", "structure", "strategy", "anchors", "side"):
            return text
        if text == "":
            return None
        return float(text) if key in ("dice", "agreement", "uncertainty", "r", "edge_agreement") else int(text)
    with path.open(newline="") as file:
        return [{k: value(k, v) for k, v in row.items()} for row in csv.DictReader(file)]


def write_rows(path: Path, rows: list[dict]) -> None:
    temporary = path.with_suffix(".tmp")
    with temporary.open("w", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=FIELDS)
        writer.writeheader()
        writer.writerows(rows)
    os.replace(temporary, path)


def describe(rows: list[dict]) -> dict:
    """Per loop and structure: anchors and flagged frames (effort), Dice, bad frames and how many of them were flagged."""
    by_patient: dict[str, list[float]] = defaultdict(list)
    loops: dict[tuple, dict] = {}
    for r in rows:
        by_patient[r["patient"]].append(r["dice"])
        key = (r["patient"], r["view"], r["structure"], r["draw"])
        loop = loops.setdefault(key, {"anchors": len(r["anchors"].split()), "flagged": 0})
        loop["flagged"] += r["flagged"]
        # The alternative for one-sided frames: R = Dice of the track and the U-Net mask instead of 1 - U
        loop["flagged_alt"] = loop.get("flagged_alt", 0) + flag_alt(r)
    mean, low, high = patient_bootstrap(by_patient)
    bad = [r for r in rows if r["dice"] < THRESHOLD]
    caught = sum(r["flagged"] for r in bad)
    effort = [loop["anchors"] + loop["flagged"] for loop in loops.values()]
    effort_alt = [loop["anchors"] + loop["flagged_alt"] for loop in loops.values()]
    edge = [r for r in rows if r["side"] == "edge"]
    return {"loops": len(loops), "frames": len(rows), "dice": mean, "dice_low": low, "dice_high": high,
            "bad": len(bad), "bad_patients": len({r["patient"] for r in bad}), "caught": caught,
            "caught_low": (clopper_pearson(caught, len(bad)) or (None, None))[0],
            "missed": len(bad) - caught, "flagged_share": sum(r["flagged"] for r in rows) / len(rows),
            "anchors_per_loop": statistics.fmean(loop["anchors"] for loop in loops.values()),
            "effort_per_loop": statistics.fmean(effort), "edge_frames": len(edge),
            "edge_dice": statistics.fmean(r["dice"] for r in edge) if edge else None,
            "edge_flagged": sum(r["flagged"] for r in edge), "edge_flagged_alt": sum(flag_alt(r) for r in edge),
            "effort_alt": statistics.fmean(effort_alt), "missed_alt": sum(1 for r in bad if not flag_alt(r))}


def flag_alt(r: dict) -> int:
    if r["side"] != "edge":
        return r["flagged"]
    return int(r["edge_agreement"] is None or r["edge_agreement"] < THRESHOLD )


def summarise(rows: list[dict]) -> dict:
    groups: dict[tuple, list[dict]] = defaultdict(list)
    for r in rows:
        groups[(r["split"], r["strategy"], r["k"], r["structure"])].append(r)
        groups[(r["split"], r["strategy"], r["k"], "All")].append(r)
    return {"|".join(map(str, key)): describe(group) for key, group in sorted(groups.items())}


def choose(summary: dict) -> dict[int, str]:
    """The rule fixed in the docstring, on validation over all structures."""
    chosen = {}
    for k in BUDGETS:
        base = summary.get(f"val|ends|{k}|All")
        if base is None:
            continue
        candidates = [(s, summary[f"val|{s}|{k}|All"]) for s in STRATEGIES
                      if s not in ("random", "proposal") and f"val|{s}|{k}|All" in summary]
        allowed = [(s, d) for s, d in candidates if d["missed"] <= base["missed"]]
        chosen[k] = min(allowed, key=lambda sd: (sd[1]["effort_per_loop"], -sd[1]["dice"]))[0]
    return chosen


def report(summary: dict, chosen: dict[int, str], splits: list[str]) -> list[str]:
    lines = ["# Anchor placement on CAMUS loops", "",
             "Every validation and test loop, three structures each. Effort = anchors drawn + frames flagged for the "
             "reviewer, per loop and structure. Dice of the propagated frames against the CAMUS masks (only ED and ES "
             "are expert masks), mean with a 95% interval from resampling patients. Bad = Dice below 0.80; missed = bad "
             "and not flagged. Random: 5 draws per loop. `proposal` is the app's current suggestion with its own k, so "
             "its rows hold only the loops where it chose that k. One-sided frames (outside the outer anchors) have no A; "
             "the production rule scores them R = 1 - U, the last two columns score them with the Dice of their track "
             "and the U-Net mask instead (exploratory).", "",
             "Chosen on validation (lowest effort that misses no more bad frames than `ends`): "
             + ", ".join(f"k = {k}: **{s}**" for k, s in chosen.items()), ""]
    for split in splits:
        lines += [f"## {'Validation (401-450)' if split == 'val' else 'Test (451-500)'}, all structures", "",
                  "| Strategy | k | Anchors | Effort per loop | Flagged | Mean Dice | Bad (patients) | Missed | One-sided frames (Dice) | One-sided flagged: 1 - U / track-U-Net Dice | Effort, missed with track-U-Net Dice |",
                  "|---|---|---|---|---|---|---|---|---|---|---|"]
        for k in sorted({int(key.split("|")[2]) for key in summary if key.startswith(split + "|")}):
            for s in STRATEGIES:
                d = summary.get(f"{split}|{s}|{k}|All")
                if d is None:
                    continue
                edge = f"{d['edge_frames']} ({d['edge_dice']:.3f})" if d["edge_frames"] else "0"
                name = f"**{s}**" if chosen.get(k) == s else s
                lines.append(f"| {name} | {k} | {d['anchors_per_loop']:.1f} | {d['effort_per_loop']:.2f} | "
                             f"{100 * d['flagged_share']:.1f}% | {d['dice']:.3f} ({d['dice_low']:.3f}-{d['dice_high']:.3f}) | "
                             f"{d['bad']} ({d['bad_patients']}) | {d['missed']} | {edge} | {d['edge_flagged']} / {d['edge_flagged_alt']} | "
                             f"{d['effort_alt']:.2f}, {d['missed_alt']} |")
        lines.append("")
        lines += [f"### {split}: by structure (k = 3)", "", "| Strategy | Structure | Effort | Flagged | Mean Dice | Bad | Missed |",
                  "|---|---|---|---|---|---|---|"]
        for s in STRATEGIES:
            for structure in STRUCTURES:
                d = summary.get(f"{split}|{s}|3|{structure}")
                if d:
                    lines.append(f"| {s} | {structure} | {d['effort_per_loop']:.2f} | {100 * d['flagged_share']:.1f}% | "
                                 f"{d['dice']:.3f} | {d['bad']} | {d['missed']} |")
        lines.append("")
    return lines


def keep_awake() -> None:
    if os.name == "nt":  # ES_CONTINUOUS | ES_SYSTEM_REQUIRED: no sleep while the run lasts
        ctypes.windll.kernel32.SetThreadExecutionState(0x80000000 | 0x00000001)  # pyright: ignore[reportAttributeAccessIssue]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPO_ROOT / "data" / "camus" / "database_nifti")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "anchor_placement")
    parser.add_argument("--splits", nargs="+", default=["val", "test"], choices=["val", "test"])
    parser.add_argument("--limit", type=int, help="only the first N patients of each split (a quick check, not cached)")
    args = parser.parse_args()
    keep_awake()
    engine = UNetEngine(args.model, "camus-unet", resolve_device("auto"), mc_samples=10, seed=0)
    cache = args.out / ("patients" if args.limit is None else "patients_check")
    cache.mkdir(parents=True, exist_ok=True)
    rows, checked, began = [], [False], time.perf_counter()
    for split in args.splits:
        patients = camus.split_patients(split)[:args.limit]
        for number, patient in enumerate(patients, 1):
            saved = cache / f"{split}_{patient}.csv"
            if saved.exists():
                rows += read_rows(saved)
                continue
            patient_rows = []
            for view in camus.VIEWS:
                patient_rows += score_loop(engine, split, patient, view, args.root, checked)
            write_rows(saved, patient_rows)
            rows += patient_rows
            print(f"{split} {number}/{len(patients)} {patient} ({time.perf_counter() - began:.0f} s)", flush=True)
    write_rows(args.out / "frames.csv", rows)
    summary = summarise(rows)
    chosen = choose(summary)
    (args.out / "summary.json").write_text(json.dumps({"chosen": chosen, "groups": summary}, indent=1), encoding="utf-8")
    (args.out / "summary.md").write_text("\n".join(report(summary, chosen, args.splits)), encoding="utf-8")
    print("\n".join(report(summary, chosen, args.splits)))


if __name__ == "__main__":
    main()
