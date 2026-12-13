"""Per-frame removal regions (box + optional mask) built from scan samples."""
import bisect
import json
import math
import sys
from typing import Iterator

import cv2
import numpy as np

# x, y, w, h, mask (h x w uint8 0/255); None = the whole box
Region = tuple[int, int, int, int, np.ndarray | None]

MIN_IOU = 0.1


def load_samples(path, threshold) -> list[tuple[float, list[dict]]]:
    """Samples from a scan jsonl, detections below threshold dropped, sorted by time."""
    samples = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            row = json.loads(line)
            dets = [d for d in row.get("dets", []) if d.get("score", 1.0) >= threshold]
            samples.append((float(row["t"]), dets))
    samples.sort(key=lambda s: s[0])
    return samples


def _iou(a, b) -> float:
    ix = max(0, min(a["x"] + a["w"], b["x"] + b["w"]) - max(a["x"], b["x"]))
    iy = max(0, min(a["y"] + a["h"], b["y"] + b["h"]) - max(a["y"], b["y"]))
    inter = ix * iy
    union = a["w"] * a["h"] + b["w"] * b["h"] - inter
    return inter / union if union > 0 else 0.0


def _center_close(a, b) -> bool:
    dist = math.hypot((a["x"] + a["w"] / 2) - (b["x"] + b["w"] / 2), (a["y"] + a["h"] / 2) - (b["y"] + b["h"] / 2))
    return dist <= (math.hypot(a["w"], a["h"]) + math.hypot(b["w"], b["h"])) / 2


def _pair(d0, d1) -> list[tuple[int, int]]:
    """Greedy pairing: best IoU (>= MIN_IOU) first, then by centre distance for the rest."""
    pairs, used0, used1 = [], set(), set()
    cands = sorted(((_iou(a, b), i, j) for i, a in enumerate(d0) for j, b in enumerate(d1)), reverse=True)
    for v, i, j in cands:
        if v >= MIN_IOU and i not in used0 and j not in used1:
            pairs.append((i, j))
            used0.add(i)
            used1.add(j)
    for i, a in enumerate(d0):
        if i in used0:
            continue
        best = None
        for j, b in enumerate(d1):
            if j in used1 or not _center_close(a, b):
                continue
            dist = math.hypot((a["x"] + a["w"] / 2) - (b["x"] + b["w"] / 2), (a["y"] + a["h"] / 2) - (b["y"] + b["h"] / 2))
            if best is None or dist < best[0]:
                best = (dist, j)
        if best:
            pairs.append((i, best[1]))
            used0.add(i)
            used1.add(best[1])
    return pairs


def _raster(det, w, h) -> np.ndarray | None:
    """Mask of a detection's polygon, w x h, placed relative to the detection box; None without polygon."""
    poly = det.get("poly")
    if not poly:
        return None
    m = np.zeros((det["h"], det["w"]), np.uint8)
    pts = np.array([[p[0] - det["x"], p[1] - det["y"]] for p in poly], np.int32)
    cv2.fillPoly(m, [pts], 255)
    if (det["w"], det["h"]) != (w, h):
        m = cv2.resize(m, (w, h), interpolation=cv2.INTER_NEAREST)
    return m


def _plain(det) -> Region:
    return det["x"], det["y"], det["w"], det["h"], _raster(det, det["w"], det["h"])


def _blend(a, b, k) -> Region:
    x = round(a["x"] + (b["x"] - a["x"]) * k)
    y = round(a["y"] + (b["y"] - a["y"]) * k)
    w = max(1, round(a["w"] + (b["w"] - a["w"]) * k))
    h = max(1, round(a["h"] + (b["h"] - a["h"]) * k))
    return x, y, w, h, _raster(a if k < 0.5 else b, w, h)


def _grow(region: Region, dilate: int, size) -> Region | None:
    """Expand mask and box by dilate pixels (ellipse kernel), clipped to the frame."""
    x, y, w, h, m = region
    W, H = size
    d = max(0, int(dilate))
    x0, y0, x1, y1 = max(0, x - d), max(0, y - d), min(W, x + w + d), min(H, y + h + d)
    if x1 <= x0 or y1 <= y0:
        return None
    if m is None:
        return x0, y0, x1 - x0, y1 - y0, None
    if d > 0:
        padded = cv2.copyMakeBorder(m, d, d, d, d, cv2.BORDER_CONSTANT, value=0)
        k = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * d + 1, 2 * d + 1))
        m = cv2.dilate(padded, k)
    # m now covers (x-d, y-d); cut it to the clipped box
    m = m[y0 - (y - d):y1 - (y - d), x0 - (x - d):x1 - (x - d)]
    return x0, y0, x1 - x0, y1 - y0, np.ascontiguousarray(m)


def _in_ranges(t, ranges) -> bool:
    return any(s <= t < e + 1e-6 for s, e in ranges)


def regions_per_frame(samples, interval, fps, first_frame, frame_count, ranges, dilate, size) -> Iterator[list[Region]]:
    """One list of regions per frame (frame k is at (first_frame + k) / fps); empty outside ranges.

    size is (width, height) of the video. Boxes between two samples are interpolated."""
    times = [s[0] for s in samples]
    cache_key, cache = None, None
    for k in range(frame_count):
        t = (first_frame + k) / fps
        if not samples or not _in_ranges(t, ranges):
            yield []
            continue
        raw: list[Region] = []
        if interval <= 0:
            i = bisect.bisect_left(times, t)
            near = [j for j in (i - 1, i) if 0 <= j < len(samples)]
            best = min(near, key=lambda j: abs(times[j] - t), default=None)
            if best is not None and abs(times[best] - t) <= 1 / fps + 1e-6:
                raw = [_plain(d) for d in samples[best][1]]
        else:
            i = bisect.bisect_right(times, t + 1e-9) - 1       # s0 <= t < s1
            half = interval / 2 + 1e-6
            s0 = samples[i] if i >= 0 else None
            s1 = samples[i + 1] if i + 1 < len(samples) else None
            d0 = s0[1] if s0 else []
            d1 = s1[1] if s1 else []
            if cache_key != i:
                cache_key, cache = i, _pair(d0, d1) if (s0 and s1) else []
            paired0 = {a for a, _ in cache}
            paired1 = {b for _, b in cache}
            if s0 and s1:
                span = s1[0] - s0[0]
                kk = (t - s0[0]) / span if span > 0 else 0.0
                raw += [_blend(d0[a], d1[b], kk) for a, b in cache]
            if s0 and t - s0[0] <= half:
                raw += [_plain(d) for a, d in enumerate(d0) if a not in paired0]
            if s1 and s1[0] - t <= half:
                raw += [_plain(d) for b, d in enumerate(d1) if b not in paired1]
        out = []
        for r in raw:
            g = _grow(r, dilate, size)
            if g is not None:
                out.append(g)
        yield out


def static_regions_per_frame(boxes, fps, first_frame, frame_count, ranges, dilate, size) -> Iterator[list[Region]]:
    """The same boxes on every frame inside ranges (area selections without scan samples)."""
    regions = [r for r in (_grow((b["x"], b["y"], b["w"], b["h"], None), dilate, size) for b in boxes) if r]
    for k in range(frame_count):
        yield list(regions) if regions and _in_ranges((first_frame + k) / fps, ranges) else []


if __name__ == "__main__":
    a = {"x": 0, "y": 10, "w": 80, "h": 80, "score": 1.0, "poly": None}
    b = {**a, "x": 100}
    got = list(regions_per_frame([(0.0, [a]), (1.0, [b])], 1.0, 10.0, 0, 8, [[0, 2]], 0, (1920, 1080)))
    ok = len(got[5]) == 1 and got[5][0][0] == 50
    print("masks self-check:", "ok" if ok else f"FAILED {got[5]}")
    sys.exit(0 if ok else 1)
