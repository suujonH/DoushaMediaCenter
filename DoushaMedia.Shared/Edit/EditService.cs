using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Edit;

/// <summary>Edit work through EditEngine, cached per session key (sha256 parameters: any stable per-file key).</summary>
public sealed class EditService(Func<EditSettings> settings, Func<string> workingDirectory)
{
    /// <summary>One GPU job at a time (training, scanning, removing).</summary>
    private static readonly SemaphoreSlim Gpu = new(1, 1);
    private static readonly ConcurrentDictionary<string, MediaGeometry> InfoCache = new();
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public EditSessionStore Sessions { get; } = new(workingDirectory);

    private EditSettings Edit => settings();

    public async Task<MediaGeometry> InfoAsync(string source, CancellationToken ct)
    {
        var file = new FileInfo(source);
        var key = $"{file.FullName}|{(file.Exists ? file.Length : 0)}|{(file.Exists ? file.LastWriteTimeUtc.Ticks : 0)}";
        if (InfoCache.TryGetValue(key, out var cached))
            return cached;
        var r = await RunAsync(["info", "--input", source], _ => { }, ct);
        var info = new MediaGeometry(r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32(),
            r.GetProperty("fps").GetDouble(), r.GetProperty("duration").GetDouble(),
            r.TryGetProperty("interlaced", out var il) && il.ValueKind == JsonValueKind.True);
        InfoCache[key] = info;
        return info;
    }

    public async Task<string> ThumbnailAsync(string sha256, string source, string selectionId, double at, CancellationToken ct)
    {
        var dir = Path.Combine(Sessions.DirectoryOf(sha256), "thumbs");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, selectionId + ".png");
        await RunAsync(["frame", "--input", source, "--at", Num(at), "--out", path, "--max-width", "640"], _ => { }, ct);
        return path;
    }

    /// <summary>Area when the engine says the overlay stays put while its content changes; any failure gives Detector.</summary>
    public async Task<SelectionMode> SuggestModeAsync(string source, BoxAt box, double interval, CancellationToken ct)
    {
        try
        {
            var r = await RunAsync(["analyze", "--input", source, "--at", Num(box.At), "--box", BoxJson(box),
                "--interval", Num(interval)], _ => { }, ct);
            return r.TryGetProperty("mode", out var m) && m.GetString() == "area" ? SelectionMode.Area : SelectionMode.Detector;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return SelectionMode.Detector;
        }
    }

    public async Task<string> TrainAsync(string sha256, string source, IReadOnlyList<BoxAt> boxes, double interval,
        IProgress<EngineProgress> progress, CancellationToken ct)
    {
        var edit = Edit;
        var baseFile = new FileInfo(edit.BaseModel);
        var key = Hash($"{sha256}|{string.Join(";", boxes.Select(b => $"{Num(b.At)}:{b.X},{b.Y},{b.W},{b.H}"))}|{edit.TrainEpochs}|{edit.BaseModel}|" +
                       $"{(baseFile.Exists ? baseFile.Length : 0)}|{(baseFile.Exists ? baseFile.LastWriteTimeUtc.Ticks : 0)}|{EditEngine.Version}");
        var outDir = Path.Combine(Sessions.DirectoryOf(sha256), "models", key);
        var model = Path.Combine(outDir, "model.pth");
        if (File.Exists(model))
            return model;
        Directory.CreateDirectory(outDir);
        return await InGpuAsync(progress, async () =>
        {
            var r = await RunAsync(["train", "--input", source, "--boxes", BoxesJson(boxes, withAt: true),
                "--base", edit.BaseModel, "--out", outDir, "--epochs", edit.TrainEpochs.ToString(Inv),
                "--interval", Num(interval), "--providers", edit.Providers], e => Report(e, progress), ct);
            return r.GetProperty("weights").GetString() ?? model;
        }, ct);
    }

    public async Task<(string File, IReadOnlyList<ScanSample> Samples)> ScanAsync(string sha256, string source,
        SelectionDefinition selection, IProgress<EngineProgress> progress, Action<ScanSample>? live, CancellationToken ct)
    {
        var edit = Edit;
        string? model = selection.Mode switch
        {
            SelectionMode.Detector => selection.Weights ?? throw new InvalidOperationException("还没有检测模型"),
            _ => null,
        };
        var boxes = selection.Mode == SelectionMode.Area ? selection.Boxes : [];
        if (selection.Mode == SelectionMode.Area && boxes.Count == 0)
            throw new InvalidOperationException("区域选区需要先画框");
        var modelFile = model == null ? null : new FileInfo(model);
        var key = Hash($"{selection.Mode.ToString().ToLowerInvariant()}|{model}|{(modelFile is { Exists: true } ? modelFile.Length : 0)}|" +
                       $"{(modelFile is { Exists: true } ? modelFile.LastWriteTimeUtc.Ticks : 0)}|" +
                       $"{string.Join(";", boxes.Select(b => $"{b.X},{b.Y},{b.W},{b.H}"))}|{selection.Interval.ToString("F3", Inv)}|{EditEngine.Version}");
        var dir = Path.Combine(Sessions.DirectoryOf(sha256), "scans");
        var file = Path.Combine(dir, key + ".jsonl");
        if (File.Exists(file))
        {
            var cached = LoadSamples(file);
            if (live != null)
                foreach (var s in cached)
                    live(s);
            return (file, cached);
        }
        Directory.CreateDirectory(dir);
        await InGpuAsync(progress, async () =>
        {
            var args = new List<string>
            {
                "scan", "--input", source, "--mode", selection.Mode.ToString().ToLowerInvariant(),
            };
            if (model != null)
                args.AddRange(["--model", model]);
            if (boxes.Count > 0)
                args.AddRange(["--boxes", BoxesJson(boxes, withAt: false)]);
            args.AddRange(["--interval", Num(selection.Interval), "--floor", "0.05", "--out", file,
                "--providers", edit.Providers]);
            return await RunAsync(args, e =>
            {
                if (e.TryGetProperty("event", out var ev) && ev.GetString() == "sample")
                    live?.Invoke(ParseSample(e));
                else
                    Report(e, progress);
            }, ct);
        }, ct);
        return (file, LoadSamples(file));
    }

    public IReadOnlyList<ScanSample> LoadSamples(string scanFile)
    {
        var list = new List<ScanSample>();
        foreach (var line in File.ReadLines(scanFile))
        {
            if (line.Length == 0)
                continue;
            using var doc = JsonDocument.Parse(line);
            list.Add(ParseSample(doc.RootElement));
        }
        return list;
    }

    public async Task<string> RemoveAsync(string sha256, string source,
        IReadOnlyList<(SelectionDefinition Selection, IReadOnlyList<DetectedRange> Ranges)> selections,
        (double Start, double End)? span, IProgress<EngineProgress> progress, CancellationToken ct)
    {
        var used = selections.Where(s => s.Ranges.Count > 0).ToList();
        if (used.Count == 0)
            throw new InvalidOperationException("没有可去除的范围");
        var edit = Edit;
        var dir = Sessions.DirectoryOf(sha256);
        var work = Path.Combine(dir, "work");
        var trial = Path.Combine(dir, "trial");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(trial);

        var plan = new
        {
            selections = used.Select(s => new
            {
                id = s.Selection.Id,
                mode = s.Selection.Mode.ToString().ToLowerInvariant(),
                samples = s.Selection.ScanFile,
                interval = s.Selection.Interval,
                threshold = s.Selection.Threshold,
                boxes = s.Selection.Boxes.Select(b => new { x = b.X, y = b.Y, w = b.W, h = b.H }),
                ranges = s.Ranges.Select(r => new[] { r.Start, r.End }),
            }),
        };
        var planFile = Path.Combine(work, "plan.json");
        await File.WriteAllTextAsync(planFile, JsonSerializer.Serialize(plan), ct);

        var prefix = span == null ? "trial-" : "clip-";
        var n = Directory.EnumerateFiles(trial, prefix + "*").Count() + 1;
        var output = Path.Combine(trial, $"{prefix}{n}.mkv");

        return await InGpuAsync(progress, async () =>
        {
            var args = new List<string>
            {
                "remove", "--input", source, "--output", output, "--plan", planFile,
                "--engine", edit.Engine, "--model", edit.LtxModel, "--dilate", edit.MaskDilate.ToString(Inv),
            };
            if (!string.IsNullOrWhiteSpace(edit.LtxPrompt))
                args.AddRange(["--prompt", edit.LtxPrompt.ReplaceLineEndings(" ").Trim()]);
            args.AddRange(["--seed", edit.LtxSeed.ToString(Inv)]);
            if (span is { } sp)
                args.AddRange(["--start", Num(sp.Start), "--end", Num(sp.End)]);
            await RunAsync(args, e => Report(e, progress), ct);
            return output;
        }, ct);
    }

    /// <summary>剪辑: deletes the time ranges (original timeline, seconds) by smart cut; no GPU involved, so it runs at once.</summary>
    public async Task<string> CutAsync(string sha256, string source, IReadOnlyList<(double Start, double End)> remove,
        IProgress<EngineProgress> progress, CancellationToken ct)
    {
        if (remove.Count == 0)
            throw new InvalidOperationException("没有要删除的时间段");
        var trial = Path.Combine(Sessions.DirectoryOf(sha256), "trial");
        Directory.CreateDirectory(trial);
        var n = Directory.EnumerateFiles(trial, "cut-*").Count() + 1;
        var output = Path.Combine(trial, $"cut-{n}.mkv");
        var json = JsonSerializer.Serialize(remove.Select(r => new[] { r.Start, r.End }));
        await RunAsync(["cut", "--input", source, "--output", output, "--remove", json], e => Report(e, progress), ct);
        return output;
    }

    /// <summary>
    /// Times (seconds) where a cut lands on a video frame and an audio packet boundary at once, so both are cut at the
    /// same moment; null = any frame (no audio). Cached per file.
    /// </summary>
    public async Task<IReadOnlyList<double>?> CutGridAsync(string sha256, string source, CancellationToken ct)
    {
        var dir = Sessions.DirectoryOf(sha256);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "cutgrid.json");
        if (!File.Exists(file))
            await RunAsync(["cutgrid", "--input", source, "--out", file], _ => { }, ct);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("every_frame", out var every) && every.ValueKind == JsonValueKind.True)
            return null;
        return root.GetProperty("points").EnumerateArray().Select(p => p.GetDouble()).ToList();
    }

    /// <summary>Test-encodes short spans at several CRFs and extracts sample frames; CPU only, cached per parameters.</summary>
    public async Task<EncodeTestResult> EncodeTestAsync(string sha256, string source, EncodeTestRequest request,
        IProgress<EngineProgress> progress, CancellationToken ct)
    {
        if (request.Crfs.Count == 0)
            throw new InvalidOperationException("没有 CRF");
        if (request.Spans.Count == 0)
            throw new InvalidOperationException("没有测试片段");
        var crfs = request.Crfs.Select(c => Num(c)).ToList();
        var spans = string.Join(";", request.Spans.Select(s => $"{s.Start.ToString("F3", Inv)}-{s.End.ToString("F3", Inv)}"));
        var key = Hash($"{sha256}|{request.Codec}|{request.Width}x{request.Height}|{request.MaxKbps}|{request.Preset}|" +
                       $"{request.SegmentSeconds}|{request.Deinterlace}|{request.Tonemap}|{string.Join(",", crfs)}|{spans}|" +
                       $"{request.Frames}|{request.Dark}|{EncodeTest.Version}");
        var root = Path.Combine(Sessions.DirectoryOf(sha256), "encode");
        var dir = Path.Combine(root, key);
        var file = Path.Combine(dir, "result.json");
        if (File.Exists(file))
            return EncodeTestResult.Parse(await File.ReadAllTextAsync(file, ct), dir);
        Directory.CreateDirectory(dir);
        var clips = Path.Combine(root, "clips");
        Directory.CreateDirectory(clips);
        var rung = JsonSerializer.Serialize(new
        {
            codec = request.Codec, width = request.Width, height = request.Height, maxKbps = request.MaxKbps,
            preset = request.Preset, segmentSeconds = request.SegmentSeconds, deinterlace = request.Deinterlace,
            tonemap = request.Tonemap
        });
        await RunAsync(["encodetest", "--input", source, "--out", dir, "--clips", clips, "--rung", rung,
            "--crfs", JsonSerializer.Serialize(request.Crfs),
            "--spans", JsonSerializer.Serialize(request.Spans.Select(s => new[] { s.Start, s.End })),
            "--frames", request.Frames.ToString(Inv), "--dark", request.Dark.ToString(Inv)], e => Report(e, progress), ct);
        return EncodeTestResult.Parse(await File.ReadAllTextAsync(file, ct), dir);
    }

    private Task<JsonElement> RunAsync(IReadOnlyList<string> args, Action<JsonElement> onEvent, CancellationToken ct) =>
        EditEngine.RunAsync(Edit.Python, EditEngine.Script, args, onEvent, ct);

    /// <summary>Runs <paramref name="work"/> holding the GPU slot that training, scanning and removal use.</summary>
    public static async Task<T> RunOnGpuAsync<T>(Func<Task<T>> work, Action? waiting, CancellationToken ct)
    {
        if (!Gpu.Wait(0))
        {
            waiting?.Invoke();
            await Gpu.WaitAsync(ct);
        }
        try { return await work(); }
        finally { Gpu.Release(); }
    }

    private static async Task<T> InGpuAsync<T>(IProgress<EngineProgress> progress, Func<Task<T>> work, CancellationToken ct)
    {
        if (!Gpu.Wait(0))
        {
            progress.Report(new EngineProgress("wait", null, "等待其他编辑任务"));
            await Gpu.WaitAsync(ct);
        }
        try { return await work(); }
        finally { Gpu.Release(); }
    }

    private static void Report(JsonElement e, IProgress<EngineProgress> progress)
    {
        if (!e.TryGetProperty("event", out var ev) || ev.GetString() != "progress")
            return;
        double? done = e.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : null;
        progress.Report(new EngineProgress(
            e.TryGetProperty("stage", out var st) ? st.GetString() ?? "" : "",
            done,
            e.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : ""));
    }

    private static ScanSample ParseSample(JsonElement e)
    {
        var dets = new List<Detection>();
        if (e.TryGetProperty("dets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in arr.EnumerateArray())
            {
                List<(int, int)>? poly = null;
                if (d.TryGetProperty("poly", out var p) && p.ValueKind == JsonValueKind.Array)
                    poly = p.EnumerateArray().Select(pt => (pt[0].GetInt32(), pt[1].GetInt32())).ToList();
                dets.Add(new Detection(d.GetProperty("x").GetInt32(), d.GetProperty("y").GetInt32(),
                    d.GetProperty("w").GetInt32(), d.GetProperty("h").GetInt32(), d.GetProperty("score").GetDouble(), poly));
            }
        }
        return new ScanSample(e.GetProperty("t").GetDouble(), dets);
    }

    private static string Num(double v) => v.ToString("0.###", Inv);

    private static string BoxesJson(IReadOnlyList<BoxAt> boxes, bool withAt) => JsonSerializer.Serialize(boxes.Select(b =>
        withAt ? (object)new { at = b.At, x = b.X, y = b.Y, w = b.W, h = b.H } : new { x = b.X, y = b.Y, w = b.W, h = b.H }));

    private static string BoxJson(BoxAt b) => JsonSerializer.Serialize(new { x = b.X, y = b.Y, w = b.W, h = b.H });

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
}
