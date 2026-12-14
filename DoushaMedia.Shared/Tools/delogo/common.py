"""Shared helpers for the edit tools: JSON-line events, ffprobe/ffmpeg frame access, atomic file writes."""
import json
import os
import subprocess
from typing import Iterator

import numpy as np


def say(event: str, **data) -> None:
    print(json.dumps({"event": event, **data}, ensure_ascii=False), flush=True)


def progress(stage: str, done: float | None, text: str) -> None:
    say("progress", stage=stage, done=done, text=text)


def probe(path) -> dict:
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=width,height,avg_frame_rate,field_order:format=duration", "-of", "json", path],
                         capture_output=True, text=True, check=True).stdout
    info = json.loads(out)
    s = info["streams"][0]
    num, den = (int(v) for v in s["avg_frame_rate"].split("/"))
    fps = num / den
    duration = float(info["format"].get("duration", 0))
    return dict(width=s["width"], height=s["height"], fps=fps, fps_text=s["avg_frame_rate"],
                interlaced=s.get("field_order", "progressive") not in ("progressive", "unknown"),
                duration=duration, frames=round(duration * fps))


def deinterlace(info) -> list[str]:
    # One frame per frame (25p from 50i); film material has no more motion than that.
    return ["-vf", "bwdif=0"] if info["interlaced"] else []


def grab(path, info, seconds) -> np.ndarray | None:
    """One frame at a time position (input seeking: fast on long files)."""
    out = subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{seconds:.3f}", "-i", path, *deinterlace(info),
                          "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], capture_output=True).stdout
    size = info["width"] * info["height"] * 3
    return np.frombuffer(out[:size], np.uint8).reshape(info["height"], info["width"], 3) if len(out) >= size else None


def _stream(path, info, pre: list[str], vf: list[str], passthrough: bool = False) -> Iterator[np.ndarray]:
    filters = ([deinterlace(info)[1]] if info["interlaced"] else []) + vf
    cmd = ["ffmpeg", "-v", "error", *pre, "-i", path, *(["-vf", ",".join(filters)] if filters else []),
           *(["-fps_mode", "passthrough"] if passthrough else []), "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE)
    size = info["width"] * info["height"] * 3
    try:
        while True:
            buf = proc.stdout.read(size)
            if len(buf) < size:
                break
            yield np.frombuffer(buf, np.uint8).reshape(info["height"], info["width"], 3)
    finally:
        proc.kill()
        proc.wait()


def read_frames(path, info, start: float = 0.0, end: float | None = None) -> Iterator[np.ndarray]:
    pre = ["-ss", f"{start:.3f}"] if start > 0 else []
    if end is not None:
        pre += ["-t", f"{end - start:.3f}"]
    # -t placed before -i limits the input, so it works together with the input-side -ss
    return _stream(path, info, pre, [])


def read_every(path, info, step: int, offset: int = 0) -> Iterator[tuple[int, np.ndarray]]:
    """Frames whose index n satisfies n % step == offset, selected by frame index (the fps filter shifts moving objects)."""
    sel = f"select='eq(mod(n\\,{step})\\,{offset})'"
    for i, frame in enumerate(_stream(path, info, [], [sel], passthrough=True)):
        yield offset + i * step, frame


def sample_frames(path, info, interval) -> Iterator[tuple[float, np.ndarray]]:
    """Frames at a fixed interval (0 = every frame); the i-th frame is at i * interval seconds."""
    if interval <= 0:
        for i, frame in enumerate(read_frames(path, info)):
            yield i / info["fps"], frame
        return
    for i, frame in enumerate(_stream(path, info, [], [f"fps=1/{interval}"])):
        yield i * interval, frame


def tmp_path(path) -> str:
    return path + ".tmp"


def commit(path) -> None:
    os.replace(path + ".tmp", path)


def parse_box(text) -> tuple[int, int, int, int]:
    b = json.loads(text)
    return int(b["x"]), int(b["y"]), int(b["w"]), int(b["h"])
