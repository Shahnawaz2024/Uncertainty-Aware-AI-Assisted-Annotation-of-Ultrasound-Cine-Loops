# Shared Workspace System — Capstone Company Project

A collaborative Python project for a five-member team.

## Project status
Starter repository scaffold. Confirm the final requirements with your mentor before expanding the features.

## Suggested initial features
- Register and manage workspaces/rooms
- Create, view, and cancel reservations
- Prevent overlapping reservations for the same workspace
- Store reservation data (storage/database choice to be agreed by the team)
- Add tests for booking rules

## Repository structure
```text
.
├── .github/
│   └── pull_request_template.md
├── docs/
│   ├── TEAM_WORKFLOW.md
│   └── REQUIREMENTS.md
├── src/
│   └── shared_workspace/
│       ├── __init__.py
│       ├── models.py
│       └── reservation_service.py
├── tests/
│   └── test_reservation_service.py
├── .env.example
├── .gitignore
├── requirements.txt
├── pyproject.toml
└── README.md
```

## Setup (Windows PowerShell)
1. Install Python 3.11+ and Git.
2. Create and activate a virtual environment:
   ```powershell
   py -m venv .venv
   .\.venv\Scripts\Activate.ps1
   ```
3. Install dependencies:
   ```powershell
   python -m pip install --upgrade pip
   pip install -r requirements.txt
   ```
4. Run tests:
   ```powershell
   python -m unittest discover -s tests -v
   ```

## Setup (macOS/Linux)
```bash
python3 -m venv .venv
source .venv/bin/activate
python -m pip install --upgrade pip
pip install -r requirements.txt
python -m unittest discover -s tests -v
```

## CAMUS segmentation baseline (`src/ultrasound/`)
A U-Net that segments the LV cavity, myocardium and left atrium in CAMUS echo frames,
with post-processing, per-class Dice/IoU and Monte-Carlo-dropout uncertainty maps.

```bash
source .venv/bin/activate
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
| `POST /v1/propagate` | multipart: `params` (JSON: `start`, `end`, `target_structure`, `model_id`, `trusted_indices`), `frames` (PNG, frames `start`…`end` in order), `masks` (0/255 PNG, in the order of `trusted_indices`) | per frame: `index`, `trusted`, `mask_png` (base64), `area`, `uncertainty` (U), `agreement` (A, null for the U-Net) |
| `POST /v1/decode` | multipart: `file` (`.nii` / `.nii.gz`, 2 to 300 frames) | `frame_count`, `width`, `height`, `frames[]` (base64 8-bit PNG) |

- Every request needs the `X-Service-Key` header. `X-Request-Id` is logged with model, device and time, and echoed back.
- Errors are `{code, message, details}`: 401 `unauthorized`, 409 `model_mismatch`, 422 `invalid_request`, 500 `internal_error`.
- Requests run one at a time. Both ends of an interval must be trusted, and trusted masks come back byte for byte.
- An untrusted frame's mask is the U-Net prediction plus post-processing. U is the mean of H / log 4 over a band
  3 px either side of its contour, from 10 MC-dropout passes (seeded, so repeatable). U is null for an empty mask.

First end-to-end results (ED/ES reference masks as anchors, 2026-11-12, Apple M5 on MPS):

| Loop | LV cavity | Myocardium | Left atrium | Time per loop |
|---|---|---|---|---|
| patient0451 4CH, 21 propagated frames | 0.935 | 0.861 | 0.891 | 3.4–3.7 s |
| patient0460 2CH, 16 propagated frames | 0.956 | 0.902 | 0.914 | 2.2–2.4 s |

Mean Dice of the propagated frames against the reference masks; TC-EW-NF03 asks for at least 0.85. U stays
between 0.38 and 0.46 on every frame (contour pixels are naturally uncertain), so R = 1 − U is about 0.6 and
the starting threshold of 0.80 flags every frame. The per-structure threshold calibration of LLD 3.2 is still to do.

## Team rules
- Never commit directly to `main`.
- Create a branch for each task.
- Open a Pull Request into `develop` and ask a teammate to review it.
- Do not commit passwords, API keys, `.env` files, virtual environments, or private datasets.
- Agree on interfaces before multiple people edit the same files.

See [`docs/TEAM_WORKFLOW.md`](docs/TEAM_WORKFLOW.md).
