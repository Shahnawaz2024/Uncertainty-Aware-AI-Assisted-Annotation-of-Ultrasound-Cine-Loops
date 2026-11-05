"""Run a trained U-Net on full-resolution CAMUS frames."""

from pathlib import Path

import cv2
import numpy as np
import torch

from ultrasound.model import UNet
from ultrasound.preprocessing import normalize, resize_image, resize_mask


def best_device() -> torch.device:
    if torch.cuda.is_available():
        return torch.device("cuda")
    if torch.backends.mps.is_available():
        return torch.device("mps")
    return torch.device("cpu")


def load_model(path: Path, device: torch.device) -> UNet:
    checkpoint = torch.load(path, map_location=device)
    model = UNet(**checkpoint["config"]).to(device)
    model.load_state_dict(checkpoint["state_dict"])
    return model.eval()


@torch.no_grad()
def predict(model: UNet, image: np.ndarray, device: torch.device, mc_samples: int = 0) -> tuple[np.ndarray, np.ndarray | None]:
    """Return (label map at the image's original size, entropy map or None).

    With mc_samples > 0, dropout stays on and the softmax is averaged over that many
    passes (Monte-Carlo dropout); the entropy of the average is the uncertainty.
    """
    x = torch.from_numpy(normalize(resize_image(image)))[None, None].to(device)
    if mc_samples:
        for module in model.modules():
            if isinstance(module, torch.nn.Dropout2d):
                module.train()
        probs = torch.stack([model(x).softmax(dim=1) for _ in range(mc_samples)]).mean(0)
        model.eval()
    else:
        probs = model(x).softmax(dim=1)
    probs = probs[0].cpu().numpy()
    label = resize_mask(probs.argmax(0).astype(np.uint8), image.shape)
    if not mc_samples:
        return label, None
    entropy = -(probs * np.log(probs + 1e-8)).sum(0).astype(np.float32)
    return label, cv2.resize(entropy, image.shape[::-1], interpolation=cv2.INTER_LINEAR)
