"""Instance-segmentation detectors used for scanning: RF-DETR mosaic model (ONNX) and per-selection fine-tuned weights (torch)."""
from typing import TypedDict

import cv2
import numpy as np

BATCH = 8
MAX_PER_FRAME = 20   # keep the strongest detections only (floor is low)
_PROVIDERS = {"tensorrt": "TensorrtExecutionProvider", "cuda": "CUDAExecutionProvider", "cpu": "CPUExecutionProvider"}


class Detection(TypedDict):
    x: int
    y: int
    w: int
    h: int
    score: float
    poly: list[list[int]] | None


def _sigmoid(a):
    return 1 / (1 + np.exp(-a))


def _polygon(mask: np.ndarray, x0: int, y0: int) -> list[list[int]] | None:
    """Largest outline of a binary mask crop, in frame pixels (crop origin x0, y0)."""
    contours, _ = cv2.findContours(mask.astype(np.uint8), cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    if not contours:
        return None
    c = cv2.approxPolyDP(max(contours, key=cv2.contourArea), 1.5, True)
    return [[int(p[0][0]) + x0, int(p[0][1]) + y0] for p in c] if len(c) >= 3 else None


class OnnxSegDetector:
    """RF-DETR segmentation exported to ONNX (input [b,3,S,S]; outputs dets, labels, masks)."""

    def __init__(self, path: str, providers: list[str], class_ids: list[int] | None = None):
        import onnxruntime as ort
        if hasattr(ort, "preload_dlls"):
            ort.preload_dlls()   # CUDA 13 libraries shipped next to the package; must load before the session
        available = set(ort.get_available_providers())
        chosen = [_PROVIDERS[p] for p in providers if p in _PROVIDERS and _PROVIDERS[p] in available] or ["CPUExecutionProvider"]
        self.session = ort.InferenceSession(path, providers=chosen)
        inp = self.session.get_inputs()[0]
        self.input_name = inp.name
        self.size = int(inp.shape[-1])
        self.class_ids = class_ids

    def preprocess(self, frames: list[np.ndarray]) -> np.ndarray:
        """Letterbox: long side to S, bottom/right padded with 0; RGB, 0..1, no mean/std."""
        s = self.size
        batch = np.zeros((len(frames), 3, s, s), np.float32)
        for i, f in enumerate(frames):
            h, w = f.shape[:2]
            k = s / max(h, w)
            nw, nh = int(round(w * k)), int(round(h * k))
            small = cv2.resize(f, (nw, nh), interpolation=cv2.INTER_LINEAR)
            batch[i, :, :nh, :nw] = small.transpose(2, 0, 1) / 255.0
        return batch

    def postprocess(self, outputs, frame_shape: tuple[int, int], floor: float) -> list[list[Detection]]:
        dets, labels, masks = outputs[0], outputs[1], outputs[2]
        h, w = frame_shape
        s = self.size
        k = s / max(h, w)
        nw, nh = int(round(w * k)), int(round(h * k))
        result: list[list[Detection]] = []
        for b in range(dets.shape[0]):
            logits = labels[b] if self.class_ids is None else labels[b][:, self.class_ids]
            scores = _sigmoid(logits).max(axis=1)
            found: list[Detection] = []
            for q in np.argsort(-scores)[:MAX_PER_FRAME]:
                if scores[q] < floor:
                    break
                cx, cy, bw, bh = dets[b, q] * s            # canvas pixels
                x0, y0 = max(0, int(round((cx - bw / 2) / k))), max(0, int(round((cy - bh / 2) / k)))
                x1, y1 = min(w, int(round((cx + bw / 2) / k))), min(h, int(round((cy + bh / 2) / k)))
                if x1 - x0 < 2 or y1 - y0 < 2:
                    continue
                poly = None
                m = cv2.resize(masks[b, q], (s, s), interpolation=cv2.INTER_LINEAR)[:nh, :nw]
                crop = m[int(y0 * k):max(int(y1 * k), int(y0 * k) + 1), int(x0 * k):max(int(x1 * k), int(x0 * k) + 1)]
                if crop.size:
                    poly = _polygon(cv2.resize(crop, (x1 - x0, y1 - y0), interpolation=cv2.INTER_LINEAR) > 0, x0, y0)
                found.append(Detection(x=x0, y=y0, w=x1 - x0, h=y1 - y0, score=float(scores[q]), poly=poly))
            result.append(found)
        return result

    def detect(self, frames: list[np.ndarray], floor: float) -> list[list[Detection]]:
        out: list[list[Detection]] = []
        for i in range(0, len(frames), BATCH):
            chunk = frames[i:i + BATCH]
            outputs = self.session.run(None, {self.input_name: self.preprocess(chunk)})
            out += self.postprocess(outputs, chunk[0].shape[:2], floor)
        return out


class TorchSegDetector:
    """Fine-tuned RF-DETR weights (checkpoint written by finetune.py), run through rfdetr's compiled predictor."""

    def __init__(self, path: str):
        import torch
        from rfdetr import RFDETRSegMedium
        ck = torch.load(path, map_location="cpu", weights_only=False)
        self.wrapper = RFDETRSegMedium(pretrain_weights=ck["base"], num_classes=1)
        self.wrapper.model.model.load_state_dict(ck["model"])
        self.wrapper.model.model.eval()
        try:
            # fixed batch, fp16: ~5 ms/frame after a ~20 s compile; the last batch is padded
            self.predictor = self.wrapper.inference(batch_size=BATCH, dtype=torch.float16)
            self.fixed = True
        except Exception as e:   # compile can fail on odd setups: eager predict is slower but works
            import sys
            print(f"inference() failed, using predict(): {e}", file=sys.stderr)
            self.predictor = self.wrapper
            self.fixed = False

    def detect(self, frames: list[np.ndarray], floor: float) -> list[list[Detection]]:
        out: list[list[Detection]] = []
        for i in range(0, len(frames), BATCH):
            chunk = frames[i:i + BATCH]
            imgs = chunk + [chunk[-1]] * (BATCH - len(chunk)) if self.fixed else chunk
            res = self.predictor.predict(imgs, threshold=floor)
            if not isinstance(res, list):
                res = [res]
            for f, d in zip(chunk, res):
                out.append(self._convert(d, f.shape[:2]))
        return out

    @staticmethod
    def _convert(d, shape) -> list[Detection]:
        h, w = shape
        found: list[Detection] = []
        conf = np.asarray(d.confidence)
        masks = getattr(d, "mask", None)
        for q in np.argsort(-conf)[:MAX_PER_FRAME]:
            x0, y0, x1, y1 = (float(v) for v in d.xyxy[q])
            x0, y0, x1, y1 = max(0, int(round(x0))), max(0, int(round(y0))), min(w, int(round(x1))), min(h, int(round(y1)))
            if x1 - x0 < 2 or y1 - y0 < 2:
                continue
            poly = None
            if masks is not None:
                poly = _polygon(masks[q][y0:y1, x0:x1], x0, y0)
            found.append(Detection(x=x0, y=y0, w=x1 - x0, h=y1 - y0, score=float(conf[q]), poly=poly))
        return found


def load_mosaic(path, providers) -> OnnxSegDetector:
    return OnnxSegDetector(path, providers, class_ids=[1])   # class 0 is Background


def load_finetuned(path, providers):
    """Torch checkpoints are zip files ('PK'); anything else is treated as a real ONNX export."""
    with open(path, "rb") as fh:
        head = fh.read(2)
    return TorchSegDetector(path) if head == b"PK" else OnnxSegDetector(path, providers)
