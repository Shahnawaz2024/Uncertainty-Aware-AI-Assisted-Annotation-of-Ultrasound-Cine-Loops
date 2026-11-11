"""Train the U-Net on CAMUS ED/ES frames.

    python -m ultrasound.train --epochs 40

Refuses to replace an existing model unless --overwrite is given.
"""

import argparse
import time
from pathlib import Path

import numpy as np
import torch
from torch.utils.data import DataLoader

from ultrasound import FOREGROUND_CLASSES, camus
from ultrasound.dataset import CamusFrames
from ultrasound.inference import best_device
from ultrasound.model import UNet, segmentation_loss


@torch.no_grad()
def validation_dice(model: UNet, loader: DataLoader, device: torch.device) -> float:
    """Mean foreground Dice over the validation set, at training resolution."""
    model.eval()
    scores = []
    for images, masks in loader:
        preds = model(images.to(device)).argmax(dim=1).cpu()
        for cls in FOREGROUND_CLASSES:
            p, g = preds == cls, masks == cls
            total = (p.sum() + g.sum()).item()
            scores.append(2 * (p & g).sum().item() / total if total else 1.0)
    return float(np.mean(scores))


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=camus.DEFAULT_ROOT)
    parser.add_argument("--epochs", type=int, default=40)
    parser.add_argument("--batch-size", type=int, default=16)
    parser.add_argument("--lr", type=float, default=1e-3)
    parser.add_argument("--out", type=Path, default=Path("models/camus_unet.pt"))
    parser.add_argument("--overwrite", action="store_true", help="replace an existing model at --out")
    args = parser.parse_args()
    if args.out.exists() and not args.overwrite:
        parser.error(f"{args.out} already exists. Pass --overwrite to replace it, or --out to save elsewhere.")
    # Checkpoints go to a side file until training finishes, so an interrupted run
    # never leaves a half-trained model where evaluate.py looks for one.
    partial = args.out.with_name(args.out.name + ".partial")

    torch.manual_seed(0)
    device = best_device()
    print(f"device: {device}; loading data...")
    train_set = CamusFrames(camus.split_patients("train"), args.root, augment=True)
    val_set = CamusFrames(camus.split_patients("val"), args.root)
    train_loader = DataLoader(train_set, batch_size=args.batch_size, shuffle=True)
    val_loader = DataLoader(val_set, batch_size=args.batch_size)
    print(f"train frames: {len(train_set)}, val frames: {len(val_set)}")

    config = {"in_channels": 1, "num_classes": 4, "base": 32, "dropout": 0.1}
    model = UNet(**config).to(device)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=args.epochs)
    args.out.parent.mkdir(parents=True, exist_ok=True)

    best = -1.0
    for epoch in range(1, args.epochs + 1):
        start = time.time()
        model.train()
        losses = []
        for images, masks in train_loader:
            images, masks = images.to(device), masks.to(device)
            loss = segmentation_loss(model(images), masks)
            optimizer.zero_grad()
            loss.backward()
            optimizer.step()
            losses.append(loss.item())
        scheduler.step()
        dice = validation_dice(model, val_loader, device)
        marker = ""
        if dice > best:
            best = dice
            torch.save({"config": config, "state_dict": model.state_dict(), "epoch": epoch, "val_dice": dice}, partial)
            marker = "  (saved)"
        print(f"epoch {epoch:3d}  loss {np.mean(losses):.4f}  val dice {dice:.4f}  {time.time() - start:.0f}s{marker}", flush=True)
    partial.replace(args.out)
    print(f"best val dice {best:.4f} -> {args.out}")


if __name__ == "__main__":
    main()
