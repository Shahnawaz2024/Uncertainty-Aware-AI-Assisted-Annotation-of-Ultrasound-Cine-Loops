"""Package the current codebase and the trained checkpoint for a reviewer (mentor or professor).

    python services/inference/scripts/package_codebase.py [--out outputs/share]

Takes every file git tracks or would track (the working tree, so uncommitted work is included; anything git-ignored is
left out: data/, models/, outputs/, .venv, .env, CLAUDE.md) except `Claude outputs/`, adds models/camus_unet.pt and a
README, and writes outputs/share/EchoWave_codebase_<date>.zip. No CAMUS image or mask is included.

Before writing, every file is compared with the real secret values (the API's .NET user secrets and
services/inference/.env); the script stops, naming the file, if one appears. The values are never printed.
"""

import argparse
import hashlib
import json
import subprocess
import zipfile
from datetime import datetime
from pathlib import Path

from echowave_inference.config import REPO_ROOT

EXCLUDED_PREFIXES = ("Claude outputs/",)
CHECKPOINT = REPO_ROOT / "models" / "camus_unet.pt"


def git(*args: str) -> str:
    return subprocess.run(["git", "-c", f"safe.directory={REPO_ROOT.as_posix()}", *args], cwd=REPO_ROOT,
                          capture_output=True, text=True, check=True).stdout


def secret_values() -> list[str]:
    """The real secrets, kept in memory only: the API's user secrets and the inference service key."""
    values = []
    listing = subprocess.run(["dotnet", "user-secrets", "list", "--project", "backend/src/EchoWave.Api"],
                             cwd=REPO_ROOT, capture_output=True, text=True)
    for line in listing.stdout.splitlines():
        if " = " in line:
            value = line.split(" = ", 1)[1].strip()
            # a connection string holds the password as one of its parts
            values += [part.split("=", 1)[1] for part in value.split(";") if part.lower().startswith("password=")] or [value]
    env = REPO_ROOT / "services" / "inference" / ".env"
    if env.exists():
        for line in env.read_text(encoding="utf-8").splitlines():
            if line.startswith("ECHOWAVE_SERVICE_KEY="):
                values.append(line.split("=", 1)[1].strip())
    return [value for value in values if len(value) >= 8]


def readme(files: list[str], checkpoint_sha: str) -> str:
    commit = git("log", "-1", "--format=%h %s").strip()
    changed = [line for line in git("status", "--porcelain").splitlines() if not line[3:].startswith(EXCLUDED_PREFIXES)]
    return f"""# EchoWave: codebase and trained checkpoint

Packaged {datetime.now():%Y-%m-%d %H:%M}. Branch `feature/backend-skeleton`, last commit `{commit}`; the package is the
working tree, so it also contains {len(changed)} uncommitted change(s) (new and modified files).

## Contents

- `codebase/`: {len(files)} source files (the .NET 10 backend and WPF desktop client under `backend/`, the FastAPI
  inference service under `services/inference/`, the CAMUS U-Net training and evaluation code under `src/ultrasound/`,
  tests, design documents under `docs/`). Start with `codebase/README.md` and `codebase/docs/design/DECISIONS.md`.
- `checkpoint/camus_unet.pt`: the trained U-Net (`camus-unet`, version `{checkpoint_sha[:12]}`, SHA-256
  `{checkpoint_sha}`). Place it at `models/camus_unet.pt` in the repository.

## Not included

- The CAMUS dataset (obtain it from the CAMUS challenge site under its licence) and every CAMUS-derived result
  (videos, overlays, evaluation tables); the evaluation report is shared separately.
- Secrets: the configuration holds placeholders only (`set-with-dotnet-user-secrets`, `.env.example`). Set your own
  keys with `dotnet user-secrets` and `services/inference/.env` as `codebase/README.md` describes.

## Key evaluation scripts

- `services/inference/scripts/calibrate_threshold.py --temporal`: anchor-tracking calibration (validation 401-450, test 451-500).
- `services/inference/scripts/detailed_metrics.py`: structure-wise and lesion-wise Dice, IoU, sensitivity, specificity.
- `services/inference/scripts/robustness_eval.py`: baselines and degraded anchors.
- `services/inference/scripts/professor_report.py`: regenerates the evaluation report from those results.

The checkpoint was trained on CAMUS; use it for review and research only, and keep CAMUS-derived material private.
"""


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=REPO_ROOT / "outputs" / "share")
    args = parser.parse_args()

    files = sorted(path for path in git("ls-files", "-co", "--exclude-standard").splitlines()
                   if not path.startswith(EXCLUDED_PREFIXES) and (REPO_ROOT / path).is_file())
    secrets = secret_values()
    if not secrets:
        raise SystemExit("Could not read the API's user secrets to check the files against; nothing was written.")
    for path in files:
        content = (REPO_ROOT / path).read_bytes()
        if any(secret.encode() in content for secret in secrets):
            raise SystemExit(f"{path} contains a real secret value; remove it before packaging. Nothing was written.")

    checkpoint_sha = hashlib.sha256(CHECKPOINT.read_bytes()).hexdigest()
    args.out.mkdir(parents=True, exist_ok=True)
    package = args.out / f"EchoWave_codebase_{datetime.now():%Y%m%d}.zip"
    partial = package.with_suffix(".zip.partial")
    with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED) as archive:
        for path in files:
            archive.write(REPO_ROOT / path, f"codebase/{path}")
        archive.write(CHECKPOINT, "checkpoint/camus_unet.pt")
        archive.writestr("README.md", readme(files, checkpoint_sha))
        archive.writestr("manifest.json", json.dumps({"files": files, "checkpointSha256": checkpoint_sha}, indent=2))
    partial.replace(package)
    print(f"{len(files)} files and the checkpoint ({CHECKPOINT.stat().st_size / 1e6:.1f} MB), checked against "
          f"{len(secrets)} secret values: {package} ({package.stat().st_size / 1e6:.1f} MB)")


if __name__ == "__main__":
    main()
