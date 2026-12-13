"""Auto-label one user-drawn box across the video (gradient template matching + synthetic pastes) into a COCO dataset."""
import json
import os
import random
import shutil

import cv2
import numpy as np

from common import grab, read_every

DS_WIDTH = 960            # training images are saved at (at most) this width
POS_THR, NEG_THR = 0.45, 0.20   # gradient-NCC thresholds (between = ambiguous, dropped)
MIN_SAMPLES = 80
MAX_SAMPLES = 360         # memory cap (half-res frames are kept in RAM)
SEQUENTIAL_MAX = 600      # frames up to this many samples are decoded in one pass; longer videos are seeked
MARGIN = 0.15             # the rough box is widened by this before the tight box is derived
MIN_SYNTH = 100
VALID_DIV = 7


def _grad(rgb):
    g = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY).astype(np.float32)
    return cv2.magnitude(cv2.Sobel(g, cv2.CV_32F, 1, 0, ksize=3), cv2.Sobel(g, cv2.CV_32F, 0, 1, ksize=3))


def _iou(a, b):
    ix = max(0, min(a[2], b[2]) - max(a[0], b[0]))
    iy = max(0, min(a[3], b[3]) - max(a[1], b[1]))
    i = ix * iy
    u = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - i
    return i / u if u > 0 else 0.0


def sample_scaled(path, info, ats, scale, on_progress) -> tuple[list[np.ndarray], list[int]]:
    """Scaled frames by FRAME INDEX every 0.5 s (>= MIN_SAMPLES), always including the frame at every `ats` second.
    Returns the frames and, per entry of ats, its index into them."""
    fps, total = info["fps"], max(1, info["frames"])
    step = max(1, int(round(fps * 0.5)))
    step = max(step, total // MAX_SAMPLES, 1)
    if total / step < MIN_SAMPLES:   # short clip: denser sampling
        step = max(1, total // MIN_SAMPLES)
    want = max(1, total // step)
    i_draws = [min(total - 1, max(0, int(round(at * fps)))) for at in ats]
    off = i_draws[0] % step
    frames: list[np.ndarray] = []
    idx: list[int] = []

    def put(n, f):
        frames.append(cv2.resize(f, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA) if scale != 1 else f)
        idx.append(n)
        if len(frames) % 20 == 0:
            on_progress(min(0.5, len(frames) / want * 0.5), f"读取画面 {len(frames)}/{want}")

    if total / step <= SEQUENTIAL_MAX:
        for n, f in read_every(path, info, step, off):
            put(n, f)
    else:
        for n in range(off, total, step):
            f = grab(path, info, n / fps)
            if f is not None:
                put(n, f)
    for i_draw, at in zip(i_draws, ats):
        if i_draw not in idx:   # decoding may end a frame early, or the box is off the grid
            f = grab(path, info, at)
            if f is not None:
                put(i_draw, f)
    order = sorted(range(len(idx)), key=lambda k: idx[k])
    frames = [frames[k] for k in order]
    idx = [idx[k] for k in order]
    return frames, [idx.index(i) if i in idx else 0 for i in i_draws]


def _label_box(frames, grads, i_draw, box, s):
    """Two-pass template matching of one user box over all sampled frames -> labeler dict."""
    gh, gw = grads[0].shape
    bx, by, bw, bh = (int(round(v * s)) for v in box)
    bx, by = max(0, min(bx, gw - 8)), max(0, min(by, gh - 8))
    bw, bh = max(8, min(bw, gw - bx)), max(8, min(bh, gh - by))

    # widened box E around the rough box; core = inner 70% of the rough box (little background in it)
    mx, my = int(bw * MARGIN), int(bh * MARGIN)
    ex, ey = max(0, bx - mx), max(0, by - my)
    ew, eh = min(gw, bx + bw + mx) - ex, min(gh, by + bh + my) - ey
    cx, cy = int(bw * 0.15), int(bh * 0.15)
    core = grads[i_draw][by + cy:by + bh - cy, bx + cx:bx + bw - cx]
    core_off = (bx + cx - ex, by + cy - ey)   # core position inside E

    def match_all(tmpl):
        out = []
        for g in grads:
            r = cv2.matchTemplate(g, tmpl, cv2.TM_CCOEFF_NORMED)
            _, v, _, loc = cv2.minMaxLoc(r)
            out.append((float(v), loc))
        return out

    def persistence(matches, pos, w, h, ref):
        stack = []
        for i in pos:
            x, y = matches[i][1]
            c = grads[i][y:y + h, x:x + w]
            if c.shape == (h, w):
                stack.append(c > max(20.0, np.percentile(c, 70)))
        return np.mean(stack, 0) if len(stack) >= 3 else (ref > np.percentile(ref, 70)).astype(np.float32)

    def tight_of(pers, w, h, thr):
        pm = (pers >= thr).astype(np.uint8)
        ys, xs = np.nonzero(pm)
        if len(xs) > 0.01 * pm.size:
            x0, y0, x1, y1 = xs.min(), ys.min(), xs.max() + 1, ys.max() + 1
        else:
            x0, y0, x1, y1 = 0, 0, w, h
        return max(0, x0 - 2), max(0, y0 - 2), min(w, x1 + 2), min(h, y1 + 2), pm

    # pass 1: where does the core go; which edges inside E move with it -> tight box
    cm = match_all(core)
    matches = [(v, (l[0] - core_off[0], l[1] - core_off[1])) for v, l in cm]
    pos = [i for i, (v, l) in enumerate(matches) if v >= POS_THR and 0 <= l[0] <= gw - ew and 0 <= l[1] <= gh - eh]
    pers = persistence(matches, pos, ew, eh, grads[i_draw][ey:ey + eh, ex:ex + ew])
    a0, b0, a1, b1, _ = tight_of(pers, ew, eh, 0.5)
    matches[i_draw] = (1.0, (ex, ey))
    # pass 2: re-template on the tight box (drops background edges of the rough box)
    tx, ty = ex + a0, ey + b0
    tw, th = max(8, a1 - a0), max(8, b1 - b0)
    tmpl = grads[i_draw][ty:ty + th, tx:tx + tw]
    matches = match_all(tmpl)
    pos = [i for i, (v, _) in enumerate(matches) if v >= POS_THR]
    neg = [i for i, (v, _) in enumerate(matches) if v < NEG_THR]
    pers = persistence(matches, pos, tw, th, tmpl)
    x0, y0, x1, y1, pm = tight_of(pers, tw, th, 0.4)
    alpha = cv2.GaussianBlur(cv2.dilate(pm, np.ones((5, 5), np.uint8)).astype(np.float32), (7, 7), 0)
    alpha = np.clip(alpha * 1.5, 0, 1)[y0:y1, x0:x1]
    px, py = tx, ty   # the drawn frame is an exact match
    patch = frames[i_draw][py + y0:py + y1, px + x0:px + x1].copy()

    def inst_box(i):
        x, y = matches[i][1]
        return [x + x0, y + y0, x1 - x0, y1 - y0]

    return {"matches": matches, "pos": pos, "neg": neg, "inst": inst_box, "patch": patch, "alpha": alpha}


def build_dataset(path, info, boxes, out_dir, interval, on_progress) -> str:
    """COCO dataset (train/valid) for one selection, from the user's boxes = [(at seconds, (x, y, w, h))]. Returns out_dir."""
    rng = random.Random(0)
    W0, H0 = info["width"], info["height"]
    s = min(1.0, DS_WIDTH / W0)
    frames, i_draws = sample_scaled(path, info, [at for at, _ in boxes], s, on_progress)
    if not frames:
        raise RuntimeError("无法读取视频画面")
    grads = [_grad(f) for f in frames]
    labelers = [_label_box(frames, grads, i, b, s) for i, (_, b) in zip(i_draws, boxes)]
    i_draw = i_draws[0]
    pos_sets = [set(L["pos"]) for L in labelers]
    pos = sorted(set().union(*pos_sets))
    neg_sets = [set(L["neg"]) for L in labelers]
    neg = [i for i in range(len(frames)) if i not in pos_sets[0] and all(i in n for n in neg_sets)]   # no box anywhere
    on_progress(0.6, f"匹配 {len(pos)} 正 / {len(neg)} 负")

    def inst_boxes(i):
        out = []
        for L, ps in zip(labelers, pos_sets):
            if i in ps:
                b = L["inst"](i)
                if all(_iou((b[0], b[1], b[0] + b[2], b[1] + b[3]), (o[0], o[1], o[0] + o[2], o[1] + o[3])) < 0.9 for o in out):
                    out.append(b)
        return out

    images: list[tuple[np.ndarray, list]] = []
    for i in pos:
        images.append((frames[i], inst_boxes(i)))
    for i in neg:
        images.append((frames[i], []))
    bases = pos + neg
    for _ in range(max(MIN_SYNTH, len(images))):
        i = rng.choice(bases) if bases else i_draw
        img = frames[i].copy()
        boxes = inst_boxes(i)
        for _c in range(rng.choice([1, 1, 2])):
            L = rng.choice(labelers) if len(labelers) > 1 else labelers[0]
            patch, alpha = L["patch"], L["alpha"]
            ph, pw = patch.shape[:2]
            sc, op = rng.uniform(0.75, 1.3), rng.uniform(0.6, 1.0)
            w2, h2 = max(4, int(pw * sc)), max(4, int(ph * sc))
            if w2 >= img.shape[1] - 2 or h2 >= img.shape[0] - 2:
                continue
            for _try in range(20):
                x2, y2 = rng.randint(0, img.shape[1] - w2), rng.randint(0, img.shape[0] - h2)
                if all(_iou((x2, y2, x2 + w2, y2 + h2), (b[0], b[1], b[0] + b[2], b[1] + b[3])) == 0 for b in boxes):
                    break
            else:
                continue
            p2 = cv2.resize(patch, (w2, h2)).astype(np.float32)
            a2 = cv2.resize(alpha, (w2, h2))[..., None] * op
            roi = img[y2:y2 + h2, x2:x2 + w2].astype(np.float32)
            img[y2:y2 + h2, x2:x2 + w2] = (roi * (1 - a2) + p2 * a2).astype(np.uint8)
            boxes.append([x2, y2, w2, h2])
        images.append((img, boxes))

    shutil.rmtree(out_dir, ignore_errors=True)
    idx = list(range(len(images)))
    rng.shuffle(idx)
    n_val = max(8, len(idx) // VALID_DIV)
    for split, ids in (("valid", idx[:n_val]), ("train", idx[n_val:])):
        d = os.path.join(out_dir, split)
        os.makedirs(d, exist_ok=True)
        coco = {"images": [], "annotations": [], "categories": [{"id": 0, "name": "logo", "supercategory": "none"}]}
        aid = 0
        for j, ii in enumerate(ids):
            img, boxes = images[ii]
            fn = f"{ii:05d}.jpg"
            cv2.imwrite(os.path.join(d, fn), cv2.cvtColor(img, cv2.COLOR_RGB2BGR), [cv2.IMWRITE_JPEG_QUALITY, 92])
            coco["images"].append({"id": j, "file_name": fn, "width": img.shape[1], "height": img.shape[0]})
            for b in boxes:
                x, y, w, h = (float(v) for v in b)
                coco["annotations"].append({"id": aid, "image_id": j, "category_id": 0, "bbox": [x, y, w, h], "area": w * h,
                                            "iscrowd": 0, "segmentation": [[x, y, x + w, y, x + w, y + h, x, y + h]]})
                aid += 1
        with open(os.path.join(d, "_annotations.coco.json"), "w") as fh:
            json.dump(coco, fh)
    on_progress(1.0, f"标注完成：{len(pos)} 正样本，{len(neg)} 负样本，合成 {len(images) - len(pos) - len(neg)}")
    return out_dir
