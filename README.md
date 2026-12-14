# EchoWave: AI-Based Efficient Annotation Platform for Ultrasound

Capstone project of Team EchoWave (Woosong University) with Samsung R&D Institute Bangladesh.
An Annotator draws one structure (LV cavity, myocardium or left atrium) on a few anchor frames of an
echocardiography cine loop. A model fills in the other frames and scores each one; after submitting, the same
Annotator checks only the frames below the reliability threshold (accept, correct or reject), and the Manager approves
the loop or returns it with a reason. Only approved sets can be exported, by the Manager. Two roles: Manager and
Annotator (DECISIONS 37; the LLD had a third, the Expert Reviewer). The design is in [`docs/design/`](docs/design/): the Low-Level Design, the test
case specifications and the decisions taken while building.

## Repository structure
```text
.
├── src/ultrasound/        CAMUS U-Net: data loading, training, evaluation, inference
├── services/inference/    FastAPI inference service around the U-Net
├── backend/               ASP.NET Core Web API (.NET 10): Api, Application, Domain, Infrastructure, Tests
├── tests/                 Tests of src/ultrasound
├── docs/                  Design documents and team workflow
├── data/                  Datasets (CAMUS, POCUS)
├── third_party/           EchoNet-Dynamic code, for reference
└── models/, outputs/      Trained models and results (git-ignored)
```

## Setup on Windows (Python 3.11+, tested with 3.14)
```powershell
py -3.14 -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r services/inference/requirements.txt
pip install -e . -e services/inference
python -m pytest
```

## Getting the data
Datasets are not in git: each person downloads them from their source and accepts its terms. Put them here:

| Folder | Source | Used by |
|---|---|---|
| `data/camus/database_nifti/patient0001` … `patient0500` | CAMUS, Creatis / Université de Lyon: <https://www.creatis.insa-lyon.fr/Challenge/camus/> (NIfTI release) | training, evaluation, inference service, all CAMUS scripts and tests |
| `data/pocus_covid19_ultrasound/` | POCUS dataset: <https://github.com/jannisborn/covid19_ultrasound> | not used yet |
| `third_party/echonet-dynamic/` | EchoNet-Dynamic code: <https://github.com/echonet/dynamic> | reference only |

The trained model `models/camus_unet.pt` is not in git either: train it with `python -m ultrasound.train --epochs 40`
or copy it from a teammate. Tests that need the data or the model skip themselves when they are missing.

## Working in VS Code
Open the repository folder and install the recommended extensions when VS Code offers them (Python, Pylance,
C# Dev Kit, REST Client). Select `.venv` as the Python interpreter.

- **Terminal > Run Task:** `Start everything` (database, inference service, API), `Check: CAMUS loop end to end`
  (asks for patient, view and structure, then writes a review report to `outputs/review/` that opens as a preview),
  `Test: everything` (type check, Python tests, .NET tests), `Build: backend` (Ctrl+Shift+B), and each part alone.
- **Run and Debug (F5):** `Debug: inference service + API` (starts the database first), each service alone, the
  end-to-end check, or the current Python file.
- **Testing panel:** all Python tests (pytest). The .NET tests appear once C# Dev Kit has loaded `backend/EchoWave.sln`.
- **Problems panel:** Pylance uses the `[tool.pyright]` settings in `pyproject.toml`; `python -m pyright` gives the same
  result on the command line (0 errors at present).

Troubleshooting:
- *"The .NET SDK cannot be located"* or `dotnet` is not recognized: install the SDK selected by `backend/global.json`,
  ensure `C:\Program Files\dotnet` is on `PATH`, then restart VS Code. Run `where.exe dotnet` and `dotnet --list-sdks`
  in PowerShell to verify the installation.
- Database tests are skipped: PostgreSQL is not running (`Database: start`).
- On a new, empty database the API logs one error about `__EFMigrationsHistory` while it creates the tables. That is
  EF Core checking for the table before the first migration; nothing failed.

## CAMUS segmentation baseline (`src/ultrasound/`)
A U-Net that segments the LV cavity, myocardium and left atrium in CAMUS echo frames,
with post-processing, per-class Dice/IoU and Monte-Carlo-dropout uncertainty maps.

```powershell
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
pip install -e .
python -m ultrasound.train --epochs 40          # saves models/camus_unet.pt (add --overwrite to replace it)
python -m ultrasound.evaluate                    # writes outputs/summary.md, metrics.csv, figures/
```

| Module | What it does |
|---|---|
| `camus.py` | Loads frames, half sequences and `Info_*.cfg`; patient-level split (train 1–400, val 401–450, test 451–500) |
| `preprocessing.py` | Resize (nearest-neighbour for masks), normalise, ultrasound sector mask |
| `dataset.py` | PyTorch dataset of ED/ES frames with rotation/scale/brightness augmentation |
| `model.py` | U-Net with dropout; cross-entropy + Dice loss |
| `postprocess.py` | Drops predictions outside the sector (corners, scale bar) and keeps one region per class |
| `metrics.py` | Per-class Dice and IoU |
| `visualize.py` | Overlays at adjustable opacity (default 35%) with outlines; opacity comparison figure |
| `inference.py` | Prediction at original resolution, optional MC-dropout entropy map |

Labels: 0 background, 1 LV cavity, 2 myocardium, 3 left atrium.
`models/` and `outputs/` are git-ignored. Cite CAMUS (Leclerc et al., IEEE TMI 2019) when using it.

## Inference service (`services/inference/`)
A FastAPI service around the CAMUS U-Net, called only by the backend API (LLD 10.2). It owns no data:
frames and trusted masks arrive in the request, and masks with their uncertainty go back.

Set up once (repo root, `.venv` active):
```bash
pip install -r services/inference/requirements.txt
pip install -e . -e services/inference
cp services/inference/.env.example services/inference/.env   # then set ECHOWAVE_SERVICE_KEY (git-ignored)
```

Run it, try it, test it:
```bash
python -m echowave_inference                                    # http://127.0.0.1:8000, model on CUDA, MPS or CPU
python services/inference/scripts/propagate_camus.py --patient patient0451 --view 4CH --structure all
python -m pytest                                                # all tests; CAMUS tests skip without data/model
```

| Endpoint | In | Out |
|---|---|---|
| `GET /v1/health` | | `model_id`, `model_version` (SHA-256 prefix of the model file), `device`, `ready`, `busy` |
| `POST /v1/propagate` | multipart: `params` (JSON: `start`, `end`, `target_structure`, `model_id`, `trusted_indices`), `frames` (PNG, frames `start`…`end` in order), `masks` (0/255 PNG, in the order of `trusted_indices`) | per frame: `index`, `trusted`, `mask_png` (base64), `area`, `uncertainty` (U), `agreement` (A; null with the per-frame U-Net) |
| `POST /v1/decode` | multipart: `file` (`.nii` / `.nii.gz`, or a video `.mp4` / `.mpg` / `.mpeg` / `.avi`; 2 to 300 frames) | `frame_count`, `width`, `height`, `frame_rate` (fps a video states; null for NIfTI), `frames[]` (base64 8-bit PNG) |
| `GET /v1/progress/{request_id}` | | the propagate request's `state` (`queued`, `running`, `finished`, `failed`), `start`, `end`, `frames_total` (untrusted frames) and `frames_done` (indices, in the order they finished); 404 for an unknown id (the latest 32 are kept) |
| `POST /v1/change-scores` | multipart: `frames` (every frame of the loop in order, 8-bit PNG, 2 to 300) | per frame: `index`, `motion` (mean Farneback flow, px at 128 x 128), `appearance` (1 − SSIM), `score` (equal-weight mean of the two as shares of the loop; adds up to 1); `size`, `weights` |

- Every request needs the `X-Service-Key` header. `X-Request-Id` is logged with model, device and time, and echoed back.
- Errors are `{code, message, details}`: 401 `unauthorized`, 409 `model_mismatch`, 422 `invalid_request`, 500 `internal_error`.
- Requests run one at a time. Both ends of an interval must be trusted, and trusted masks come back byte for byte.
- An untrusted frame's mask comes from tracking (the default since 2026-11-28, `temporal.py`): each trusted mask is
  carried forwards and backwards with dense optical flow; pixels both tracks agree on are kept, the U-Net decides where
  they disagree (or the U-Net mask is used when a track is lost), and only the largest connected region is kept. A is
  the Dice of the two tracks, measured before that cleanup. `ECHOWAVE_TEMPORAL_PROPAGATION=false` restores the
  per-frame U-Net (A null). U is the mean of H / log 4 over a band 3 px either side of the contour, from 10
  MC-dropout passes (seeded, so repeatable). U is null for an empty mask.
- Reliability in the API is R = A when A exists (w = 0, DECISIONS 33), otherwise 1 − U; flagged below 0.80. A barely
  changes between the frames of one stretch (the frames between two trusted frames), so when any frame of a stretch
  scored with A is flagged, the whole stretch is flagged, the others with the reason `WeakStretch` (DECISIONS 34).

First end-to-end results (ED/ES reference masks as anchors, 2026-11-12, Apple M5 on MPS):

| Loop | LV cavity | Myocardium | Left atrium | Time per loop |
|---|---|---|---|---|
| patient0451 4CH, 21 propagated frames | 0.935 | 0.861 | 0.891 | 3.4–3.7 s |
| patient0460 2CH, 16 propagated frames | 0.956 | 0.902 | 0.914 | 2.2–2.4 s |

Mean Dice of the propagated frames against the reference masks; TC-EW-NF03 asks for at least 0.85. U stays
between 0.32 and 0.66 (contour pixels are naturally uncertain), so R = 1 − U is about 0.6 and the starting
threshold of 0.80 flags every frame.

`python services/inference/scripts/calibrate_threshold.py` runs the calibration of LLD 3.2 on the validation
patients and checks it on the test patients (about 10 minutes; results in `outputs/calibration/`). On the test
patients the propagated frames reach mean Dice 0.934 (LV cavity), 0.878 (myocardium) and 0.891 (left atrium),
but U ranks good and bad frames only weakly: catching 90% of the bad frames would send 52% (left atrium) to 76%
(myocardium) of all frames to review. The table and the open choices are in
[`docs/design/DECISIONS.md`](docs/design/DECISIONS.md).

### CAMUS as video (Milestone V)
The mentor asked for the CAMUS loops as videos at their original frame rate, run through the pipeline and scored
against the reference masks. Everything these scripts write stays in `outputs/` (git-ignored): it is CAMUS data, for
the mentor only, and must not go anywhere public. The same steps are VS Code tasks (`Video: ...`).

```bash
python services/inference/scripts/make_videos.py      # outputs/videos: 100 test loops as mp4v and H.264, manifest.csv
python services/inference/scripts/evaluate_videos.py  # needs the service; outputs/video_eval (about 30 min, resumes)
python services/inference/scripts/package_mentor.py   # outputs/mentor_package and EchoWave_CAMUS_video_results.zip
python services/inference/scripts/professor_report.py # verified dataset report, demo flow, JSON and WhatsApp summary
```

`professor_report.py` is report-only: it does not rerun inference. It checks that the selected checkpoint matches
the evaluation model and that all 50 held-out test patients / 100 loops are present before reading the real CSV and
JSON outputs. It writes `outputs/professor_report/evaluation_report.md`, `demo_script.md`,
`whatsapp_summary.txt`, `evaluation_summary.json`, three visual example strips and
`EchoWave_professor_material.zip`. The WPF Manager's **Model evaluation** page reads that JSON.
It refuses incomplete inputs instead of filling gaps with demonstration values.

**Evaluation scripts** (no service needed; each resumes from `outputs/<name>/patients/`):

```bash
python services/inference/scripts/calibrate_threshold.py --temporal  # validation + test, R with the backend's w = 0
python services/inference/scripts/choose_reliability.py              # compares weights on validation
python services/inference/scripts/robustness_eval.py                 # baselines (incl. image-blind shape interpolation), degraded anchors
python services/inference/scripts/detailed_metrics.py                # structure-wise and lesion-wise metrics
python services/inference/scripts/expert_endpoint_eval.py            # propagation scored against the expert ED/ES masks only (~6 min)
```

**Caveat on the in-between reference masks.** CAMUS's expert drew only ED and ES. The masks of the frames in between
are of undocumented origin, and an image-blind interpolation of the ED and ES masks matches them almost exactly (test
Dice 0.994 / 0.978 / 0.988). Propagated-frame Dice therefore measures closeness to those masks, not expert accuracy;
`expert_endpoint_eval.py` gives the expert-only view. Means come with 95% intervals over patients, and bad frames with
the number of patients they come from. Details: DECISIONS.md, "The in-between reference masks".

Each loop is written in its stored order (ED first, ES last, checked against `Info_<view>.cfg`) at the `FrameRate`
of that file (43.8–56.6 fps). MP4 needs even sizes, so 72 loops get one black row or column (DECISIONS.md, 17).
`evaluate_videos.py` decodes every video and its NIfTI file through `/v1/decode` and propagates ED to ES with the
reference ED and ES masks as anchors, for each structure. Results of 2026-11-17 (100 loops, 1593 propagated frames
per structure, anchors not counted):

| Structure | Dice from MP4 | Dice from NIfTI | Frames with Dice < 0.80 (MP4 / NIfTI) |
|---|---|---|---|
| LV cavity | 0.934 ± 0.029 | 0.934 ± 0.029 | 3 / 3 |
| Myocardium | 0.878 ± 0.040 | 0.878 ± 0.040 | 86 / 89 |
| Left atrium | 0.891 ± 0.059 | 0.891 ± 0.058 | 87 / 89 |

The MP4 compression changes the pixels by 1.4 grey levels on average and the mean Dice by at most 0.0002 per
structure (0.062 on the single most affected frame). The weakest loop, patient0463 2CH, is a left-atrium mask that
spills below the atrium (Dice down to 0.39), the same from NIfTI: a U-Net error, not a video one. Through the whole
API (`run_camus_loop.py --video`), patient0451 4CH LV cavity gives 0.934, against 0.935 from NIfTI.

## Backend (`backend/`)
ASP.NET Core Web API on .NET 10 in the four projects of LLD 5.1, with EF Core 10 on PostgreSQL 16. (The LLD says
.NET 8, which went out of support on 10 November 2026.)

| Project | Holds |
|---|---|
| `EchoWave.Domain` | Entities (LLD 6.1, 9.2) and rules: loop states, permitted actions and versions (6.3), score and flags (3.2), re-propagation and the review queue, anchors, error codes E01–E10 (11.1) |
| `EchoWave.Application` | The services of each step (catalog, annotation, propagation, submission, review, approval, history, export), `IPropagationService` (5.5) and the propagation job runner |
| `EchoWave.Infrastructure` | EF Core model and migrations, file store, inference-service client, background worker |
| `EchoWave.Api` | Controllers, JWT sign-in with the three roles, errors as `{code, message, details}` |
| `EchoWave.Desktop` | WPF desktop client with backend JWT sign-in and live manager datasets, tasks, and account lists |
| `EchoWave.Tests` | xUnit: domain rules, infrastructure, and the API (first slice, review and export) against PostgreSQL |

### Run it locally
Once: install PostgreSQL 16 for Windows and ensure its `bin` directory is on `PATH` (the helper also checks the
standard `C:\Program Files\PostgreSQL\16\bin` location). Then configure these user secrets for the
API (`dotnet user-secrets set "<key>" "<value>" --project backend/src/EchoWave.Api`): `ConnectionStrings:EchoWave`,
`ConnectionStrings:EchoWaveTests`, `InferenceService:ServiceKey` (the key in `services/inference/.env`),
`Jwt:SigningKey` (32+ characters) and `Seed:Passwords:Manager`, `:Annotator`.

```powershell
.\backend\scripts\dev-db.ps1 start                                   # PostgreSQL on localhost:5432
python -m echowave_inference                                          # inference service, 127.0.0.1:8000
dotnet run --project backend/src/EchoWave.Api --launch-profile http   # API, http://localhost:5278
dotnet run --project backend/src/EchoWave.Desktop                     # WPF client (run after the API)
python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --structure LVCavity --report outputs/review
python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --video --report outputs/review   # the MP4 instead
python backend/scripts/run_camus_loop.py --patient patient0451 --view 4CH --review --threshold 0.80 --report outputs/review  # + review, approve, export
dotnet test backend/EchoWave.sln                                      # 182 tests; database tests skip without PostgreSQL
```
In Development the API applies the migrations and creates the accounts `manager` and `annotator` (an older
`reviewer` account becomes an Annotator with the `TwoRoles` migration).
[`EchoWave.Api.http`](backend/src/EchoWave.Api/EchoWave.Api.http) walks through the same steps by hand.
The desktop client uses `http://localhost:5278/api/` by default; set `ECHOWAVE_API_URL` to override it.

### Endpoints (under `/api`, with a JWT bearer token)
| Method and path | Who | Purpose |
|---|---|---|
| `POST /auth/login` | anyone | Sign in; returns the token |
| `GET /users`, `POST /users` | Manager | List accounts; create one with its role and first password |
| `GET`, `PATCH /users/{id}` | Manager | One account; change its display name or role |
| `POST /users/{id}/suspend`, `.../reactivate`, `PUT .../password` | Manager | Suspend (no sign-in, tokens refused), reactivate, set a new password |
| `POST /datasets`, `GET /datasets` | Manager | Create and list datasets |
| `POST /datasets/{id}/cine-loops` | Manager | Upload one loop: a NIfTI or video file (`.mp4`, `.mpg`, `.mpeg`, `.avi`; decoded by the inference service, which also gives a video's frame rate) or PNG/JPEG frames |
| `POST /tasks`, `GET /tasks` | Manager; everyone | Create a task with its loops; list my tasks |
| `GET /cine-loops/{id}` | assigned | The loop (size, frame count, frame rate) and its anchors |
| `POST /cine-loops/{id}/open` | Annotator | Not started → In progress; reopens a returned set (Returned for correction → In progress) |
| `GET /cine-loops/{id}/anchor-proposal` | assigned | Each frame's change score and the proposed anchors (saves nothing) |
| `PUT /cine-loops/{id}/anchors` | Annotator | Save the anchor set: at least 2 frames, anywhere (DECISIONS 36) |
| `PUT /cine-loops/{id}/frames/{n}/mask` | Annotator | Save a mask (PNG body) as a new revision; under review the save is a correction |
| `POST /cine-loops/{id}/propagation-jobs` | Annotator | Run propagation: 202 with the job |
| `GET`, `DELETE /propagation-jobs/{id}` | assigned | Job status with `framesDone` / `framesTotal` for the job and each interval (updated while an interval runs); cancel |
| `GET /cine-loops/{id}/frames` | assigned | Each frame's anchor mark, current mask, U, A, R, flag and reason |
| `GET /cine-loops/{id}/frames/{n}/image`, `.../mask` | assigned | Frame and mask PNGs (the mask of the current set: working, under review, or approved) |
| `GET /propagation-service/status` | anyone | Model, version, device and readiness |
| `GET /cine-loops/{id}/completeness` | assigned | The five completeness checks with pass, fail or not yet, and canSubmit / canApprove |
| `POST /cine-loops/{id}/submissions` | Annotator | Submit: writes Submitted version vN; the loop becomes Under review |
| `GET /cine-loops/{id}/review-queue` | assigned | Pending frames lowest score first, progress "reviewed of to review", every frame's mask origin, score and decision |
| `POST /cine-loops/{id}/frames/{n}/decision` | the task's Annotator | JSON `accept` or `reject` (202 with the re-propagation job); multipart `correct` with the mask |
| `POST /cine-loops/{id}/returns`, `GET .../returns` | Manager; assigned | Return with a reason of 10 to 1000 characters; read the reasons |
| `POST /cine-loops/{id}/approval` | Manager | Approve: writes Approved version vN+1 and locks the loop |
| `GET /cine-loops/{id}/versions`, `.../versions/{n}`, `.../versions/{n}/frames/{f}/mask` | assigned | Version history, a version's manifest, its masks (read-only) |
| `GET /cine-loops/{id}/history`, `.../frames/{n}/revisions` | assigned | The audit trail; one frame's stored record with every revision |
| `POST /export-jobs`, `GET /export-jobs/{id}`, `.../file` | Manager | Export approved loops (`loopIds`, `taskId` or `datasetId`); the ZIP |

Errors are `{code, message, details}` with the codes of LLD 11.1: E01 401, E02 403 or 409, E03 and E04 400, E05, E06,
E08, E09 and E10 409, E07 503, plus `Validation` (400 or 409) and `NotFound` (404).

First end-to-end run (2026-11-12, patient0451 4CH, LV cavity, the ED and ES reference masks as anchors): the NIfTI
was decoded through `/v1/decode`, the job stored 21 propagated masks in 6.9 s, the anchors stayed unchanged, the mean
Dice was 0.935, every frame got U, R = 1 − U and the reason Agreement unavailable, and one request id ran through the
logs of both services. Choices made where the LLD was silent are in [`docs/design/DECISIONS.md`](docs/design/DECISIONS.md).

### Review, approval and export (Milestone M5)
- **Submission** runs completeness checks 1 to 4. It then writes `versions/v{n}/` under the artifact root: a copy of
  every frame's mask plus `manifest.json`, which lists each frame's origin, revision, U, A, R, flag reason and SHA-256.
  A version never changes.
- **Review.** After submitting, the task's Annotator works through the queue of flagged frames (DECISIONS 37):
  - **Accept** a frame. It becomes trusted.
  - **Correct** a frame. The mask is saved as a review revision linked to vN, and the frame becomes trusted.
  - **Reject** a frame. The frames between the nearest trusted frames on each side are re-propagated as review
    revisions. The rejected frame comes back to the queue as Re-propagated. A failed run changes nothing.
- **Return** (the Manager, with a reason) puts the corrections into the working set as anchors. The intervals next to them go out of
  date, so the Annotator propagates again before resubmitting.
- **Approval** (the Manager) re-runs all five checks and writes vN+1: vN's masks with the review revisions on top, and every
  decision. The loop is then read-only (E09).
- **Export** writes a ZIP with three parts:
  - `manifest.json`: per loop and frame, the index, label, origin, revision, score, flag, decision and hash.
  - `masks/{loop}/{frame:06d}.png`: one 0/255 PNG per frame.
  - `review_log.csv`: submissions, decisions, rejections, re-propagations, returns and approval, each with the time
    and the user.
- **The five checks:**
  1. Every frame has a mask.
  2. Every anchor has a drawn mask.
  3. Nothing is out of date.
  4. No job is running.
  5. Every flagged or re-propagated frame has a decision.

  The LLD names five checks without listing them, so this list is decision 20.

Real-data check (2026-11-18, `run_camus_loop.py --review`, patient0451 4CH, LV cavity):
- **Submission:** 21 propagated frames (mean Dice 0.935) were submitted as v1.
- **Correction:** frame 12 had both the lowest Dice (0.906) and the lowest score. It was corrected with its reference
  mask.
- **Rejection:** rejecting frame 15 re-propagated frames 12–22 in 2.6 s, and every frame outside that range was
  unchanged.
- **Approval and export:** the rest were accepted and v2 was approved. The export is 65 KB, with 23 masks, a 23-frame
  manifest and 26 review-log rows. The exported masks have a mean Dice of 0.944. All checks passed.

### Anchor proposal (Milestone M7, FR-KF-01 to 05)
How it works:
- **Change scores:** the inference service scores each frame against the previous one. It shrinks every frame to
  128 x 128 and blurs it (LLD 3.2), then measures two things: motion (the mean Farneback optical flow) and appearance
  (1 − SSIM).
- **Combining them:** each measure becomes a share of its total over the loop, and the two shares are averaged with
  equal weight. The scores add up to 1.
- **The rule (DECISIONS 36 and 38):** an optimal algorithm (dynamic programming). Each frame's distance from the
  first is the heart motion built up to it. For a given number of anchors, the algorithm finds the positions that make
  the largest motion between any frame and the anchor it is filled in from as small as possible, exactly. It takes
  the fewest anchors (2 to 20% of the frames) that keep that within a motion budget of 2.4 pixels (128 x 128 frame),
  chosen on validation. The first and last frames need not be anchors: the frames before the first anchor and after
  the last are tracked from one side, and their agreement A is the overlap of the track and the U-Net mask.
- **When it is saved:** opening a loop for the first time saves the proposal (evenly spaced anchors if the service
  cannot score the frames). `GET .../anchor-proposal` saves nothing; the Annotator changes anchors with `PUT .../anchors`.

Why: `services/inference/scripts/anchor_placement_eval.py` compared seven placements on all 200 validation and test
loops (DECISIONS, "Where the anchors go"). With the one-sided score, anchors inside the loop needed the least work
(anchors + flagged frames) and missed no frame below Dice 0.80; the AI-filled ED and ES frames scored 0.960 / 0.937 /
0.942 against the expert masks. `anchor_dp_eval.py` then compared the DP with the earlier one-per-10-frames rule
(DECISIONS, "Optimal anchor placement"): on the 50 test patients it needed 2.52 actions per loop instead of 2.56, with
mean Dice 0.964 instead of 0.965 and no bad frame missed. The saving comes from using 2 anchors on nearly every CAMUS
half cycle; at the same number of anchors the DP positions are no better, because CAMUS hearts move nearly evenly.

To check it on CAMUS:
```bash
python backend/scripts/check_anchor_proposal.py     # 10 loops (patients 451-455, both views) -> outputs/anchor_check
python services/inference/scripts/anchor_dp_eval.py # DP against the earlier rule, 200 loops (about 45 min on CPU)
```

Result (2026-12-14, DP rule): the API's proposal equalled `echowave_inference.anchors.propose` on all 10 loops, each
got 2 anchors, in about 0.3 s.

Earlier result (2026-11-18, with the first-and-last rule):
- **Scores:** every change score matched the script's own recomputation to within 1e-6.
- **Anchors:** every loop got 2 to 4 anchors and reached the 20% cap. The LLD's mean-absolute-difference score
  proposed the same anchors in all 10 loops.
- **Why:** CAMUS half sequences change almost evenly from ED to ES (the largest frame score is at most 1.67 × the
  mean), so the proposal is close to evenly spaced anchors.
- **Speed:** a proposal takes about 0.1 s through the API.

### Accounts (Milestone M6, FR-UT-01)
- The Manager creates accounts. A username is 3 to 64 lower-case letters, digits, dots, dashes or underscores, and a
  password is 10 to 128 characters. Passwords are stored only as hashes.
- The Manager can change an account's display name and role. The role changes only while the account holds no
  unfinished task, so a task never ends up with the wrong kind of person. A token issued before a role change is
  refused (E01 "Your role has changed. Sign in again.").
- A suspended account cannot sign in, and its tokens are refused at the next request (E01). The suspend reply lists
  the account's unfinished tasks.
- There is always at least one active Manager, and a Manager cannot suspend their own account.

### Retries: `Idempotency-Key` (LLD 11.2)
The header is optional. It works on propagation start, submission, approval, export, frame decisions (a reject starts
a job) and returns.
- **Same user, key and request:** the first response comes back with `Idempotent-Replayed: true`, and the action runs
  once.
- **Same key, different request:** 409. "Same request" means the same method, path, query, media type and body. A
  multipart form's random boundary is ignored, so a retried correction counts as the same request.
- **A key whose first request is still running:** 409.

Only successful responses are kept, for 24 hours. A failed request changed nothing, so the same key can be sent
again.

### Continuous integration
[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs on every push and pull request. It has two jobs:
- **.NET:** `dotnet test` against a `postgres:16` service container. `ECHOWAVE_REQUIRE_TEST_DB=1` makes the database
  and API tests fail instead of skipping when the database is missing; locally they still skip.
- **Python:** Python 3.14 with CPU-only PyTorch runs `pytest` (tests that need the CAMUS data or the model skip
  themselves) and `pyright`.

`tests/test_ci_workflow.py` checks that the workflow keeps doing this.

## Team rules
- Never commit directly to `main`; create a branch for each task and open a Pull Request into `main`.
- Ask a teammate to review every Pull Request.
- Stage files by name (`git add path/to/file`), not `git add .`: `data/` is not git-ignored on these branches.
- Do not commit passwords, API keys, `.env` files, virtual environments, models or new datasets.
- Agree on interfaces before several people edit the same files.

See [`docs/TEAM_WORKFLOW.md`](docs/TEAM_WORKFLOW.md).
