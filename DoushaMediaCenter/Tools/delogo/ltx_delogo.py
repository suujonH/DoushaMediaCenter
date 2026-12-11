"""Logo removal for MediaCenter: find burned-in logos, then repaint them with LTX-Video.

  detect  --input FILE [--frame PNG]                    -> one JSON line: {"width", "height", "boxes": [...]}
  remove  --input FILE --output FILE --boxes JSON [--track] [--engine ltx|opencv] [--model DIR]

Progress is printed as JSON lines {"progress": 0..1, "text": "..."}; the last line is {"done": OUTPUT} or {"error": "..."}.
"""
import argparse
import json
import math
import subprocess
import sys

import cv2
import numpy as np

WINDOW = 161     # frames per LTX run (8k + 1); crops are small, so long windows (fewer seams) are cheap
OVERLAP = 9      # frames carried over from the previous window (two latent frames), pinned
MARGIN = 128     # context around a logo in the crop the model sees
MIN_SIDE = 768   # model input size for a crop: short side at least this ...
MAX_AREA = 1280 * 720   # ... and at most this many pixels
FEATHER = 6      # pixels the blend mask grows past the logo, then softens


def say(**data):
    print(json.dumps(data, ensure_ascii=False), flush=True)


def probe(path):
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=width,height,avg_frame_rate,field_order:format=duration", "-of", "json", path],
                         capture_output=True, text=True, check=True).stdout
    info = json.loads(out)
    s = info["streams"][0]
    num, den = (int(v) for v in s["avg_frame_rate"].split("/"))
    return dict(width=s["width"], height=s["height"], fps=num / den, fps_text=s["avg_frame_rate"],
                interlaced=s.get("field_order", "progressive") not in ("progressive", "unknown"),
                duration=float(info["format"].get("duration", 0)))


def deinterlace(info):
    # One frame per frame (25p from 50i); film material has no more motion than that.
    return ["-vf", "bwdif=0"] if info["interlaced"] else []


def read_frames(path, info, fps=None):
    vf = deinterlace(info)
    if fps:
        vf = ["-vf", ",".join(([vf[1]] if vf else []) + [f"fps={fps}"])]
    proc = subprocess.Popen(["ffmpeg", "-v", "error", "-i", path, *vf, "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
                            stdout=subprocess.PIPE)
    size = info["width"] * info["height"] * 3
    while True:
        buf = proc.stdout.read(size)
        if len(buf) < size:
            break
        yield np.frombuffer(buf, np.uint8).reshape(info["height"], info["width"], 3)
    proc.wait()


# ---------------------------------------------------------------- detect

def grab(path, info, seconds):
    """One frame at a time position (input seeking: fast on long files)."""
    out = subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{seconds:.3f}", "-i", path, *deinterlace(info),
                          "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"], capture_output=True).stdout
    size = info["width"] * info["height"] * 3
    return np.frombuffer(out[:size], np.uint8).reshape(info["height"], info["width"], 3) if len(out) >= size else None


def detect(path, frame_png=None, samples=60):
    """Static overlays keep their edges in every frame while the picture changes: edges present in most of the
    sampled frames are logos (or other burned-in text). Optionally saves a frame from the middle for display."""
    info = probe(path)
    duration = max(info["duration"], 1)
    acc, n = None, 0
    for k in range(samples):
        frame = grab(path, info, duration * (k + 0.5) / samples)
        if frame is None:
            continue
        if frame_png and k == samples // 2:
            cv2.imwrite(frame_png, cv2.cvtColor(frame, cv2.COLOR_RGB2BGR))
        edges = cv2.Canny(cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY), 60, 160) > 0
        acc = edges.astype(np.float32) if acc is None else acc + edges
        n += 1
    if n == 0:
        return dict(width=info["width"], height=info["height"], boxes=[])
    mask = ((acc / n) > 0.6).astype(np.uint8) * 255
    mask = cv2.dilate(mask, np.ones((31, 31), np.uint8))  # join the parts of one logo
    count, _, stats, _ = cv2.connectedComponentsWithStats(mask)
    w, h = info["width"], info["height"]
    boxes = []
    for i in range(1, count):
        x, y, bw, bh, area = (int(v) for v in stats[i])
        if area < 600:
            continue
        x, y, bw, bh = x + 8, y + 8, bw - 16, bh - 16   # undo most of the dilation
        if bw < 24 or bh < 24 or bw * bh > info["width"] * info["height"] / 4:   # letterbox lines, still scenes
            continue
        corner = (x + bw < w * 0.3 or x > w * 0.7) and (y + bh < h * 0.3 or y > h * 0.7)
        boxes.append(dict(x=x, y=y, w=bw, h=bh, corner=corner))
    return dict(width=w, height=h, boxes=boxes, at=round(duration * (samples // 2 + 0.5) / samples, 3))


# ---------------------------------------------------------------- tracking

def gradient(gray):
    gx = cv2.Sobel(gray, cv2.CV_32F, 1, 0, ksize=3)
    gy = cv2.Sobel(gray, cv2.CV_32F, 0, 1, ksize=3)
    return cv2.magnitude(gx, gy)


def track(path, info, boxes, at):
    """Where each logo is in every frame (None where it is not found). The logos look as they do at `at` seconds;
    every frame is searched whole at half size, then refined at full size, so fast motion and cuts do not lose them."""
    anchor = grab(path, info, at)
    if anchor is None:
        raise RuntimeError("无法读取标记 LOGO 的画面")
    gray = cv2.cvtColor(anchor, cv2.COLOR_RGB2GRAY)
    templates = []
    for x, y, w, h in boxes:
        patch = gradient(gray[y:y + h, x:x + w])
        templates.append((patch, cv2.resize(patch, (max(8, w // 2), max(8, h // 2)), interpolation=cv2.INTER_AREA)))
    result = []
    for frame in read_frames(path, info):
        g = gradient(cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY))
        small = cv2.resize(g, (g.shape[1] // 2, g.shape[0] // 2), interpolation=cv2.INTER_AREA)
        found = []
        for (full, half), (_, _, w, h) in zip(templates, boxes):
            _, best, _, at_half = cv2.minMaxLoc(cv2.matchTemplate(small, half, cv2.TM_CCOEFF_NORMED))
            if best < 0.35:
                found.append(None)
                continue
            # Refine around the coarse hit at full size.
            x0, y0 = max(0, at_half[0] * 2 - 6), max(0, at_half[1] * 2 - 6)
            area = g[y0:y0 + h + 12, x0:x0 + w + 12]
            if area.shape[0] < h or area.shape[1] < w:
                found.append((at_half[0] * 2, at_half[1] * 2, w, h))
                continue
            _, _, _, fine = cv2.minMaxLoc(cv2.matchTemplate(area, full, cv2.TM_CCOEFF_NORMED))
            found.append((x0 + fine[0], y0 + fine[1], w, h))
        result.append(found)
        if len(result) % 100 == 0:
            say(progress=0, text=f"跟踪 LOGO：{len(result)} 帧")
    return result


# ---------------------------------------------------------------- repaint engines

def blend_mask(shape, boxes, offset):
    """Soft mask (0..1) of the logo boxes in crop coordinates."""
    m = np.zeros(shape, np.float32)
    ox, oy = offset
    for x, y, w, h in boxes:
        cv2.rectangle(m, (x - ox - FEATHER, y - oy - FEATHER), (x - ox + w + FEATHER, y - oy + h + FEATHER), 1.0, -1)
    return cv2.GaussianBlur(m, (0, 0), FEATHER / 2)[..., None]


def text_score(painted, boxes_per_frame, offset, start):
    """How much more edge detail the painted boxes have than their surroundings (90th percentile over frames). The model
    sometimes invents lettering in empty dark areas; that scores far above real texture (~0.03+ vs <0.02)."""
    ox, oy = offset
    scores = []
    for i in range(start, len(painted)):
        frame = painted[i]
        for x, y, w, h in boxes_per_frame[i]:
            x, y = x - ox, y - oy
            x0, y0 = max(0, x - 32), max(0, y - 32)
            x1, y1 = min(frame.shape[1], x + w + 32), min(frame.shape[0], y + h + 32)
            edges = cv2.Canny(cv2.cvtColor(np.ascontiguousarray(frame[y0:y1, x0:x1]), cv2.COLOR_RGB2GRAY), 60, 160) > 0
            inner = edges[max(0, y - y0):y - y0 + h, max(0, x - x0):x - x0 + w]
            if inner.size == 0 or edges.size == inner.size:
                continue
            ring = (edges.sum() - inner.sum()) / (edges.size - inner.size)
            scores.append(inner.mean() - 1.5 * ring)
    return float(np.percentile(scores, 90)) if scores else 0.0


TEXT_LIMIT = 0.022
ATTEMPTS = 3


def match_colors(painted, original, alpha):
    """The decoder drifts slightly in brightness (visible as a box in dark scenes): shift the painted colours by how far
    they are off in a ring just outside the blend area, where both should show the original."""
    a = alpha[..., 0]
    grown = cv2.dilate((a > 0.01).astype(np.uint8), np.ones((2 * FEATHER + 1, 2 * FEATHER + 1), np.uint8)) > 0
    ring = grown & (a <= 0.01)
    if ring.sum() < 16:
        return painted
    return painted + (original[ring] - painted[ring]).mean(axis=0)


class OpenCvEngine:
    """Quick stand-in (Telea inpainting) to test the plumbing without the model."""

    def repaint(self, crops, boxes_per_frame, offset, pinned, seed=0):
        out = []
        for i, (crop, boxes) in enumerate(zip(crops, boxes_per_frame)):
            if i < pinned:
                out.append(crop)
                continue
            m = (blend_mask(crop.shape[:2], boxes, offset)[..., 0] > 0.05).astype(np.uint8) * 255
            out.append(cv2.inpaint(crop, m, 5, cv2.INPAINT_TELEA))
        return out


class LtxEngine:
    """LTX-Video (diffusers): the crop is encoded, every latent token away from the logo is pinned to the original
    (conditioning tokens keep timestep 0 and are never denoised), and only the logo's tokens are generated."""

    # Naming text or logos (even negated) makes the model draw letters: describe only the picture.
    PROMPT = "Cinematic film footage. The scene continues naturally and seamlessly, same lighting, colors and film grain."
    TIMESTEPS = [1000, 993, 987, 981, 975, 909, 725, 0.03]   # LTX-Video 0.9.8 distilled

    def __init__(self, model, fps):
        import torch
        from diffusers import LTXConditionPipeline
        self.torch = torch
        self.fps = fps
        say(progress=0, text="加载 LTX 模型")
        pipe = LTXConditionPipeline.from_pretrained(model, torch_dtype=torch.bfloat16)
        pipe.text_encoder.to("cuda")
        with torch.no_grad():
            embeds, mask, _, _ = pipe.encode_prompt(self.PROMPT, do_classifier_free_guidance=False,
                                                    max_sequence_length=128, device="cuda")
        self.embeds, self.embeds_mask = embeds, mask
        pipe.text_encoder = None
        torch.cuda.empty_cache()
        # The 13B transformer is 26 GB in bf16: keep its weights in fp8 (13 GB) and compute in bf16.
        pipe.transformer.enable_layerwise_casting(storage_dtype=torch.float8_e4m3fn, compute_dtype=torch.bfloat16)
        pipe.transformer.to("cuda")
        pipe.vae.to("cuda")
        pipe.vae.enable_tiling()
        self.pipe = pipe

    def repaint(self, crops, boxes_per_frame, offset, pinned, seed=0):
        torch, pipe = self.torch, self.pipe
        from diffusers.pipelines.ltx.pipeline_ltx_condition import retrieve_timesteps
        n = len(crops)
        h0, w0 = crops[0].shape[:2]
        # Small crops are enlarged: fine texture survives the 32x latent only at a larger size. Large ones (moving
        # logos) are reduced to what fits.
        s = 1.0
        if min(h0, w0) < MIN_SIDE:
            s = MIN_SIDE / min(h0, w0)
        if h0 * w0 * s * s > MAX_AREA:
            s = math.sqrt(MAX_AREA / (h0 * w0))
        W, H = max(32, round(w0 * s / 32) * 32), max(32, round(h0 * s / 32) * 32)
        sx, sy = W / w0, H / h0
        resized = (W, H) != (w0, h0)
        frames = np.stack([cv2.resize(c, (W, H), interpolation=cv2.INTER_AREA if s < 1 else cv2.INTER_CUBIC)
                           if resized else c for c in crops])
        # The encoder mixes neighbouring frames, so a logo left in the picture leaks into the kept tokens and the model
        # paints it back (badly). Cover it with a plain inpaint first: the latents then never contain it.
        ox, oy = offset
        for i in range(pinned, n):
            hole = np.zeros((H, W), np.uint8)
            for x, y, w, h in boxes_per_frame[i]:
                cv2.rectangle(hole, (int((x - ox - FEATHER) * sx), int((y - oy - FEATHER) * sy)),
                              (int((x - ox + w + FEATHER) * sx), int((y - oy + h + FEATHER) * sy)), 255, -1)
            if hole.any():
                frames[i] = cv2.inpaint(frames[i], hole, 3, cv2.INPAINT_TELEA)
        video = torch.from_numpy(frames).permute(3, 0, 1, 2)[None].to("cuda", torch.bfloat16) / 127.5 - 1
        with torch.no_grad():
            latents = pipe.vae.encode(video).latent_dist.mode()
            latents = pipe._normalize_latents(latents, pipe.vae.latents_mean, pipe.vae.latents_std).float()
        _, C, F, LH, LW = latents.shape
        sp, tp = pipe.vae_spatial_compression_ratio, pipe.vae_temporal_compression_ratio

        # Which tokens to generate: latent cells touching a logo (grown by half a cell) in any frame they cover.
        gen = np.zeros((F, LH, LW), bool)
        ox, oy = offset
        for f in range(F):
            first, last = (0, 0) if f == 0 else ((f - 1) * tp + 1, min(f * tp, n - 1))
            if last < pinned:
                continue
            for i in range(first, last + 1):
                for x, y, w, h in boxes_per_frame[i]:
                    gx0 = max(0, int(((x - ox) * sx - sp // 2) // sp))
                    gy0 = max(0, int(((y - oy) * sy - sp // 2) // sp))
                    gx1 = min(LW, math.ceil(((x - ox + w) * sx + sp // 2) / sp))
                    gy1 = min(LH, math.ceil(((y - oy + h) * sy + sp // 2) / sp))
                    gen[f, gy0:gy1, gx0:gx1] = True
        # Also generate one latent frame before and after (same leak, in time), except where frames are pinned.
        grown = gen.copy()
        grown[1:] |= gen[:-1]
        grown[:-1] |= gen[1:]
        for f in range(F):
            if (0 if f == 0 else min(f * tp, n - 1)) < pinned:
                grown[f] = False
        gen = grown
        keep = torch.from_numpy(~gen).reshape(1, -1).to("cuda", torch.float32)   # 1 = pinned to the original

        packed = pipe._pack_latents(latents)
        noise = torch.randn(packed.shape, generator=torch.Generator("cuda").manual_seed(seed), device="cuda")
        x = keep[..., None] * packed + (1 - keep[..., None]) * noise

        ids = pipe._prepare_video_ids(1, F, LH, LW, device="cuda")
        coords = pipe._scale_video_ids(ids, scale_factor=sp, scale_factor_t=tp, frame_index=0, device="cuda").float()
        coords[:, 0] = coords[:, 0] / self.fps
        timesteps, _ = retrieve_timesteps(pipe.scheduler, None, "cuda", self.TIMESTEPS)
        with torch.no_grad():
            for t in timesteps:
                step_t = torch.min(t.expand(1).unsqueeze(-1).float(), (1 - keep) * 1000.0)
                pred = pipe.transformer(hidden_states=x.to(torch.bfloat16), encoder_hidden_states=self.embeds,
                                        timestep=step_t, encoder_attention_mask=self.embeds_mask,
                                        video_coords=coords, return_dict=False)[0]
                stepped = pipe.scheduler.step(-pred.float(), t, x, per_token_timesteps=step_t, return_dict=False)[0]
                x = torch.where(keep[..., None] > 0, x, stepped)
            out = pipe._unpack_latents(x, F, LH, LW)
            out = pipe._denormalize_latents(out, pipe.vae.latents_mean, pipe.vae.latents_std,
                                            pipe.vae.config.scaling_factor).to(torch.bfloat16)
            t_dec = None
            if pipe.vae.config.timestep_conditioning:
                t_dec = torch.tensor([0.05], device="cuda", dtype=out.dtype)
                out = 0.975 * out + 0.025 * torch.randn_like(out)
            decoded = pipe.vae.decode(out, t_dec, return_dict=False)[0]
        decoded = ((decoded[0].float().clamp(-1, 1) + 1) * 127.5).round().byte().permute(1, 2, 3, 0).cpu().numpy()
        result = []
        for i in range(n):
            frame = decoded[i]
            if resized:
                frame = cv2.resize(frame, (w0, h0), interpolation=cv2.INTER_AREA if s > 1 else cv2.INTER_CUBIC)
            result.append(crops[i] if i < pinned else frame)
        return result


# ---------------------------------------------------------------- remove

def crop_rect(boxes, width, height):
    """A crop around all the boxes with context, sides multiples of 32."""
    x0 = min(b[0] for b in boxes) - MARGIN
    y0 = min(b[1] for b in boxes) - MARGIN
    x1 = max(b[0] + b[2] for b in boxes) + MARGIN
    y1 = max(b[1] + b[3] for b in boxes) + MARGIN
    w = min(width, math.ceil((x1 - x0) / 32) * 32)
    h = min(height, math.ceil((y1 - y0) / 32) * 32)
    x0 = min(max(0, x0), width - w)
    y0 = min(max(0, y0), height - h)
    return x0, y0, w, h


def remove(args):
    info = probe(args.input)
    W, H, fps = info["width"], info["height"], info["fps"]
    total = max(1, round(info["duration"] * fps))
    boxes = [(b["x"], b["y"], b["w"], b["h"]) for b in json.loads(args.boxes)]
    engine = LtxEngine(args.model, fps) if args.engine == "ltx" else OpenCvEngine()

    writer = subprocess.Popen(
        ["ffmpeg", "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", info["fps_text"],
         "-i", "-", "-i", args.input, "-map", "0:v", "-map", "1", "-map", "-1:v", "-map_metadata", "1",
         "-map_chapters", "1", "-c", "copy", "-c:v", "libx264", "-preset", "slow", "-crf", "14", "-pix_fmt", "yuv420p",
         "-f", "matroska", args.output], stdin=subprocess.PIPE)

    # Moving logos: where each one is in every frame, found before repainting (None = not in that frame).
    tracked = track(args.input, info, boxes, args.at) if args.track else None
    frames = read_frames(args.input, info)
    window, window_boxes, done, index = [], [], 0, 0
    carried = 0                     # frames at the start of the window already repainted (from the last window)
    finished = False
    while not finished:
        while len(window) < WINDOW:
            frame = next(frames, None)
            if frame is None:
                finished = True
                break
            window_boxes.append(tracked[index] if tracked and index < len(tracked) else boxes)
            window.append(frame)
            index += 1
        if len(window) <= carried:
            break
        real = len(window)
        while (len(window) - 1) % 8:                  # the last window is padded with its last frame to 8k + 1
            window.append(window[-1])
            window_boxes.append(window_boxes[-1])

        # Logos close together are repainted in one crop; each group gets its own run.
        groups = group_boxes(boxes)
        out = [f.copy() for f in window]
        for group in groups:
            all_boxes = [[window_boxes[i][j] for j in group if window_boxes[i][j] is not None] for i in range(len(window))]
            if not any(all_boxes[carried:]):
                continue
            cx, cy, cw, ch = crop_rect([b for fb in all_boxes for b in fb], W, H)
            crops = [f[cy:cy + ch, cx:cx + cw] for f in out]
            # Invented lettering: try other seeds, keep the cleanest.
            best = None
            for seed in range(ATTEMPTS):
                painted = engine.repaint(crops, all_boxes, (cx, cy), carried, seed=seed)
                score = text_score(painted, all_boxes, (cx, cy), carried)
                if best is None or score < best[0]:
                    best = (score, painted)
                if score <= TEXT_LIMIT:
                    break
            painted = best[1]
            for i in range(carried, len(window)):
                alpha = blend_mask((ch, cw), all_boxes[i], (cx, cy))
                region = out[i][cy:cy + ch, cx:cx + cw].astype(np.float32)
                fill = match_colors(painted[i].astype(np.float32), region, alpha)
                out[i][cy:cy + ch, cx:cx + cw] = (alpha * fill + (1 - alpha) * region).round().clip(0, 255).astype(np.uint8)

        for i in range(carried, real):
            writer.stdin.write(out[i].tobytes())
        done += real - carried
        say(progress=min(done / total, 1), text=f"已处理 {done}/{total} 帧")
        if finished:
            break
        # The next window starts with the last frames of this one, already repainted.
        window = out[real - OVERLAP:real]
        window_boxes = window_boxes[real - OVERLAP:real]
        carried = OVERLAP

    writer.stdin.close()
    say(progress=1, text=f"已处理 {done}/{done} 帧")
    if writer.wait() != 0:
        raise RuntimeError("ffmpeg 编码失败")
    say(done=args.output)


def group_boxes(boxes, gap=MARGIN * 2):
    groups = []
    for i, b in enumerate(boxes):
        for g in groups:
            if any(abs((b[0] + b[2] / 2) - (boxes[j][0] + boxes[j][2] / 2)) < (b[2] + boxes[j][2]) / 2 + gap
                   and abs((b[1] + b[3] / 2) - (boxes[j][1] + boxes[j][3] / 2)) < (b[3] + boxes[j][3]) / 2 + gap
                   for j in g):
                g.append(i)
                break
        else:
            groups.append([i])
    return groups


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    d = sub.add_parser("detect")
    d.add_argument("--input", required=True)
    d.add_argument("--frame", help="save a frame from the middle (PNG) to show the logos on")
    r = sub.add_parser("remove")
    r.add_argument("--input", required=True)
    r.add_argument("--output", required=True)
    r.add_argument("--boxes", required=True, help='JSON list of {"x","y","w","h"}')
    r.add_argument("--track", action="store_true", help="the logos move: follow them through the video")
    r.add_argument("--at", type=float, default=0, help="with --track: time (s) of the frame the boxes were marked on")
    r.add_argument("--engine", choices=["ltx", "opencv"], default="ltx")
    r.add_argument("--model", default="E:/models/ltx/LTX-Video-0.9.8-13B-distilled")
    args = parser.parse_args()
    try:
        if args.command == "detect":
            print(json.dumps(detect(args.input, args.frame), ensure_ascii=False), flush=True)
        else:
            remove(args)
    except Exception as e:  # reported to MediaCenter as the last line
        say(error=f"{type(e).__name__}: {e}")
        sys.exit(1)


if __name__ == "__main__":
    main()
