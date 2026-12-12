"""Overlay presence inside a user-drawn area, and a guess whether a box is a trackable logo (detector) or an area."""
import cv2
import numpy as np

from common import grab

RING = 0.5                # outside ring width as a fraction of the box size
EPS = 2.0                 # edge magnitude floor (8-bit Sobel units) so flat regions do not blow the ratio up
RATIO_FULL = 1.6          # inside/outside edge ratio that counts as "overlay shown" without calibration
ABSENT_BELOW = 0.35       # log-ratio: the box looks like its surroundings (spike: empty regions stay within -0.6..0.7)
PRESENT_ABOVE = 0.8       # log-ratio: clearly more edges than the surroundings (spike: shown overlays 0.75..3.5)
MIN_SHARE = 0.08          # both the absent and the present group need this share of the samples
MATCH_SCORE = 0.45        # gradient NCC that counts as "the drawn thing is here"
MIN_DETECTOR_RATE = 0.4   # below this share of matching samples the box is an area (marquee 2/80, rotating text 21/80, static ~80/80)
PROBE_SAMPLES = 24
PROBE_WIDTH = 960


def _edges(gray):
    return cv2.magnitude(cv2.Sobel(gray, cv2.CV_32F, 1, 0, ksize=3), cv2.Sobel(gray, cv2.CV_32F, 0, 1, ksize=3))


def band_feature(frame, box) -> float:
    """log(edge density inside the box / edge density in the ring around it)."""
    x, y, w, h = box
    H, W = frame.shape[:2]
    pad = max(8, int(min(w, h) * RING))
    x0, y0, x1, y1 = max(0, x - pad), max(0, y - pad), min(W, x + w + pad), min(H, y + h + pad)
    e = _edges(cv2.cvtColor(frame[y0:y1, x0:x1], cv2.COLOR_RGB2GRAY))
    ix0, iy0 = x - x0, y - y0
    inner = e[iy0:iy0 + h, ix0:ix0 + w]
    ring_area = e.size - inner.size
    if inner.size == 0 or ring_area <= 0:
        return 0.0   # the box fills the frame: nothing to compare with
    outside = (e.sum() - inner.sum()) / ring_area
    return float(np.log((inner.mean() + EPS) / (outside + EPS)))


def presence(frames: list[np.ndarray], box) -> list[float]:
    """0..1 per frame: how likely an overlay is shown inside box (single-frame rule; scans use calibrate() over the whole video)."""
    lo, hi = 0.0, float(np.log(RATIO_FULL))
    return [float(min(1.0, max(0.0, (band_feature(f, box) - lo) / (hi - lo)))) for f in frames]


def calibrate(features: list[float]) -> list[float]:
    """Presence per sample from the band features of the WHOLE video. The overlay only counts as switching on and off when
    both clearly-absent and clearly-present samples exist; otherwise it cannot be told from the picture (a feature that
    merely drifts with the scene) and every sample counts as present."""
    f = np.asarray(features, np.float64)
    if len(f) < 6:
        return [1.0] * len(f)
    absent, shown = (f < ABSENT_BELOW).mean(), (f >= PRESENT_ABOVE).mean()
    if absent < MIN_SHARE or shown < MIN_SHARE:
        return [1.0] * len(f)
    return [float(min(1.0, max(0.0, (v - ABSENT_BELOW) / (PRESENT_ABOVE - ABSENT_BELOW)))) for v in f]


def suggest_mode(path, info, at, box, interval) -> tuple[str, float]:
    """('area'|'detector', match_rate): share of sampled frames in which the box content is found again anywhere."""
    x, y, w, h = box
    ref = grab(path, info, at)
    if ref is None:
        return "detector", 1.0
    s = min(1.0, PROBE_WIDTH / info["width"])

    def grad(rgb):
        g = cv2.cvtColor(cv2.resize(rgb, None, fx=s, fy=s, interpolation=cv2.INTER_AREA) if s != 1 else rgb, cv2.COLOR_RGB2GRAY)
        g = g.astype(np.float32)
        return cv2.magnitude(cv2.Sobel(g, cv2.CV_32F, 1, 0, ksize=3), cv2.Sobel(g, cv2.CV_32F, 0, 1, ksize=3))

    bx, by, bw, bh = (int(round(v * s)) for v in box)
    cx, cy = int(bw * 0.15), int(bh * 0.15)
    core = grad(ref)[by + cy:by + bh - cy, bx + cx:bx + bw - cx]
    if core.shape[0] < 8 or core.shape[1] < 8:
        return "detector", 1.0
    hits = total = 0
    duration = max(info["duration"], 0.1)
    for k in range(PROBE_SAMPLES):
        f = grab(path, info, duration * (k + 0.5) / PROBE_SAMPLES)
        if f is None:
            continue
        g = grad(f)
        if g.shape[0] < core.shape[0] or g.shape[1] < core.shape[1]:
            continue
        _, score, _, _ = cv2.minMaxLoc(cv2.matchTemplate(g, core, cv2.TM_CCOEFF_NORMED))
        total += 1
        hits += score >= MATCH_SCORE
    rate = hits / total if total else 1.0
    return ("area" if rate < MIN_DETECTOR_RATE else "detector"), rate
