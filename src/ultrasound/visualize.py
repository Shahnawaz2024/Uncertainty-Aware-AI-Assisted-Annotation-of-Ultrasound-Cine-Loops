"""Overlay segmentations on ultrasound frames without hiding the image."""

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from matplotlib.patches import Patch
from skimage.segmentation import find_boundaries

from ultrasound import CLASS_NAMES, FOREGROUND_CLASSES

# Colour-blind-friendly colours (Okabe-Ito).
COLORS = {1: (230, 159, 0), 2: (86, 180, 233), 3: (0, 158, 115)}


def overlay(image: np.ndarray, mask: np.ndarray, alpha: float = 0.35, contour: bool = True) -> np.ndarray:
    """Blend class colours into the image at `alpha`, only where the mask is foreground.

    Background pixels are left untouched, and a solid outline keeps each structure's
    edge visible even at low opacity.
    """
    rgb = np.repeat(image[..., None], 3, axis=-1).astype(np.float32)
    for cls, color in COLORS.items():
        region = mask == cls
        rgb[region] = (1 - alpha) * rgb[region] + alpha * np.array(color, dtype=np.float32)
        if contour:
            rgb[find_boundaries(region, mode="inner")] = color
    return rgb.astype(np.uint8)


def _legend(ax) -> None:
    handles = [
        Patch(
            color=(COLORS[c][0] / 255, COLORS[c][1] / 255, COLORS[c][2] / 255),
            label=CLASS_NAMES[c],
        )
        for c in FOREGROUND_CLASSES
    ]
    ax.legend(handles=handles, loc="lower center", ncol=3, fontsize=8, frameon=False, bbox_to_anchor=(0.5, -0.12))


def comparison_figure(image, gt, pred, scores, title: str, alpha: float = 0.35, uncertainty=None):
    """Image | ground truth | prediction (| uncertainty), with per-class Dice/IoU in the title."""
    panels = [("Image", image), ("Ground truth", overlay(image, gt, alpha)), ("Prediction", overlay(image, pred, alpha))]
    fig, axes = plt.subplots(1, len(panels) + (uncertainty is not None), figsize=(4.2 * (len(panels) + (uncertainty is not None)), 4.2))
    for ax, (name, panel) in zip(axes, panels):
        ax.imshow(panel, cmap="gray" if panel.ndim == 2 else None)
        ax.set_title(name)
        ax.axis("off")
    if uncertainty is not None:
        shown = axes[-1].imshow(uncertainty, cmap="magma")
        axes[-1].set_title("Uncertainty (entropy)")
        axes[-1].axis("off")
        fig.colorbar(shown, ax=axes[-1], fraction=0.046)
    _legend(axes[1])
    text = "   ".join(f"{CLASS_NAMES[c]}: Dice {s['dice']:.2f} / IoU {s['iou']:.2f}" for c, s in scores.items())
    fig.suptitle(f"{title}\n{text}", fontsize=10)
    fig.tight_layout()
    return fig


def opacity_figure(image, mask, title: str, alphas=(0.3, 0.35, 0.4, 0.5)):
    """The same prediction at several opacities, to pick the most readable one."""
    fig, axes = plt.subplots(1, len(alphas), figsize=(4 * len(alphas), 4))
    for ax, alpha in zip(axes, alphas):
        ax.imshow(overlay(image, mask, alpha))
        ax.set_title(f"opacity {alpha:.0%}")
        ax.axis("off")
    _legend(axes[len(alphas) // 2])
    fig.suptitle(title)
    fig.tight_layout()
    return fig
