"""Fine-tune RF-DETR segmentation on a per-selection dataset (in a child process) and store the weights."""
import json
import math
import os
import random
import shutil
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # -I does not add the script directory
from common import commit, tmp_path  # noqa: E402

BATCH = 8
MIN_FREE_GB_BATCH8 = 12.0   # peak at batch 8 was ~11 GB
MIN_FREE_GB_BATCH4 = 6.5
STALL_SECONDS = 300         # no progress line for this long: the child is considered hung
NO_RETRY = 3               # worker exit code: failure that a retry cannot fix (message in the feed file)


def train(dataset_dir, base_weights, out_dir, epochs, on_progress) -> str:
    """Runs the training in a child process (about 15% of runs crash at torch startup: retried once). Returns the checkpoint path.
    The child talks through files only: DataLoader workers of a crashed child outlive it and would keep a pipe open forever."""
    os.makedirs(out_dir, exist_ok=True)
    ckpt = os.path.join(out_dir, "weights.pth")
    feed, log = os.path.join(out_dir, "feed.jsonl"), os.path.join(out_dir, "train.log")
    last = ""
    for attempt in range(2):
        for p in (feed, ckpt):
            if os.path.exists(p):
                os.remove(p)
        cmd = [sys.executable, "-I", os.path.abspath(__file__), "--worker", dataset_dir, base_weights, ckpt, str(epochs), feed]
        with open(log, "w", encoding="utf-8") as logfh:
            proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=logfh, stderr=subprocess.STDOUT)
        seen, error, stalled = 0, None, False
        moved = time.monotonic()
        while True:
            done = proc.poll() is not None
            if os.path.exists(feed):
                with open(feed, encoding="utf-8") as fh:
                    lines = fh.read().splitlines()
                for line in lines[seen:]:
                    msg = json.loads(line)
                    if "error" in msg:
                        error = msg["error"]
                    else:
                        on_progress(msg["done"], msg["text"])
                if len(lines) > seen:
                    moved = time.monotonic()
                seen = len(lines)
            if done:
                break
            # A hung child (seen at startup on Windows) never reports again: kill it and retry.
            if time.monotonic() - moved > STALL_SECONDS:
                subprocess.run(["taskkill", "/PID", str(proc.pid), "/T", "/F"], capture_output=True)
                proc.wait()
                stalled = True
                break
            time.sleep(0.5)
        if stalled:
            last = "训练没有响应"
            if attempt == 0:
                on_progress(0.0, "训练没有响应，正在重试")
            continue
        code = proc.returncode
        if code == 0 and os.path.exists(ckpt):
            return ckpt
        if code == NO_RETRY:
            raise RuntimeError(error or "训练无法进行")
        with open(log, encoding="utf-8", errors="replace") as fh:
            tail = fh.read()[-1500:]
        print(f"training child exited with {code}:\n{tail}", file=sys.stderr, flush=True)
        last = error or f"训练进程异常退出（代码 {code}）"
        if attempt == 0:
            on_progress(0.0, "训练进程异常，正在重试")
    raise RuntimeError(last)


def export_weights(checkpoint, out_path) -> str:
    """The weights stay a torch checkpoint (detectors.load_finetuned sniffs the format; ONNX is not used)."""
    shutil.copyfile(checkpoint, tmp_path(out_path))
    commit(out_path)
    return out_path


FEED = None


def _emit(done=None, text="", **extra):
    with open(FEED, "a", encoding="utf-8") as fh:
        fh.write(json.dumps({"done": done, "text": text, **extra}, ensure_ascii=False) + "\n")


def _worker(ds_dir, base, out_path, epochs):
    """Minimal loop on rfdetr's own builders (pytorch_lightning is not installed): AdamW head 1e-4 / backbone 5e-5,
    cosine, bf16 autocast, grad clip 0.1, multi-scale."""
    import torch
    import torch.nn.functional as F
    if not torch.cuda.is_available():
        _emit(error="没有可用的 GPU，无法训练")
        sys.exit(NO_RETRY)
    free = torch.cuda.mem_get_info()[0] / 2 ** 30
    batch = BATCH if free >= MIN_FREE_GB_BATCH8 else 4
    if free < MIN_FREE_GB_BATCH4:
        _emit(error=f"显存不足：可用 {free:.1f} GB，训练至少需要 {MIN_FREE_GB_BATCH4:.0f} GB，请关闭其他占用显卡的程序")
        sys.exit(NO_RETRY)
    from rfdetr import RFDETRSegMedium
    from rfdetr._namespace import _namespace_from_configs
    from rfdetr.config import SegmentationTrainConfig
    from rfdetr.datasets import build_dataset
    from rfdetr.datasets.coco import compute_multi_scale_scales
    from rfdetr.models.lwdetr import build_criterion_from_config
    from rfdetr.utilities.tensors import make_collate_fn

    _emit(0.0, "加载基础模型")
    wrapper = RFDETRSegMedium(pretrain_weights=base, num_classes=1)   # re-initialises the 1-class head
    mc = wrapper.model_config
    tc = SegmentationTrainConfig(dataset_dir=ds_dir, output_dir=os.path.dirname(out_path), epochs=epochs, batch_size=batch, lr=1e-4)
    ns = _namespace_from_configs(mc, tc)
    ds = build_dataset("train", ns, mc.resolution)
    # No worker processes: spawned DataLoader workers sometimes hang on Windows, and the dataset is small.
    dl = torch.utils.data.DataLoader(ds, batch_size=batch, shuffle=True, drop_last=True, num_workers=0,
                                     collate_fn=make_collate_fn(block_size=mc.patch_size * mc.num_windows))
    criterion, _ = build_criterion_from_config(mc, tc)
    dev = torch.device("cuda")
    net = wrapper.model.model.to(dev).train()
    criterion.to(dev)
    bb = [p for n, p in net.named_parameters() if p.requires_grad and "backbone" in n]
    rest = [p for n, p in net.named_parameters() if p.requires_grad and "backbone" not in n]
    opt = torch.optim.AdamW([{"params": rest, "lr": 1e-4}, {"params": bb, "lr": 5e-5}], weight_decay=1e-4)
    steps = epochs * len(dl)
    sched = torch.optim.lr_scheduler.LambdaLR(opt, lambda k: 0.5 * (1 + math.cos(math.pi * k / max(1, steps))))
    scales = compute_multi_scale_scales(mc.resolution, True, mc.patch_size, mc.num_windows)
    for ep in range(epochs):
        for samples, targets in dl:
            samples = samples.to(dev)
            targets = [{k: (v.to(dev) if torch.is_tensor(v) else v) for k, v in t.items()} for t in targets]
            sc = random.choice(scales)
            samples.tensors = F.interpolate(samples.tensors, size=sc, mode="bilinear", align_corners=False)
            samples.mask = F.interpolate(samples.mask.unsqueeze(1).float(), size=sc, mode="nearest").squeeze(1).bool()
            with torch.autocast("cuda", dtype=torch.bfloat16):
                out = net(samples, targets)
                ld = criterion(out, targets)
                wd = criterion.weight_dict
                loss = sum(ld[k] * wd[k] for k in ld if k in wd)
            opt.zero_grad(set_to_none=True)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(net.parameters(), 0.1)
            opt.step()
            sched.step()
        _emit((ep + 1) / epochs, f"第 {ep + 1}/{epochs} 轮")
    torch.save({"model": net.state_dict(), "base": base}, tmp_path(out_path))
    commit(out_path)


if __name__ == "__main__" and len(sys.argv) > 1 and sys.argv[1] == "--worker":
    FEED = sys.argv[6]
    _worker(sys.argv[2], sys.argv[3], sys.argv[4], int(sys.argv[5]))
