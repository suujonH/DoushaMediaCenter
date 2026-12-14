"""Smart cut: delete time ranges frame-accurately. Whole GOPs are stream-copied; only the frames between a cut point and
the neighbouring keyframe are re-encoded. All positions are frame indices of video stream 0 (the frame grid)."""
import json
import os
import shutil
import subprocess
from fractions import Fraction

from common import commit, progress, say, tmp_path

COPY_WEIGHT = 0.1  # copying costs about a tenth of re-encoding, per second of material
X264_PIX = ("yuv420p", "yuv422p", "yuv444p", "yuv420p10le", "yuv422p10le", "yuv444p10le")
X264_PROFILE = {"Baseline": "baseline", "Constrained Baseline": "baseline", "Main": "main", "High": "high",
                "High 10": "high10", "High 4:2:2": "high422", "High 4:4:4 Predictive": "high444"}


def _run(cmd, **kw):
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", **kw)
    if r.returncode != 0:
        tail = "\n".join(r.stderr.strip().splitlines()[-5:])
        raise RuntimeError(f"{os.path.basename(cmd[0])} 失败: {tail}")
    return r.stdout


def probe_video(path) -> dict:
    out = json.loads(_run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                           "stream=codec_name,profile,pix_fmt,width,height,r_frame_rate,avg_frame_rate,time_base,"
                           "field_order,level:format=duration,start_time", "-of", "json", path]))
    s = out["streams"][0]
    rate = s.get("r_frame_rate") or s["avg_frame_rate"]
    num, den = (int(v) for v in rate.split("/"))
    if num == 0 or den == 0:
        num, den = (int(v) for v in s["avg_frame_rate"].split("/"))
    fmt = out["format"]
    pkts = _run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,dts_time,flags",
                 "-of", "csv=p=0", path]).splitlines()
    frames = []  # (pts, is_key)
    for line in pkts:
        parts = line.strip().split(",")
        if len(parts) < 3:
            continue
        t = parts[0] if parts[0] not in ("", "N/A") else parts[1]
        if t in ("", "N/A"):
            continue
        frames.append((float(t), "K" in parts[2]))
    frames.sort()
    start = float(fmt.get("start_time") or 0)
    fps = Fraction(num, den)
    return dict(codec=s["codec_name"], profile=s.get("profile", ""), pix_fmt=s.get("pix_fmt", "yuv420p"),
                width=s["width"], height=s["height"], fps=fps, field_order=s.get("field_order", "progressive"),
                duration=float(fmt.get("duration", 0)), start=start,
                times=[p - start for p, _ in frames], keys=[i for i, (_, k) in enumerate(frames) if k])


def to_frames(ranges, n, fps) -> list[tuple[int, int]]:
    """Seconds -> frame ranges, clamped to [0, n], sorted, merged, empty ones dropped."""
    out = []
    for s, e in ranges:
        a, b = max(0, min(n, round(float(s) * fps))), max(0, min(n, round(float(e) * fps)))
        if b > a:
            out.append((a, b))
    out.sort()
    merged = []
    for a, b in out:
        if merged and a <= merged[-1][1]:
            merged[-1] = (merged[-1][0], max(b, merged[-1][1]))
        else:
            merged.append((a, b))
    return merged


def kept_of(removed, n) -> list[tuple[int, int]]:
    kept, pos = [], 0
    for a, b in removed:
        if a > pos:
            kept.append((pos, a))
        pos = b
    if pos < n:
        kept.append((pos, n))
    return kept


def plan_segment(fa, fb, n, keys):
    """Pieces of one kept segment [fa, fb): list of (kind, x, y), kind 'copy' or 'enc'."""
    k1 = next((k for k in keys if k >= fa), None)
    k2 = fb if fb >= n else max((k for k in keys if k <= fb), default=None)
    if k1 is None or k2 is None or k1 >= k2:
        return [("enc", fa, fb)]
    pieces = []
    if k1 > fa:
        pieces.append(("enc", fa, k1))
    pieces.append(("copy", k1, k2))
    if k2 < fb:
        pieces.append(("enc", k2, fb))
    return pieces


def encoder_args(v, same_codec) -> list[str]:
    # Timestamps are rebuilt from the frame index: input seeking leaves a sub-frame offset and cfr output would duplicate.
    fps = f"{v['fps'].numerator}/{v['fps'].denominator}"
    rate = ["-vf", f"setpts=N/({fps})/TB", "-fps_mode", "passthrough"]
    if same_codec and v["codec"] == "hevc":
        pix = v["pix_fmt"] if v["pix_fmt"] in X264_PIX else "yuv420p"
        return [*rate, "-c:v", "libx265", "-pix_fmt", pix, "-crf", "14", "-preset", "slow"]
    pix = v["pix_fmt"] if v["pix_fmt"] in X264_PIX else "yuv420p"
    args = [*rate, "-c:v", "libx264", "-pix_fmt", pix, "-crf", "14", "-preset", "slow"]
    if same_codec and v["codec"] == "h264" and v["pix_fmt"] == pix and X264_PROFILE.get(v["profile"]):
        args += ["-profile:v", X264_PROFILE[v["profile"]]]
    if v["field_order"] in ("tt", "bb"):
        args += ["-flags", "+ildct+ilme", "-x264-params", "tff=1" if v["field_order"] == "tt" else "bff=1"]
    return args


def _ffmpeg(cmd, work_total, on_work, log_path):
    """Run ffmpeg with -progress; on_work(seconds done of this command)."""
    full = ["ffmpeg", "-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", *cmd]
    with open(log_path, "w", encoding="utf-8") as log:
        proc = subprocess.Popen(full, stdout=subprocess.PIPE, stderr=log, text=True, encoding="utf-8", errors="replace")
        for line in proc.stdout:
            if line.startswith("out_time_us="):
                try:
                    on_work(min(work_total, max(0.0, int(line.split("=")[1]) / 1e6)))
                except ValueError:
                    pass
        proc.wait()
    if proc.returncode != 0:
        with open(log_path, encoding="utf-8", errors="replace") as f:
            tail = "\n".join(f.read().strip().splitlines()[-5:])
        raise RuntimeError(f"ffmpeg 失败: {tail}")


def _list_quote(path) -> str:
    return "'" + path.replace("\\", "/").replace("'", "'\\''") + "'"


def _count_packets(path) -> int:
    out = _run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-count_packets", "-show_entries",
                "stream=nb_read_packets", "-of", "csv=p=0", path]).split()
    return int(out[0].strip(",")) if out and out[0].strip(",").isdigit() else -1


def _piece_ok(path, count, span, tol) -> bool:
    """Packet count and presentation span of a copied piece must match the wanted frames, first packet a keyframe."""
    rows = [l.split(",") for l in _run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                                        "packet=pts_time,flags", "-of", "csv=p=0", path]).split()]
    pts = [float(r[0]) for r in rows if r and r[0] not in ("", "N/A")]
    if len(pts) != count or not pts:
        return False
    first = min(rows, key=lambda r: float(r[0]) if r[0] not in ("", "N/A") else 1e18)
    return "K" in first[1] and abs((max(pts) - min(pts)) - span) <= tol


def run(a):
    inp, out = a.input, os.path.abspath(a.output)
    ranges = json.loads(a.remove)
    v = probe_video(inp)
    n, fps, times = len(v["times"]), v["fps"], v["times"]
    if n == 0:
        raise RuntimeError("无法读取视频帧")
    removed = to_frames([(r[0], r[1]) for r in ranges], n, fps)
    if not removed:
        raise ValueError("没有要删除的时间段")
    kept = kept_of(removed, n)
    if not kept:
        raise ValueError("不能删除全部内容")

    def t(i):  # presentation time of frame i; n is the end of the last frame
        return times[i] if i < n else times[-1] + float(1 / fps)

    same_codec = v["codec"] in ("h264", "hevc")
    plans = [plan_segment(fa, fb, n, v["keys"] if same_codec else []) for fa, fb in kept]
    total = sum((y - x) / float(fps) * (COPY_WEIGHT if k == "copy" else 1.0) for p in plans for k, x, y in p)
    total = max(total, 1e-6)
    note = "" if same_codec else "（重新编码）"
    tmp = os.path.join(os.path.dirname(out), f".cut-tmp-{os.getpid()}")
    os.makedirs(tmp, exist_ok=True)
    log = os.path.join(tmp, "ffmpeg.log")
    try:
        done = 0.0
        enc = encoder_args(v, same_codec)
        half = 0.5 / float(fps)
        pieces = []  # (path)
        idx = 0
        progress("cut", 0.0, "正在剪辑" + note)
        for plan in plans:
            for kind, x, y in plan:
                idx += 1
                path = os.path.join(tmp, f"v{idx:04d}.ts")
                secs = (y - x) / float(fps)
                w = COPY_WEIGHT if kind == "copy" else 1.0
                base = done

                def on_work(s, base=base, w=w, secs=secs):
                    progress("cut", min(0.95, (base + s * w) / total * 0.95),
                             "正在复制" if w < 1 else "正在重新编码")

                common_out = ["-map", "0:v:0", "-an", "-sn", "-dn", "-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0"]
                ss = ["-ss", f"{t(x) - half:.6f}", "-i", inp] if kind == "enc" or x > 0 else ["-i", inp]
                if kind == "copy":
                    # The seek may land on an earlier keyframe (some muxers index imprecisely); -copypriorss 0 drops
                    # everything presented before frame x. In a closed GOP the next y-x packets in decode order are
                    # exactly frames x..y-1. Open GOPs / leading pictures fail the check and are re-encoded.
                    cmd = ["-ss", f"{t(x) - half / 2:.6f}", "-i", inp, "-frames:v", str(y - x), *common_out,
                           "-c", "copy", "-copypriorss", "0", "-avoid_negative_ts", "make_zero", path]
                    try:
                        _ffmpeg(cmd, secs, on_work, log)
                        if not _piece_ok(path, y - x, t(y - 1) - t(x), half):
                            raise RuntimeError("piece check failed")
                    except RuntimeError:
                        kind = "enc"
                        w = 1.0
                if kind == "enc":
                    cmd = [*ss, "-frames:v", str(y - x), *common_out, *enc, path]
                    _ffmpeg(cmd, secs, on_work, log)
                    got = _count_packets(path)
                    if got != y - x:
                        raise RuntimeError(f"重新编码帧数不符: {got} != {y - x}")
                pieces.append(path)
                done += secs * w
        progress("cut", 0.95, "正在合并")

        vlist = os.path.join(tmp, "video.txt")
        with open(vlist, "w", encoding="utf-8") as f:
            f.write("ffconcat version 1.0\n" + "".join(f"file {_list_quote(p)}\n" for p in pieces))

        probe_streams = json.loads(_run(["ffprobe", "-v", "error", "-show_entries", "stream=index,codec_type",
                                         "-of", "json", inp]))["streams"]
        has_other = any(s["codec_type"] in ("audio", "subtitle") for s in probe_streams)
        inputs = ["-f", "concat", "-safe", "0", "-i", vlist]
        maps = ["-map", "0:v:0"]
        if has_other:
            alist = os.path.join(tmp, "audio.txt")
            # Per kept segment: input seek + -copypriorss 0 (the concat demuxer's inpoint keeps packets before the cut).
            # Each part is given the exact video duration so audio follows the video frame grid without drift.
            with open(alist, "w", encoding="utf-8") as f:
                f.write("ffconcat version 1.0\n")
                for i, (fa, fb) in enumerate(kept):
                    seg = os.path.join(tmp, f"a{i:04d}.mkv")
                    _ffmpeg(["-ss", f"{t(fa):.6f}", "-t", f"{t(fb) - t(fa):.6f}", "-i", inp, "-map", "0:a?", "-map", "0:s?",
                             "-vn", "-c", "copy", "-copypriorss", "0", "-map_metadata", "-1", "-map_chapters", "-1", seg],
                            1, lambda s: None, log)
                    f.write(f"file {_list_quote(seg)}\nduration {t(fb) - t(fa):.6f}\n")
            apath = os.path.join(tmp, "audio.mkv")
            _ffmpeg(["-f", "concat", "-safe", "0", "-i", alist, "-map", "0", "-c", "copy", apath], 1, lambda s: None, log)
            inputs += ["-i", apath]
            maps += ["-map", "1:a?", "-map", "1:s?"]
        meta = 2 if has_other else 1  # index of the source input (metadata only)
        os.makedirs(os.path.dirname(out), exist_ok=True)
        _ffmpeg([*inputs, "-i", inp, *maps, "-c", "copy", "-map_metadata", str(meta), "-map_chapters", "-1",
                 "-f", "matroska", tmp_path(out)], 1, lambda s: None, log)
        commit(out)
        duration = float(_run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0",
                               out]).strip())
        progress("cut", 1.0, "完成")
        say("result", output=out, duration=duration)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
        if os.path.exists(tmp_path(out)):
            os.remove(tmp_path(out))
