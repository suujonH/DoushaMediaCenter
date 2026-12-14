"""Entry point of the edit tools: info / frame / analyze / train / scan / remove / cut / encodetest. stdout carries JSON-line events only."""
import argparse
import json
import os
import sys

import cv2

# -I (isolated mode) does not put the script directory on sys.path and ignores PYTHONIOENCODING
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.stdout.reconfigure(encoding="utf-8")
sys.stderr.reconfigure(encoding="utf-8")

import common
from common import commit, parse_box, probe, progress, say, tmp_path


def cmd_info(a):
    i = probe(a.input)
    say("result", width=i["width"], height=i["height"], fps=i["fps"], fpsText=i["fps_text"],
        duration=i["duration"], interlaced=i["interlaced"], frames=i["frames"])


def cmd_frame(a):
    info = probe(a.input)
    f = common.grab(a.input, info, a.at)
    if f is None:
        raise RuntimeError("无法读取画面")
    if f.shape[1] > a.max_width:
        f = cv2.resize(f, (a.max_width, round(f.shape[0] * a.max_width / f.shape[1])), interpolation=cv2.INTER_AREA)
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    ok, png = cv2.imencode(".png", cv2.cvtColor(f, cv2.COLOR_RGB2BGR), [cv2.IMWRITE_PNG_COMPRESSION, 3])
    if not ok:
        raise RuntimeError("无法写入图片")
    with open(tmp_path(a.out), "wb") as fh:   # imwrite cannot pick an encoder from the .tmp extension
        fh.write(png.tobytes())
    commit(a.out)
    say("result", path=a.out)


def cmd_analyze(a):
    import area
    mode, ratio = area.suggest_mode(a.input, probe(a.input), a.at, parse_box(a.box), a.interval)
    say("suggest", mode=mode)
    say("result", mode=mode, staticRatio=ratio)


def parse_boxes(text) -> list[dict]:
    boxes = json.loads(text)
    if not isinstance(boxes, list) or not boxes:
        raise ValueError("需要至少一个框")
    return boxes


def cmd_train(a):
    import autolabel
    import finetune
    info = probe(a.input)
    work = os.path.join(a.out, "work", "dataset")
    os.makedirs(work, exist_ok=True)
    progress("dataset", 0.0, "正在标注")
    boxes = [(float(b["at"]), (int(b["x"]), int(b["y"]), int(b["w"]), int(b["h"]))) for b in parse_boxes(a.boxes)]
    autolabel.build_dataset(a.input, info, boxes, work, a.interval, lambda d, t: progress("dataset", d, t))
    progress("train", 0.0, "正在训练")
    ckpt = finetune.train(work, a.base, os.path.join(a.out, "work", "run"), a.epochs,
                          lambda d, t: progress("train", d, t))
    progress("export", None, "正在保存模型")
    weights = finetune.export_weights(ckpt, os.path.join(a.out, "model.pth"))
    say("result", weights=weights)


def cmd_scan(a):
    import scan
    info = probe(a.input)
    providers = a.providers.split(",")
    os.makedirs(os.path.dirname(os.path.abspath(a.out)), exist_ok=True)
    if a.mode == "area":
        n = scan.scan_area(a.input, info, [(int(b["x"]), int(b["y"]), int(b["w"]), int(b["h"])) for b in parse_boxes(a.boxes)],
                           a.interval, a.floor, a.out)
    else:
        import detectors
        progress("load", None, "加载检测模型")
        det = detectors.load_finetuned(a.model, providers)
        n = scan.scan(a.input, info, lambda frames: det.detect(frames, a.floor), a.interval, a.floor, a.out)
    say("result", samples=n)


def cmd_remove(a):
    import remove
    remove.run(a)


def cmd_cut(a):
    import cut
    cut.run(a)


def cmd_cutgrid(a):
    import cut
    cut.grid(a)


def cmd_encodetest(a):
    import encode
    encode.run(a)


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)

    def add(name, fn, **args):
        s = sub.add_parser(name)
        s.set_defaults(fn=fn)
        for k, v in args.items():
            s.add_argument("--" + k.replace("_", "-"), **v)

    f = dict(type=float)
    add("info", cmd_info, input=dict(required=True))
    add("frame", cmd_frame, input=dict(required=True), at=dict(required=True, **f), out=dict(required=True),
        max_width=dict(type=int, default=640))
    add("analyze", cmd_analyze, input=dict(required=True), at=dict(required=True, **f), box=dict(required=True),
        interval=dict(default=0.5, **f))
    add("train", cmd_train, input=dict(required=True), boxes=dict(required=True),
        base=dict(required=True), out=dict(required=True), epochs=dict(type=int, default=10),
        interval=dict(default=0.5, **f), providers=dict(default="cuda,cpu"))
    add("scan", cmd_scan, input=dict(required=True), mode=dict(required=True, choices=["detector", "area"]),
        model=dict(), boxes=dict(), interval=dict(required=True, **f), floor=dict(default=0.05, **f),
        out=dict(required=True), providers=dict(default="cuda,cpu"))
    add("remove", cmd_remove, input=dict(required=True), output=dict(required=True), plan=dict(required=True),
        engine=dict(default="ltx", choices=["ltx", "opencv"]), model=dict(), dilate=dict(type=int, default=8),
        prompt=dict(), seed=dict(type=int, default=0), start=dict(type=float), end=dict(type=float))
    add("cut", cmd_cut, input=dict(required=True), output=dict(required=True), remove=dict(required=True))
    add("cutgrid", cmd_cutgrid, input=dict(required=True), out=dict(required=True))
    add("encodetest", cmd_encodetest, input=dict(required=True), out=dict(required=True), clips=dict(required=True),
        rung=dict(required=True), crfs=dict(required=True), spans=dict(required=True),
        frames=dict(type=int, default=12), dark=dict(type=int, default=2), seed=dict(type=int))
    a = p.parse_args()
    try:
        a.fn(a)
    except Exception as e:
        say("error", message=f"{type(e).__name__}: {e}")
        sys.exit(1)


if __name__ == "__main__":
    main()
