"""Read the CAMUS echocardiography dataset (NIfTI release).

Arrays are returned upright (rows = depth, apex at the top), as uint8.
Mask labels: 0 background, 1 LV cavity, 2 myocardium, 3 left atrium.
"""

from pathlib import Path

import nibabel as nib
import numpy as np
from nibabel.dataobj_images import DataobjImage

DEFAULT_ROOT = Path("data/camus/database_nifti")
VIEWS = ("2CH", "4CH")
PHASES = ("ED", "ES")

# Patient-level split so no patient appears in more than one set.
# 451-500 matches the test patients of the CAMUS challenge.
SPLITS = {
    "train": range(1, 401),
    "val": range(401, 451),
    "test": range(451, 501),
}


def patient_id(number: int) -> str:
    return f"patient{number:04d}"


def split_patients(split: str) -> list[str]:
    return [patient_id(n) for n in SPLITS[split]]


def read_nifti(path: Path) -> np.ndarray:
    """Read a NIfTI file upright: (H, W) for one frame, (T, H, W) for a sequence, in its stored dtype."""
    img = nib.load(str(path))
    # nib.load is annotated as returning the base FileBasedImage, which has no `dataobj`;
    # NIfTI files load as a DataobjImage subclass, so check for it.
    if not isinstance(img, DataobjImage):
        raise TypeError(f"{path} is not a NIfTI image (got {type(img).__name__})")
    # NIfTI stores (width, height[, time]); transpose so rows are image rows.
    data = np.asarray(img.dataobj)
    return data.T if data.ndim == 2 else np.transpose(data, (2, 1, 0))


def load_frame(patient: str, view: str, phase: str, root: Path = DEFAULT_ROOT) -> tuple[np.ndarray, np.ndarray]:
    """Return (image, mask) for one annotated ED or ES frame."""
    base = Path(root) / patient / f"{patient}_{view}_{phase}"
    image = read_nifti(base.with_name(base.name + ".nii.gz")).astype(np.uint8)
    mask = read_nifti(base.with_name(base.name + "_gt.nii.gz")).astype(np.uint8)
    return image, mask


def load_sequence(patient: str, view: str, root: Path = DEFAULT_ROOT) -> tuple[np.ndarray, np.ndarray | None]:
    """Return (frames, masks) for the ED-to-ES half sequence, each shaped (T, H, W)."""
    base = Path(root) / patient / f"{patient}_{view}_half_sequence"
    frames = read_nifti(base.with_name(base.name + ".nii.gz")).astype(np.uint8)
    gt_path = base.with_name(base.name + "_gt.nii.gz")
    masks = read_nifti(gt_path).astype(np.uint8) if gt_path.exists() else None
    return frames, masks


def read_info(patient: str, view: str, root: Path = DEFAULT_ROOT) -> dict[str, str]:
    """Parse Info_<view>.cfg (ED/ES frame, EF, image quality, ...)."""
    info = {}
    for line in (Path(root) / patient / f"Info_{view}.cfg").read_text().splitlines():
        if ":" in line:
            key, value = line.split(":", 1)
            info[key.strip()] = value.strip()
    return info
