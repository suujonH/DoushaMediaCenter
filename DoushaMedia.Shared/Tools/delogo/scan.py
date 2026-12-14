"""Scan a video at an interval with a detect function, streaming samples and writing a JSONL cache."""
import json

from common import commit, progress, say, sample_frames, tmp_path

BATCH = 8


def scan(path, info, detect_fn, interval, floor, out_jsonl) -> int:
    """detect_fn(frames) -> list[list[Detection]]; writes one line per sample, emits sample events; returns the sample count."""
    count = 0
    duration = max(info["duration"], 1e-3)
    with open(tmp_path(out_jsonl), "w", encoding="utf-8") as out:
        def flush(times, frames):
            nonlocal count
            for t, dets in zip(times, detect_fn(frames)):
                sample = {"t": round(t, 3), "dets": dets}
                out.write(json.dumps(sample, ensure_ascii=False) + "\n")
                say("sample", **sample)
                count += 1
            progress("scan", min(1.0, times[-1] / duration), f"扫描 {times[-1]:.0f}/{duration:.0f} 秒")

        times, frames = [], []
        for t, frame in sample_frames(path, info, interval):
            times.append(t)
            frames.append(frame)
            if len(frames) >= BATCH:
                flush(times, frames)
                times, frames = [], []
        if frames:
            flush(times, frames)
    commit(out_jsonl)
    return count


def scan_area(path, info, boxes, interval, floor, out_jsonl) -> int:
    """Area mode: the drawn box is the mask; per sample how likely an overlay is shown in it. Presence is judged over the
    whole video at once (area.calibrate), so samples are written after the pass; no confident split = whole video."""
    import area
    duration = max(info["duration"], 1e-3)
    times, feats = [], [[] for _ in boxes]
    for t, frame in sample_frames(path, info, interval):
        times.append(t)
        for k, b in enumerate(boxes):
            feats[k].append(area.band_feature(frame, b))
        if len(times) % 8 == 0:
            progress("scan", min(1.0, t / duration), f"扫描 {t:.0f}/{duration:.0f} 秒")
    with open(tmp_path(out_jsonl), "w", encoding="utf-8") as out:
        scores = [area.calibrate(f) for f in feats]   # each box is calibrated on its own
        for i, t in enumerate(times):
            dets = [{"x": x, "y": y, "w": w, "h": h, "score": round(sc[i], 4), "poly": None}
                    for (x, y, w, h), sc in zip(boxes, scores) if sc[i] >= floor]
            sample = {"t": round(t, 3), "dets": dets}
            out.write(json.dumps(sample, ensure_ascii=False) + "\n")
            say("sample", **sample)
    commit(out_jsonl)
    return len(times)
