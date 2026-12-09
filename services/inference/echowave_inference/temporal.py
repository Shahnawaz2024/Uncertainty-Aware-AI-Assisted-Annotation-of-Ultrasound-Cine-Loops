"""Propagate trusted masks through adjacent frames: in both directions between trusted frames, and from one side
before the first trusted frame and after the last one (DECISIONS 36)."""

import cv2
import numpy as np
from numpy.typing import NDArray

Gray = NDArray[np.uint8]
Mask = NDArray[np.bool_]


def directional_masks(images: list[Gray], anchor: Gray) -> list[Mask]:
    """Track one anchor using dense optical flow and inverse sampling at each step."""
    height, width = anchor.shape
    # Estimate flow at bounded resolution, then apply it to the original mask grid.
    scale = min(1.0, 256 / max(height, width))
    flow_width, flow_height = max(1, round(width * scale)), max(1, round(height * scale))
    grid_x, grid_y = np.meshgrid(np.arange(width, dtype=np.float32), np.arange(height, dtype=np.float32))
    previous = cv2.resize(images[0], (flow_width, flow_height), interpolation=cv2.INTER_AREA)
    mask = (anchor != 0).astype(np.uint8)
    results = [mask.astype(bool)]
    for image in images[1:]:
        current = cv2.resize(image, (flow_width, flow_height), interpolation=cv2.INTER_AREA)
        # A destination pixel samples the source at its corresponding location in the previous frame.
        flow = cv2.calcOpticalFlowFarneback(current, previous, None, 0.5, 3, 21, 3, 5, 1.2, 0)  # pyright: ignore[reportCallIssue, reportArgumentType]
        flow = cv2.resize(flow, (width, height), interpolation=cv2.INTER_LINEAR)
        mask = cv2.remap(mask, grid_x + flow[..., 0] * (width / flow_width),
                         grid_y + flow[..., 1] * (height / flow_height), cv2.INTER_NEAREST)
        results.append(mask.astype(bool))
        previous = current
    return results


def bidirectional_masks(images: list[Gray], anchors: dict[int, Gray]) -> dict[int, tuple[Mask, Mask]]:
    """Start each pass at the nearest trusted frame on its side."""
    result = {}
    indices = sorted(anchors)
    for start, end in zip(indices, indices[1:]):
        if end - start < 2:
            continue
        interval = images[start:end + 1]
        forward = directional_masks(interval[:-1], anchors[start])
        backward = directional_masks(interval[:0:-1], anchors[end])
        for index in range(start + 1, end):
            result[index] = forward[index - start], backward[end - index]
    return result


def one_sided_masks(images: list[Gray], anchors: dict[int, Gray]) -> dict[int, Mask]:
    """The frames before the first trusted frame and after the last one, each tracked from that trusted frame only."""
    indices = sorted(anchors)
    first, last = indices[0], indices[-1]
    result: dict[int, Mask] = {}
    if first > 0:
        backward = directional_masks(images[first::-1], anchors[first])  # frames first, first - 1, ..., 0
        for step, mask in enumerate(backward[1:], start=1):
            result[first - step] = mask
    if last < len(images) - 1:
        forward = directional_masks(images[last:], anchors[last])
        for step, mask in enumerate(forward[1:], start=1):
            result[last + step] = mask
    return result


def fuse_one_sided(track: Mask, segmentation: Mask) -> tuple[Mask, float]:
    """A frame tracked from one side: the track (the U-Net mask if the track is lost), largest region only.

    With one track there is no second track to compare, so the agreement A is the Dice overlap of the track and the
    U-Net mask, measured before the cleanup. On CAMUS this score flagged no fewer bad frames than R = 1 - U while
    flagging far fewer good ones (DECISIONS, "Where the anchors go")."""
    area = int(track.sum() + segmentation.sum())
    agreement = 2 * int((track & segmentation).sum()) / area if area else 0.0
    return largest_region(track if track.any() else segmentation), agreement


def largest_region(mask: Mask) -> Mask:
    """Only the largest connected region (8-connectivity). Each target structure is one region, so smaller pieces
    are tracking leftovers. Holes are kept: a closed myocardium ring must not be filled."""
    count, labels, stats, _ = cv2.connectedComponentsWithStats(mask.astype(np.uint8), connectivity=8)
    if count <= 2:  # background plus at most one region
        return mask
    largest = 1 + int(np.argmax(stats[1:, cv2.CC_STAT_AREA]))
    return labels == largest


def fuse_masks(forward: Mask, backward: Mask, segmentation: Mask) -> tuple[Mask, float]:
    """Use directional consensus where both masks agree and U-Net elsewhere; keep the largest region.

    The agreement A is measured on the two tracks as they are, before the cleanup."""
    area = int(forward.sum() + backward.sum())
    overlap = forward & backward
    agreement = 2 * int(overlap.sum()) / area if area else 0.0
    # If tracking loses an entire mask, retain the image-based segmentation.
    if not forward.any() or not backward.any():
        return largest_region(segmentation), agreement
    return largest_region(overlap | ((forward ^ backward) & segmentation)), agreement
