# CLAUDE.md

Guidance for Claude Code sessions in this repo. Keep it under about 150 lines and update it after each milestone.

## Project

EchoWave (Team 1, Woosong University capstone with Samsung R&D Institute Bangladesh): the
**AI-Based Efficient Annotation Platform for Ultrasound**. An Annotator draws one structure (LV cavity,
myocardium or left atrium) on a few anchor frames of an echocardiography cine loop. A model fills in the
frames between them and every propagated frame gets a reliability score R. The Expert Reviewer checks only
the frames below the threshold, accepts or corrects them, and approves the loop. Only approved sets can be
exported. Roles: Manager, Annotator, Expert Reviewer.

Design source of truth: the LLD, `docs/design/EchoWave_Low_Level_Design.md`. Test cases:
`docs/design/EchoWave_Test_Case_Specifications.md`. Choices made where the LLD was silent, what is not built yet and
the uncertainty calibration result: `docs/design/DECISIONS.md`.

## Repo map

| Path | What it is |
|---|---|
| `src/ultrasound/` | CAMUS U-Net: `camus.py` (`read_nifti`, `load_sequence`, `SPLITS`), preprocessing, model, post-processing, metrics, `inference.py`, `train.py`, `evaluate.py` |
| `tests/` | Tests of `src/ultrasound` (some read the CAMUS data) |
| `models/camus_unet.pt`, `outputs/` | Trained U-Net (test Dice LV 0.939, myocardium 0.886, LA 0.891) and results; git-ignored |
| `data/camus/database_nifti/` | CAMUS, 500 patients; half-sequences with a reference mask on every frame |
| `services/inference/` | FastAPI inference service (`echowave_inference/`), its tests, `scripts/propagate_camus.py` and `scripts/calibrate_threshold.py`; settings in a git-ignored `.env` |
| `backend/EchoWave.sln` | .NET 10: `src/EchoWave.Domain` (entities, rules), `.Application` (services, job runner), `.Infrastructure` (EF Core, file store, inference client, worker, migrations), `.Api` (controllers, JWT), `tests/EchoWave.Tests` |
| `backend/scripts/` | `run_camus_loop.py` (whole API path on one CAMUS loop), `dev-db.sh` (local PostgreSQL) |
| `docs/` | Design documents, decisions, team workflow |
| `Claude outputs/` | Untracked: original .docx files and the backend brief |

## Environment (macOS 26, Apple M5)

- Python 3.14 venv at `.venv`. Anaconda (`/opt/anaconda3`) is first on PATH; never use its `python`.
  `echowave` (src/) and `echowave_inference` are editable installs. pytest 9; Starlette's test client uses httpx2.
- PyTorch 2.15 sees MPS (no CUDA).
- .NET SDK 10.0.404 and runtime 10.0.15 in `~/.dotnet`, not on the user's shell PATH (Claude may not edit
  `~/.zshrc`; VS Code terminals get it from `.vscode/settings.json`). Call `~/.dotnet/dotnet` with
  `DOTNET_ROOT=$HOME/.dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`. NuGet now offers .NET 11 packages: pin
  Microsoft packages to 10.0.x (10.0.15). `dotnet-ef` 10.0.15 is a local tool (`backend/dotnet-tools.json`).
- PostgreSQL 16.15 from conda-forge in `~/.echowave/postgresql`, data in `~/.echowave/pgdata16`, localhost:5432,
  databases `echowave` and `echowave_test` (role `echowave`). It does not start after a reboot:
  `backend/scripts/dev-db.sh start`. Its passwords are in `~/.echowave/secrets/`.
- Secrets: the API's `dotnet user-secrets` (id 4b8c7d43-ba1d-4070-8d54-91d9d3d42323) hold both connection strings,
  the inference service key, the JWT key and the three seed passwords. The tests read the same id.
- Artifacts (frames, masks) go to `~/.echowave/artifacts`. Never print secrets.
- The shell is zsh: an unmatched glob is an error, and `$var:r` is a modifier, so write `${var}`.

## How to run

```bash
.venv/bin/python -m pytest                                    # 70 Python tests; CAMUS ones skip without data/model
backend/scripts/dev-db.sh start
.venv/bin/python -m echowave_inference                        # inference service, 127.0.0.1:8000 (run in background)
~/.dotnet/dotnet run --project backend/src/EchoWave.Api --launch-profile http   # API, localhost:5278 (background)
.venv/bin/python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --structure LVCavity
~/.dotnet/dotnet test backend/EchoWave.sln                    # 125 .NET tests; database ones skip without PostgreSQL
```

In Development the API migrates the database and seeds `manager`, `annotator`, `reviewer`. Stop background services
when done (`lsof -tiTCP:5278 -sTCP:LISTEN | xargs kill`, same for 8000). New migrations:
`cd backend && dotnet tool run dotnet-ef migrations add <Name> --project src/EchoWave.Infrastructure
--startup-project src/EchoWave.Infrastructure --output-dir Persistence/Migrations`.

## Rules

1. Plan first. One milestone at a time; stop after each with what changed, how to run it and how to test it.
2. Work on `feature/backend-skeleton`. Small commits; check `git diff --cached --stat` before each one (a `git rm`
   stays staged). Never commit to `main`. Do not push or open pull requests unless the user asks.
3. Never add, move or delete anything under `data/`. Never commit datasets, models, outputs or secrets.
   `data/` is in this branch's history and is **not** git-ignored: stage explicit paths, never `git add -A` or `.`.
   Do not rewrite shared history; the team decides about the data in git.
4. Do not change how `src/ultrasound/` behaves; import from it. A helper there needs a test and a note to the user.
5. Ask before installing system software. Python packages go into `.venv` and a requirements file.
6. Follow the LLD. If something is unclear, ask; if the user delegates, decide and record it in DECISIONS.md.
7. No secrets in the repo: placeholders in `appsettings.Development.json` and `.env.example`.
8. Do not connect to the school GPU server yet; the inference URL is configuration (`InferenceService:BaseUrl`).
9. After each milestone, update this file, the README and DECISIONS.md.

## Design rules (from the LLD)

**Architecture.** ASP.NET Core Web API (.NET 10; the LLD says .NET 8, out of support since 2026-11-10): Api,
Application, Domain, Infrastructure (EF Core + PostgreSQL 16). The WPF client (later, Windows) calls only the API:
REST/JSON under `/api`, JWT bearer. Long work returns 202 with a job id. Errors are `{ code, message, details }`
with codes E01–E10 (LLD 11.1), `Validation` or `NotFound`.

**Inference service.** FastAPI, reachable only from the API, `X-Service-Key` header, one request at a time, owns
no data and shares no folder with the API. `GET /v1/health`, `POST /v1/propagate` (multipart: params JSON, frames,
trusted masks), `POST /v1/decode` (NIfTI to PNG frames). For now the U-Net segments each frame on its own; trusted
masks come back unchanged; A is null. `X-Request-Id` is logged by both sides.

**Masks and storage.** 8-bit one-channel PNG at frame size, 0 background and 255 structure; CAMUS k = 1 LV cavity,
2 myocardium, 3 left atrium. `{ArtifactRoot}/loops/{loopId}/`: `source/`, `frames/000000.png`,
`masks/{frame}/r0001.png` (review: `masks/{frame}/v{n}/r0001.png`), `jobs/{jobId}/fused/`, `versions/v{n}/`.
Files are written under a temporary name, renamed, never overwritten, before the database row commits.

**Quality.** U = mean of H / log K over a band 3 px either side of the contour (U-Net: 10 MC-dropout passes).
A = Dice of forward and backward masks. R = w(1 - U) + (1 - w)A, w = 0.5; no A: 1 - U; no U: A; neither: no R,
always flagged; empty mask: 0. Flag when R < threshold (0.80 per dataset and structure, task override). Reasons:
High uncertainty / Low agreement (weaker part), Agreement / Uncertainty / Score unavailable, Empty mask.

**Loop states and versions.** NotStarted → InProgress → UnderReview → ReturnedForCorrection (→ InProgress) or
Approved. Submit writes Submitted vN; review revisions link to vN; Return writes no version; Approve writes vN+1.

**Review.** Trusted = anchors + accepted or corrected frames, never overwritten. Rejecting f re-propagates between
the nearest trusted frames around f; only untrusted inner frames change; f returns to the queue as Re-propagated.

## Status (2026-11-12)

- M1 inference service, M2 domain (96 tests), M3 infrastructure, M4 first API slice: **done**. The CAMUS end-to-end
  run passes (patient0451 4CH LV: 21 propagated frames, mean Dice 0.935, 6.9 s).
- Finding: U from the U-Net barely separates good and bad frames; thresholds stay at 0.80 (DECISIONS.md).
- Next (not in this phase): review, return, approval and export endpoints; the WPF client; SAM 2; the school server.
