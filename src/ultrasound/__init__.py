"""Ultrasound cine-loop segmentation: CAMUS loading, U-Net baseline, metrics and visualisation."""

CLASS_NAMES = {0: "background", 1: "LV cavity", 2: "myocardium", 3: "left atrium"}
FOREGROUND_CLASSES = (1, 2, 3)
