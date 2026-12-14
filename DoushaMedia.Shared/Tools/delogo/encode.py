"""Test encodes for picking a CRF: spans encoded with the worker's exact video arguments, measured, and sample frames extracted as PNGs."""
import hashlib
import re
import json
import os
import random
import shutil
import subprocess
from math import log10

import numpy as np

from common import commit, progress, say, tmp_path

TENBIT, EIGHTBIT = "yuv420p10le", "yuv420p"
TONEMAP = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv"
DEINTERLACE = "bwdif=mode=send_frame:deint=interlaced"
# (idc, max_mbps, max_frame_mbs, max_dpb_mbs, max_kbps, max_cpb_kbits): DoushaMediaWorker AvcLevels.Table
AVC_LEVELS = [(30, 40500, 1620, 8100, 12500, 12500), (31, 108000, 3600, 18000, 17500, 17500),
              (32, 216000, 5120, 20480, 25000, 25000), (41, 245760, 8192, 32768, 62500, 78125),
              (42, 522240, 8704, 34816, 62500, 78125), (50, 589824, 22080, 110400, 168750, 168750),
              (51, 983040, 36864, 184320, 300000, 300000), (52, 2073600, 36864, 184320, 300000, 300000)]
PNG_TAIL = "scale=in_color_matrix=bt709:in_range=tv:flags=bicubic+accurate_rnd+full_chroma_int,format=rgb24"
LUMA_WIDTH = 160
ENCODE_SHARE = 0.85
HEAD = ["-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats", "-progress", "pipe:1"]


def crf_text(crf: float) -> str:
    return ("%.2f" % crf).rstrip("0").rstrip(".")


def avc_level(width: int, height: int, fps: float, max_kbps) -> tuple:
    wm, hm = (width + 15) // 16, (height + 15) // 16
    mbs = wm * hm
    for lv in AVC_LEVELS:
        _, max_mbps, max_frame_mbs, _, lv_kbps, _ = lv
        if (mbs <= max_frame_mbs and wm * wm <= 8 * max_frame_mbs and hm * hm <= 8 * max_frame_mbs
                and mbs * fps <= max_mbps + 1e-6 and (max_kbps or 0) <= lv_kbps):
            return lv
    raise ValueError(f"H.264 没有能容纳 {width}x{height}@{fps} 的级别")


def avc_refs(preset: str, level: tuple, width: int, height: int) -> int:
    by_preset = {"ultrafast": 1, "superfast": 1, "veryfast": 1, "faster": 2, "fast": 2, "medium": 3, "slow": 5,
                 "slower": 8, "veryslow": 16, "placebo": 16}
    frame_mbs = ((width + 15) // 16) * ((height + 15) // 16)
    return max(1, min(16, min(by_preset.get(preset, 3), level[3] // frame_mbs)))


def filter_chain(rung: dict) -> str:
    parts = []
    if rung.get("deinterlace"):
        parts.append(DEINTERLACE)
    if rung.get("tonemap"):
        parts.append(TONEMAP)
    w, h = rung["width"] or -2, rung["height"] or -2
    pix = EIGHTBIT if rung["codec"] == "h264" else TENBIT
    parts.append(f"scale=w={w}:h={h}:flags=lanczos,setsar=1,format={pix}")
    return ",".join(parts)


def encoder_args(rung: dict, crf: float, fps: float) -> list:
    seg = max(1, int(rung.get("segmentSeconds") or 0))
    args = ["-force_key_frames", f"expr:gte(t,n_forced*{seg})", "-g", "99999", "-forced-idr", "1"]
    max_kbps = int(rung.get("maxKbps") or 0)
    if rung["codec"] == "h265":
        x265 = "open-gop=0:log-level=error"
        if max_kbps > 0:
            x265 += f":vbv-maxrate={max_kbps}:vbv-bufsize={max_kbps * 2}"
        return args + ["-c:v", "libx265", "-preset", rung["preset"], "-crf", crf_text(crf), "-flags", "+cgop",
                       "-x265-params", x265, "-profile:v", "main10", "-pix_fmt", TENBIT, "-tag:v", "hvc1"]
    cap = max_kbps if max_kbps > 0 else None
    level = avc_level(rung["width"], rung["height"], fps if fps > 0 else 30, cap)
    refs = avc_refs(rung["preset"], level, rung["width"], rung["height"])
    rate = min(cap, level[4]) if cap else level[4]
    buf = min(cap * 2, level[5]) if cap else level[5]
    x264 = f"level={level[0] // 10}.{level[0] % 10}:ref={refs}:vbv-maxrate={rate}:vbv-bufsize={buf}"
    return args + ["-c:v", "libx264", "-preset", rung["preset"], "-crf", crf_text(crf), "-flags", "+cgop",
                   "-x264-params", x264, "-profile:v", "high", "-pix_fmt", EIGHTBIT, "-tag:v", "avc1"]


def vbv_maxrate(rung: dict, fps: float):
    """The VBV max rate (kbps) encoder_args sets, or None when uncapped."""
    m = re.search(r"vbv-maxrate=(\d+)", " ".join(encoder_args(rung, 20, fps)))
    return int(m.group(1)) if m else None


def _run(cmd) -> str:
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        tail = "\n".join(r.stderr.strip().splitlines()[-5:])
        raise RuntimeError(f"{os.path.basename(cmd[0])} 失败: {tail}")
    return r.stdout


def _rate(text) -> float:
    try:
        num, den = (float(v) for v in str(text).split("/"))
        return num / den if den else 0.0
    except ValueError:
        return 0.0


def video_stream(path: str) -> dict:
    out = json.loads(_run(["ffprobe", "-v", "error", "-show_entries",
                           "stream=index,codec_type,avg_frame_rate,r_frame_rate:stream_disposition=attached_pic:format=duration",
                           "-of", "json", path]))
    for s in out.get("streams", []):
        if s.get("codec_type") == "video" and s.get("disposition", {}).get("attached_pic") != 1:
            fps = _rate(s.get("avg_frame_rate")) or _rate(s.get("r_frame_rate"))
            return dict(index=s["index"], fps=fps, duration=float(out.get("format", {}).get("duration") or 0))
    raise RuntimeError("没有视频流")


def _ffmpeg(cmd, on_seconds, log_path) -> None:
    flags = subprocess.BELOW_NORMAL_PRIORITY_CLASS if os.name == "nt" else 0
    with open(log_path, "w", encoding="utf-8") as log:
        proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=log, text=True, encoding="utf-8", errors="replace",
                                creationflags=flags)
        for line in proc.stdout:
            if line.startswith("out_time_us="):
                try:
                    on_seconds(max(0.0, int(line.split("=")[1]) / 1e6))
                except ValueError:
                    pass
        proc.wait()
    if proc.returncode != 0:
        with open(log_path, encoding="utf-8", errors="replace") as f:
            tail = "\n".join(f.read().strip().splitlines()[-5:])
        raise RuntimeError(f"ffmpeg 失败: {tail}")


def clip_key(src, start, end, stream_index, chain, args) -> str:
    raw = json.dumps([os.path.abspath(src), round(start, 3), round(end, 3), stream_index, chain, args])
    return hashlib.sha1(raw.encode()).hexdigest()[:16]


def encode_clip(src, stream_index, start, end, chain, args, path, on_seconds, log_path) -> None:
    cmd = ["ffmpeg", *HEAD, "-ss", f"{start:.6f}", "-t", f"{end - start:.6f}", "-i", src,
           "-filter_complex", f"[0:{stream_index}]{chain}[v]", "-map", "[v]", "-an", "-sn", "-dn",
           "-map_metadata", "-1", "-map_chapters", "-1", *args, "-f", "mp4", tmp_path(path)]
    _ffmpeg(cmd, on_seconds, log_path)
    commit(path)


def packet_bytes(path) -> int:
    total = 0
    for line in _run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=size",
                      "-of", "csv=p=0", path]).splitlines():
        line = line.strip().strip(",")
        if line.isdigit():
            total += int(line)
    return total


def pict_types(path) -> list:
    out = []
    for line in _run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "frame=pict_type",
                      "-of", "csv=p=0", path]).splitlines():
        line = line.strip()
        if line:
            out.append(line[0])
    return out


def lumas(src, stream_index, start, end, chain, width, height) -> list:
    lh = max(2, int(round(LUMA_WIDTH * height / width / 2)) * 2)
    cmd = ["ffmpeg", "-v", "error", "-nostdin", "-ss", f"{start:.6f}", "-t", f"{end - start:.6f}", "-i", src,
           "-filter_complex", f"[0:{stream_index}]{chain},scale=w={LUMA_WIDTH}:h={lh}:flags=area,format=gray[o]",
           "-map", "[o]", "-fps_mode", "passthrough", "-f", "rawvideo", "-"]
    size = LUMA_WIDTH * lh
    out = []
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE)
    try:
        while True:
            buf = proc.stdout.read(size)
            if len(buf) < size:
                break
            out.append(float(np.frombuffer(buf, np.uint8).mean()) / 255)
    finally:
        proc.kill()
        proc.wait()
    return out


def pick_frames(spans: list, total: int, dark: int, seed: int, gap: int) -> list:
    rng = random.Random(seed)

    def all_b(s, i):
        return all(t[i] == "B" for t in spans[s]["types"])

    def no_i(s, i):
        return all(t[i] != "I" for t in spans[s]["types"])

    cands = sorted(((round(spans[s]["luma"][i], 3), 0 if all_b(s, i) else 1, s, i)
                    for s in range(len(spans)) for i in range(spans[s]["n"])))
    darks = []
    want = min(dark, total)
    for _, _, s, i in cands:
        if len(darks) >= want:
            break
        if any(s == ds and abs(i - di) < gap for ds, di in darks):
            continue
        darks.append((s, i))
    chosen = {(s, i) for s, i in darks}

    k = total - len(darks)
    ns = [sp["n"] for sp in spans]
    alloc = [0] * len(spans)
    if k > 0 and spans and sum(ns) > 0:
        if k >= len(spans):
            alloc = [1] * len(spans)
            rest = k - len(spans)
        else:
            for s in sorted(range(len(spans)), key=lambda x: (-ns[x], x))[:k]:
                alloc[s] = 1
            rest = 0
        if rest > 0:
            sn = sum(ns)
            exact = [rest * n / sn for n in ns]
            base = [int(e) for e in exact]
            left = rest - sum(base)
            order = sorted(range(len(spans)), key=lambda x: (-(exact[x] - base[x]), x))
            for x in order[:left]:
                base[x] += 1
            alloc = [a + b for a, b in zip(alloc, base)]

    for s, m in enumerate(alloc):
        n = ns[s]
        for j in range(m):
            lo, hi = 1 + (n - 1) * j // m, 1 + (n - 1) * (j + 1) // m
            pool = [i for i in range(lo, hi) if (s, i) not in chosen]
            for pick in (lambda i: all_b(s, i), lambda i: no_i(s, i), lambda i: True):
                sub = [i for i in pool if pick(i)]
                if sub:
                    chosen.add((s, rng.choice(sub)))
                    break
    dark_set = set(darks)
    return sorted((s, i, (s, i) in dark_set) for s, i in chosen)


def extract(cmd_input: list, graph: str, indices: list, out_paths: list, tmp_dir: str) -> None:
    sel = "select='" + "+".join(f"eq(n\\,{i})" for i in indices) + "'"
    shutil.rmtree(tmp_dir, ignore_errors=True)
    os.makedirs(tmp_dir)
    _run(["ffmpeg", "-v", "error", "-nostdin", "-y", *cmd_input, "-filter_complex", graph.format(sel=sel),
          "-map", "[o]", "-fps_mode", "passthrough", "-f", "image2", os.path.join(tmp_dir, "%03d.png")])
    files = sorted(f for f in os.listdir(tmp_dir) if f.endswith(".png"))
    if len(files) != len(indices):
        raise RuntimeError("导出帧数不符")
    for f, dest in zip(files, out_paths):
        os.replace(os.path.join(tmp_dir, f), dest)


def psnr(a_path: str, b_path: str):
    import cv2
    a = cv2.imread(a_path, cv2.IMREAD_COLOR)
    b = cv2.imread(b_path, cv2.IMREAD_COLOR)
    if a is None or b is None or a.shape != b.shape:
        return None
    mse = np.mean((a.astype(np.float64) - b) ** 2)
    if mse == 0:
        return 99.0
    return round(10 * log10(255 * 255 / mse), 2)


def run(a) -> None:
    try:
        rung = json.loads(a.rung)
        ok = (rung["codec"] in ("h265", "h264") and rung["width"] >= 0 and rung["height"] >= 0 and rung["preset"])
    except (ValueError, KeyError, TypeError):
        ok = False
    if not ok:
        raise ValueError("档位参数无效")
    try:
        crfs = sorted({round(float(c) * 2) / 2 for c in json.loads(a.crfs)})
    except (ValueError, TypeError):
        crfs = []
    if not 1 <= len(crfs) <= 4 or any(c < 0 or c > 51 for c in crfs):
        raise ValueError("CRF 列表无效")
    try:
        spans = [(float(s), float(e)) for s, e in json.loads(a.spans)]
    except (ValueError, TypeError):
        spans = []
    if not 1 <= len(spans) <= 8:
        raise ValueError("测试片段无效")

    v = video_stream(a.input)
    if any(not (0 <= s < e <= v["duration"] + 0.5) for s, e in spans):
        raise ValueError("测试片段超出范围")
    fps = v["fps"]
    seed = a.seed if a.seed is not None else int(hashlib.sha1(json.dumps(spans).encode()).hexdigest()[:8], 16)

    chain = filter_chain(rung)
    os.makedirs(a.out, exist_ok=True)
    os.makedirs(a.clips, exist_ok=True)
    frames_dir = os.path.join(a.out, "frames")
    shutil.rmtree(frames_dir, ignore_errors=True)
    os.makedirs(frames_dir)
    log = os.path.join(a.out, "ffmpeg.log")

    # encode
    total = sum(e - s for s, e in spans) * len(crfs)
    done, k, count = 0.0, 0, len(crfs) * len(spans)
    clips = {}
    for crf in crfs:
        args = encoder_args(rung, crf, fps)
        for si, (s, e) in enumerate(spans):
            k += 1
            path = os.path.join(a.clips, clip_key(a.input, s, e, v["index"], chain, args) + ".mp4")
            clips[(crf, si)] = path
            if not os.path.exists(path):
                text = f"正在编码 CRF {crf_text(crf)}（{k}/{count}）"
                base = done
                encode_clip(a.input, v["index"], s, e, chain, args, path,
                            lambda secs, base=base, text=text: progress("encode", ENCODE_SHARE * min(1.0, (base + min(secs, e - s)) / total), text),
                            log)
            done += e - s

    # measure
    types, encodes = {}, []
    for crf in crfs:
        nbytes, frames = 0, 0
        for si in range(len(spans)):
            types[(crf, si)] = pict_types(clips[(crf, si)])
            nbytes += packet_bytes(clips[(crf, si)])
            frames += len(types[(crf, si)])
        seconds = frames / fps if fps > 0 else 0.0
        kbps = nbytes * 8 / seconds / 1000 if seconds > 0 else 0.0
        # Short spans start with a full VBV buffer and can average above the cap; a whole file cannot.
        if (cap := vbv_maxrate(rung, fps)) is not None:
            kbps = min(kbps, cap)
        encodes.append(dict(crf=crf, kbps=round(kbps, 1), bytes=nbytes, seconds=round(seconds, 3),
                            estBytes=round(kbps * 125 * v["duration"])))

    # pick
    progress("frames", ENCODE_SHARE, "正在挑选帧")
    info = []
    src_w, src_h = rung["width"], rung["height"]
    for si, (s, e) in enumerate(spans):
        luma = lumas(a.input, v["index"], s, e, chain, src_w or 16, src_h or 9)
        n = min([len(luma)] + [len(types[(c, si)]) for c in crfs])
        info.append({"n": n, "luma": luma[:n], "types": [types[(c, si)] for c in crfs]})
    picks = pick_frames(info, total=max(1, a.frames), dark=max(0, a.dark), seed=seed, gap=max(1, round(fps)))

    # export
    tmp_dir = os.path.join(a.out, ".tmp-frames")
    samples = []
    by_span = {}
    for no, (si, i, is_dark) in enumerate(picks):
        by_span.setdefault(si, []).append((no, i, is_dark))
    finished = 0
    try:
        for si in sorted(by_span):
            items = by_span[si]
            idx = [i for _, i, _ in items]
            s, e = spans[si]
            src_paths = [os.path.join(frames_dir, f"{no:02d}-src.png") for no, _, _ in items]
            extract(["-ss", f"{s:.6f}", "-t", f"{e - s:.6f}", "-i", a.input],
                    f"[0:{v['index']}]{chain},{{sel}},{PNG_TAIL}[o]", idx, src_paths, tmp_dir)
            enc_paths = {}
            for crf in crfs:
                paths = [os.path.join(frames_dir, f"{no:02d}-crf{crf_text(crf)}.png") for no, _, _ in items]
                extract(["-i", clips[(crf, si)]], f"[0:v:0]{{sel}},{PNG_TAIL}[o]", idx, paths, tmp_dir)
                enc_paths[crf] = paths
            for j, (no, i, is_dark) in enumerate(items):
                time = round(s + i / fps, 3)
                row = []
                for ci, crf in enumerate(crfs):
                    t = types[(crf, si)]
                    row.append(dict(crf=crf, path=f"frames/{no:02d}-crf{crf_text(crf)}.png",
                                    type=t[i] if i < len(t) else None, psnr=psnr(src_paths[j], enc_paths[crf][j])))
                samples.append(dict(span=si, index=i, time=time, frame=round(time * fps), dark=is_dark,
                                    luma=round(info[si]["luma"][i], 4), source=f"frames/{no:02d}-src.png", encodes=row))
            finished += 1
            progress("frames", ENCODE_SHARE + (1 - ENCODE_SHARE) * finished / len(spans), "正在导出帧")
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)
    samples.sort(key=lambda x: (x["span"], x["index"]))

    result = dict(version=1, fps=round(fps, 3), duration=v["duration"],
                  spans=[dict(start=s, end=e, frames=info[si]["n"]) for si, (s, e) in enumerate(spans)],
                  encodes=encodes, samples=samples)
    path = os.path.abspath(os.path.join(a.out, "result.json"))
    with open(tmp_path(path), "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False)
    commit(path)
    progress("frames", 1.0, "完成")
    say("result", path=path, samples=len(samples), encodes=len(crfs))
