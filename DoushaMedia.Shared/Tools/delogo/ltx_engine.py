"""Repaint engines for logo removal: LTX-Video (diffusers) and a quick OpenCV stand-in."""
import math

import cv2
import numpy as np

from common import progress

WINDOW = 161     # frames per LTX run (8k + 1); crops are small, so long windows (fewer seams) are cheap
OVERLAP = 9      # frames carried over from the previous window (two latent frames), pinned
MARGIN = 128     # context around a logo in the crop the model sees
MIN_SIDE = 768   # model input size for a crop: short side at least this ...
MAX_AREA = 1280 * 720   # ... and at most this many pixels
FEATHER = 6      # pixels the blend mask grows past the logo, then softens


# ---------------------------------------------------------------- repaint engines

def _place(canvas, region, offset):
    """Write a region's mask into canvas (crop coordinates), clipped."""
    x, y, w, h, m = region
    x, y = x - offset[0], y - offset[1]
    x0, y0 = max(0, x), max(0, y)
    x1, y1 = min(canvas.shape[1], x + w), min(canvas.shape[0], y + h)
    if x1 <= x0 or y1 <= y0:
        return
    part = m[y0 - y:y1 - y, x0 - x:x1 - x]
    canvas[y0:y1, x0:x1] = np.maximum(canvas[y0:y1, x0:x1], part)


def _mask_layer(shape, regions, offset):
    """Binary layer (uint8 0/255) of the regions that have a mask, grown by FEATHER; None if there are none."""
    layer = None
    for r in regions:
        if r[4] is None:
            continue
        if layer is None:
            layer = np.zeros(shape, np.uint8)
        _place(layer, r, offset)
    if layer is not None:
        layer = cv2.dilate(layer, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * FEATHER + 1, 2 * FEATHER + 1)))
    return layer


def blend_mask(shape, regions, offset):
    """Soft mask (0..1) of the logo regions in crop coordinates."""
    m = np.zeros(shape, np.float32)
    ox, oy = offset
    for x, y, w, h, mask in regions:
        if mask is None:
            cv2.rectangle(m, (x - ox - FEATHER, y - oy - FEATHER), (x - ox + w + FEATHER, y - oy + h + FEATHER), 1.0, -1)
    layer = _mask_layer(shape, regions, offset)
    if layer is not None:
        m = np.maximum(m, layer.astype(np.float32) / 255)
    return cv2.GaussianBlur(m, (0, 0), FEATHER / 2)[..., None]


def text_score(painted, regions_per_frame, offset, start):
    """How much more edge detail the painted boxes have than their surroundings (90th percentile over frames). The model
    sometimes invents lettering in empty dark areas; that scores far above real texture (~0.03+ vs <0.02)."""
    ox, oy = offset
    scores = []
    for i in range(start, len(painted)):
        frame = painted[i]
        for x, y, w, h, _ in regions_per_frame[i]:
            x, y = x - ox, y - oy
            x0, y0 = max(0, x - 32), max(0, y - 32)
            x1, y1 = min(frame.shape[1], x + w + 32), min(frame.shape[0], y + h + 32)
            gray = cv2.cvtColor(np.ascontiguousarray(frame[y0:y1, x0:x1]), cv2.COLOR_RGB2GRAY)
            best = None
            # Strict thresholds catch crisp lettering over busy texture; low ones catch faint, translucent lettering
            # (a watermark-like overlay in a dark scene: ~0 with the strict ones, ~0.08 with these). The low ones also
            # see faint real texture, hence their small margin.
            for lo, hi, margin in ((60, 160, 0.0), (20, 50, 0.01)):
                edges = cv2.Canny(gray, lo, hi) > 0
                inner = edges[max(0, y - y0):y - y0 + h, max(0, x - x0):x - x0 + w]
                if inner.size == 0 or edges.size == inner.size:
                    break
                ring = (edges.sum() - inner.sum()) / (edges.size - inner.size)
                s = inner.mean() - 1.5 * ring - margin
                best = s if best is None else max(best, s)
            if best is not None:
                scores.append(best)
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

    def repaint(self, crops, regions_per_frame, offset, pinned, seed=0):
        out = []
        for i, (crop, regions) in enumerate(zip(crops, regions_per_frame)):
            if i < pinned:
                out.append(crop)
                continue
            m = (blend_mask(crop.shape[:2], regions, offset)[..., 0] > 0.05).astype(np.uint8) * 255
            out.append(cv2.inpaint(crop, m, 5, cv2.INPAINT_TELEA))
        return out


class LtxEngine:
    """LTX-Video (diffusers): the crop is encoded, every latent token away from the logo is pinned to the original
    (conditioning tokens keep timestep 0 and are never denoised), and only the logo's tokens are generated."""

    # Naming text or logos (even negated) makes the model draw letters: describe only the picture.
    PROMPT = "Cinematic film footage. The scene continues naturally and seamlessly, same lighting, colors and film grain."
    TIMESTEPS = [1000, 993, 987, 981, 975, 909, 725, 0.03]   # LTX-Video 0.9.8 distilled

    def __init__(self, model, fps, prompt=None):
        import torch
        from diffusers import LTXConditionPipeline
        self.torch = torch
        self.fps = fps
        progress("load", 0, "加载 LTX 模型")
        pipe = LTXConditionPipeline.from_pretrained(model, torch_dtype=torch.bfloat16)
        pipe.text_encoder.to("cuda")
        with torch.no_grad():
            embeds, mask, _, _ = pipe.encode_prompt(prompt or self.PROMPT, do_classifier_free_guidance=False,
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

    def repaint(self, crops, regions_per_frame, offset, pinned, seed=0):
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
            for x, y, w, h, mask in regions_per_frame[i]:
                if mask is not None:
                    continue
                cv2.rectangle(hole, (int((x - ox - FEATHER) * sx), int((y - oy - FEATHER) * sy)),
                              (int((x - ox + w + FEATHER) * sx), int((y - oy + h + FEATHER) * sy)), 255, -1)
            layer = _mask_layer((h0, w0), regions_per_frame[i], offset)
            if layer is not None:
                if resized:
                    layer = cv2.resize(layer, (W, H), interpolation=cv2.INTER_NEAREST)
                hole = np.maximum(hole, layer)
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
                for x, y, w, h, _ in regions_per_frame[i]:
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


# ---------------------------------------------------------------- grouping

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
