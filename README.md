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

## Team rules
- Never commit directly to `main`.
- Create a branch for each task.
- Open a Pull Request into `develop` and ask a teammate to review it.
- Do not commit passwords, API keys, `.env` files, virtual environments, or private datasets.
- Agree on interfaces before multiple people edit the same files.

See [`docs/TEAM_WORKFLOW.md`](docs/TEAM_WORKFLOW.md).
