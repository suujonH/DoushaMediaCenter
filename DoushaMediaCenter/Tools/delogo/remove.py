"""Removal run: build per-frame regions from the plan, repaint them window by window, encode the result."""
import json
import os
import subprocess

import numpy as np

from common import probe, progress, read_frames, say
from ltx_engine import (ATTEMPTS, OVERLAP, TEXT_LIMIT, WINDOW, LtxEngine, OpenCvEngine, blend_mask, crop_rect,
                        group_boxes, match_colors, text_score)
from masks import load_samples, regions_per_frame, static_regions_per_frame


def _selection_streams(plan, fps, first_frame, count, size, dilate):
    streams = []
    for sel in plan["selections"]:
        ranges = [tuple(r) for r in sel.get("ranges", [])]
        samples = []
        path = sel.get("samples")
        if path and os.path.exists(path):
            samples = load_samples(path, sel.get("threshold", 0.5))
        if sel["mode"] == "area" and not samples and sel.get("boxes"):
            streams.append(static_regions_per_frame(sel["boxes"], fps, first_frame, count, ranges, dilate, size))
        else:
            streams.append(regions_per_frame(samples, sel.get("interval", 0.5), fps, first_frame, count, ranges,
                                             dilate, size))
    return streams


def _split_groups(window_regions):
    """Regions of a window split into groups of nearby boxes; each group is repainted in one crop."""
    keys = list(dict.fromkeys(r[:4] for frame in window_regions for r in frame))
    groups = group_boxes(keys)
    gid = {keys[i]: g for g, members in enumerate(groups) for i in members}
    return [[[r for r in frame if gid[r[:4]] == g] for frame in window_regions] for g in range(len(groups))]


def run(args) -> None:
    info = probe(args.input)
    W, H, fps = info["width"], info["height"], info["fps"]
    with open(args.plan, encoding="utf-8") as f:
        plan = json.load(f)
    clip = args.start is not None and args.end is not None
    if clip:
        first_frame = round(args.start * fps)
        total = max(1, round((args.end - args.start) * fps))
    else:
        first_frame = 0
        total = max(1, round(info["duration"] * fps))
    streams = _selection_streams(plan, fps, first_frame, total, (W, H), args.dilate)
    engine = LtxEngine(args.model, fps, args.prompt) if args.engine == "ltx" else OpenCvEngine()

    source = ["-ss", f"{args.start:.3f}", "-t", f"{args.end - args.start:.3f}"] if clip else []
    writer = subprocess.Popen(
        ["ffmpeg", "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r",
         info.get("fps_text") or str(fps), "-i", "-", *source, "-i", args.input, "-map", "0:v", "-map", "1",
         "-map", "-1:v", "-map_metadata", "1", "-map_chapters", "1", "-c", "copy", "-c:v", "libx264",
         "-preset", "slow", "-crf", "14", "-pix_fmt", "yuv420p", "-f", "matroska", args.output],
        stdin=subprocess.PIPE)

    frames = read_frames(args.input, info, args.start, args.end) if clip else read_frames(args.input, info)
    window, window_regions, done = [], [], 0
    carried = 0                     # frames at the start of the window already repainted (from the last window)
    carried_clean = True            # the last window passed the text check (its carried frames may be pinned)
    finished = False
    while not finished:
        while len(window) < WINDOW:
            frame = next(frames, None)
            if frame is None:
                finished = True
                break
            merged = []
            for s in streams:
                merged += next(s, [])
            window_regions.append(merged)
            window.append(frame)
        if len(window) <= carried:
            break
        real = len(window)
        while (len(window) - 1) % 8:                  # the last window is padded with its last frame to 8k + 1
            window.append(window[-1])
            window_regions.append(window_regions[-1])

        out = [f.copy() for f in window]
        window_clean = True
        if any(window_regions[carried:]):
            for all_regions in _split_groups(window_regions):
                if not any(all_regions[carried:]):
                    continue
                cx, cy, cw, ch = crop_rect([r for fr in all_regions for r in fr], W, H)
                crops = [f[cy:cy + ch, cx:cx + cw] for f in out]
                # Invented lettering: try other seeds, keep the cleanest.
                best = None
                for attempt in range(ATTEMPTS):
                    # Carried frames are pinned for a seamless join, but pinned lettering is continued (and grows
                    # stronger) in every later window. Pin them only if the last window was clean, and never on the
                    # last attempt: unpinned, they are prefilled and repainted like the rest (only frames from
                    # `carried` on are used).
                    pinned = carried if carried_clean and attempt < ATTEMPTS - 1 else 0
                    painted = engine.repaint(crops, all_regions, (cx, cy), pinned, seed=args.seed + attempt)
                    score = text_score(painted, all_regions, (cx, cy), carried)
                    if best is None or score < best[0]:
                        best = (score, painted)
                    if score <= TEXT_LIMIT:
                        break
                window_clean = window_clean and best[0] <= TEXT_LIMIT
                painted = best[1]
                for i in range(carried, len(window)):
                    if not all_regions[i]:
                        continue
                    alpha = blend_mask((ch, cw), all_regions[i], (cx, cy))
                    region = out[i][cy:cy + ch, cx:cx + cw].astype(np.float32)
                    fill = match_colors(painted[i].astype(np.float32), region, alpha)
                    out[i][cy:cy + ch, cx:cx + cw] = (alpha * fill + (1 - alpha) * region).round().clip(0, 255).astype(np.uint8)

        for i in range(carried, real):
            writer.stdin.write(out[i].tobytes())
        done += real - carried
        progress("remove", min(done / total, 1), f"已处理 {done}/{total} 帧")
        if finished:
            break
        # The next window starts with the last frames of this one, already repainted.
        window = out[real - OVERLAP:real]
        window_regions = window_regions[real - OVERLAP:real]
        carried = OVERLAP
        carried_clean = window_clean

    writer.stdin.close()
    progress("remove", 1, f"已处理 {done}/{done} 帧")
    if writer.wait() != 0:
        raise RuntimeError("ffmpeg 编码失败")
    say("result", output=args.output)
