# CLAUDE.md

Guidance for Claude Code sessions in this repo. Keep it under about 150 lines and update it after each milestone.

## Project

EchoWave (Team 1, Woosong University capstone with Samsung R&D Institute Bangladesh): the
**AI-Based Efficient Annotation Platform for Ultrasound**. An Annotator draws one structure (LV cavity,
myocardium or left atrium) on a few anchor frames of an echocardiography cine loop. A model fills in the
frames between them and every propagated frame gets a reliability score R. The Expert Reviewer checks only
the frames below the threshold, accepts or corrects them, and approves the loop. Only approved sets can be
exported. Roles: Manager, Annotator, Expert Reviewer.

Design source of truth: the LLD, `docs/design/EchoWave_Low_Level_Design.md` (converted from
`Claude outputs/EchoWave_Low_Level_Design.docx`). Test cases: `docs/design/EchoWave_Test_Case_Specifications.md`.

## Repo map

| Path | What it is |
|---|---|
| `src/ultrasound/` | CAMUS U-Net: `camus.py` (loading, `SPLITS`), preprocessing (256 × 256), `model.py`, `postprocess.py`, `metrics.py`, `inference.py` (`best_device`, `load_model`, `predict`), `train.py`, `evaluate.py` |
| `tests/test_ultrasound.py` | ML tests (some read the CAMUS data) |
| `models/camus_unet.pt` | Trained U-Net (git-ignored). Test Dice: LV cavity 0.939, myocardium 0.886, left atrium 0.891 |
| `outputs/` | Evaluation results (git-ignored) |
| `data/camus/database_nifti/` | CAMUS, 500 patients; `*_half_sequence.nii.gz` + `_gt` have a mask on every frame |
| `data/pocus_covid19_ultrasound/`, `third_party/echonet-dynamic/` | Other datasets and reference code, unused by the platform |
| `docs/design/` | LLD and test spec in Markdown, with their figures |
| `services/inference/` | FastAPI inference service (M1): `echowave_inference/` (config, images, quality, engine, app), `tests/`, `scripts/` (`propagate_camus.py`, `calibrate_threshold.py`); settings in a git-ignored `.env` |
| `backend/` | `EchoWave.sln` (.NET 10): `src/EchoWave.Domain` (entities, rules), `.Application` (`IPropagationService`), `.Infrastructure` (empty until M3), `.Api` (no endpoints until M4), `tests/EchoWave.Tests` (xUnit) |
| `docs/design/DECISIONS.md` | Decisions taken where the LLD was silent, the open question for M3, the U calibration finding |
| `src/shared_workspace/`, `tests/test_reservation_service.py`, `docs/REQUIREMENTS.md`, top half of `README.md`, project name in `pyproject.toml` | Starter-template leftovers. Cleanup is proposed; do not delete without the user's OK |
| `Claude outputs/` | Untracked: original .docx files and the backend brief |

## Environment (macOS 26, Apple M5)

- Python 3.14 venv at `.venv`. Anaconda (`/opt/anaconda3`) is first on PATH; never use its `python`.
  Use `.venv/bin/python` or `source .venv/bin/activate`, and run from the repo root.
- PyTorch 2.15 sees MPS (no CUDA). pytest 9 runs every test; Starlette's test client uses httpx2 (not httpx).
- `ultrasound` and `echowave_inference` are editable installs (`pip install -e . -e services/inference`).
- .NET SDK 10.0.404 in `~/.dotnet`, **not on PATH** (the user may add `DOTNET_ROOT` and PATH lines to
  `~/.zshrc`; Claude must not edit that file). Call `~/.dotnet/dotnet` with
  `DOTNET_ROOT=$HOME/.dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`.
- Not installed (checked 2026-11-12): PostgreSQL, Docker, Homebrew, git-lfs. pandoc 2.12 comes from Anaconda.
- The shell is zsh: an unmatched glob is an error, and `$var:r` is a modifier, so write `${var}`.

## How to run

```bash
.venv/bin/python -m pytest                                              # all tests (74); CAMUS ones skip without data/model
.venv/bin/python -m ultrasound.evaluate                                 # test-set Dice/IoU -> outputs/
.venv/bin/python -m ultrasound.train --epochs 40 --out models/new.pt    # refuses to overwrite without --overwrite
.venv/bin/python -m echowave_inference                                  # inference service on 127.0.0.1:8000
.venv/bin/python services/inference/scripts/propagate_camus.py --patient patient0451 --view 4CH --structure all
```

The service reads `services/inference/.env` (copy `.env.example`; the key needs 16+ characters). Start it in the
background before the script; stop it afterwards. `calibrate_threshold.py` takes about 10 minutes (`--limit 1` for a check).

```bash
cd backend && ~/.dotnet/dotnet build EchoWave.sln && ~/.dotnet/dotnet test EchoWave.sln   # 96 domain tests
```

## Rules

1. Plan first. One milestone at a time; stop after each with what changed, how to run it and how to test it.
2. Work on `feature/backend-skeleton`. Small commits with clear messages. Never commit to `main`.
   Do not push or open pull requests unless the user asks.
3. Never add, move or delete anything under `data/`. Never commit datasets, models or outputs.
   `data/` is in this branch's git history and is **not** git-ignored, so never run `git add -A` or `git add .`;
   stage explicit paths. Do not rewrite history or try to fix it; the team decides.
4. Do not change how `src/ultrasound/` behaves; import from it. A small helper there needs a test and a note
   to the user. All existing tests must keep passing.
5. Ask before installing system software (.NET SDK, PostgreSQL, Docker, Homebrew packages). Python packages
   go into `.venv` and into a requirements file.
6. Follow the LLD. If something is unclear or looks wrong, ask instead of inventing a different design.
7. No secrets in the repo: placeholders in `appsettings.Development.json` and `.env.example`; real values in
   `dotnet user-secrets` or a git-ignored `.env`.
8. Do not connect to, configure or write code for the school GPU server (JupyterHub) yet. Keep the inference
   service URL in configuration.
9. After each milestone, update this file and the matching part of `README.md`.

## Design rules (from the LLD)

**Architecture.** ASP.NET Core Web API (.NET 10; the LLD says .NET 8, out of support since 2026-11-10) in four projects:
Api (controllers), Application (services and interfaces), Domain (entities and rules), Infrastructure
(EF Core with PostgreSQL 16, file storage, Python client, background worker), plus `EchoWave.Tests` (xUnit).
The WPF client (later, on Windows) talks only to the API: REST/JSON under `/api` with a JWT bearer token.
Long work returns 202 with a job id. Errors are `{ code, message, details }` (LLD 11.1, E01 to E10).

**Python inference service.** FastAPI, reachable only from the API, protected by a service key header, one
request at a time. It owns no data and shares no folder with the API: the API sends frames and trusted masks
in the request and gets masks, U and A back; only the API writes to storage.
- `GET /v1/health`: model, version, device, ready.
- `POST /v1/propagate`: multipart with the interval's frames (PNG), trusted masks (PNG, with frame indices)
  and JSON parameters (start, end, target structure, model id).
- `POST /v1/decode`: NIfTI in, PNG frames out.
- The model loads once at start-up, on CUDA, else MPS, else CPU. For now the CAMUS U-Net segments each frame
  on its own and returns trusted masks unchanged; A is null. SAM 2/MedSAM2 come later behind the same endpoint.
- The API passes a request id that the Python service logs (with model, device and time per interval).

**Masks and storage.** 8-bit, one-channel PNG at frame size: 0 background, 255 the task's structure.
CAMUS: `binary = (label == k) * 255` with k = 1 LV cavity, 2 myocardium, 3 left atrium. Layout under
`{ArtifactRoot}/loops/{loopId}/`: `source/` (read-only), `frames/000000.png`, `masks/{frame}/r0001.png`
(never changed), `jobs/{jobId}/`, `versions/v{n}/manifest.json`. Write each file under a temporary name and
rename it before its database row commits.

**Quality.** U = mean of H / log K (H = -Σ p log p; K = 4 for the U-Net, 2 for SAM 2) over a band 3 px either
side of the predicted contour; for the U-Net, p is the mean of 10 MC-dropout passes. A = Dice of the forward
and backward masks. R = w(1 - U) + (1 - w)A with w = 0.5; no A: R = 1 - U; no U: R = A; neither: no R and
the frame is always flagged; empty mask: R = 0. Flag when R < threshold (strictly). The threshold starts at
0.80, is stored per dataset and target structure, and a task may override it. Reasons: High uncertainty or
Low agreement (the weaker part), Agreement unavailable, Uncertainty unavailable, Score unavailable.
Test values: U 0.10 and A 0.66 give R 0.78; without A, R 0.90; at 0.80, R 0.79 is flagged, 0.80 and 0.85 are not.

**Loop states and versions.** NotStarted → InProgress → UnderReview → ReturnedForCorrection (→ InProgress)
or Approved. Submit writes Submitted vN, a complete read-only snapshot. Reviewer corrections and re-propagated
masks are review revisions linked to vN; vN never changes. Return writes no version; the reviewer's
corrections are copied into the working set as trusted frames. Approve writes Approved vN+1 = vN plus the
review revisions. Numbers count up per loop (v1 submitted, v2 resubmitted, v3 approved).

**Review and re-propagation.** Trusted frames are the anchors plus accepted or corrected frames; propagation
never overwrites them. Rejecting frame f re-propagates from the nearest trusted frame before f to the nearest
after it; only untrusted frames inside are regenerated and earlier decisions stay valid. f is recorded as
Re-propagated and returns to the queue; regenerated frames below the threshold join the queue in score order.
A failed or cancelled run changes nothing. RC03: trusted 4 and 14, reject 8 → regenerate 5 to 13 only.

**Anchors.** The first and last frames are always anchors (minimum 2); a proposal stays within 20% of the frames.

## Milestones (this phase)

- M1 Python inference service: **done** (2026-11-12). Test-split mean Dice of propagated frames: LV 0.934,
  myocardium 0.878, LA 0.891. Calibration: U is a weak error signal; thresholds stay 0.80 (see DECISIONS.md).
- M2 .NET solution and domain rules: **done** (2026-11-12), 96 xUnit tests. Where the LLD was silent, the user
  said "whatever is better"; the choices are in `docs/design/DECISIONS.md`.
- M3 EF Core, migration, file store, Python client, job worker: needs PostgreSQL 16 (ask how to run it) and a
  decision on mask revision paths (DECISIONS.md). M4 first API slice (sign-in, dataset, task, upload, anchors,
  propagation, frame results).
- Not in this phase: WPF client, review/approval/export endpoints, SAM 2, ONNX, the school server, deployment.
