using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Quality measurement of one (source, quality, CRF, encoder): encodes sample spans (as set by the user) or the whole file, reads
/// every frame's encoded size and measures every frame's VMAF (always on the GPU) against the same frames scaled but not encoded. The sample's
/// files are deleted; a whole-file encode can be kept (<c>keepEncodeAs</c>). The numbers are always kept.
/// </summary>
public static class QualityProbe
{
    private const string Tonemap = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";
    private const string Deinterlace = "bwdif=mode=send_frame:deint=interlaced";
    private const string TenBit = "yuv420p10le";
    private const string EightBit = "yuv420p";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Lazy<Task<string>> Encoders = new(ListEncodersAsync);

    /// <summary>One row of the H.264 level table (DoushaMediaWorker AvcLevels.Table).</summary>
    internal readonly record struct AvcLevel(int Idc, int MaxMbps, int MaxFrameMbs, int MaxDpbMbs, int MaxKbps, int MaxCpbKbits);

    internal static readonly AvcLevel[] AvcLevels =
    [
        new(30, 40500, 1620, 8100, 12500, 12500), new(31, 108000, 3600, 18000, 17500, 17500),
        new(32, 216000, 5120, 20480, 25000, 25000), new(41, 245760, 8192, 32768, 62500, 78125),
        new(42, 522240, 8704, 34816, 62500, 78125), new(50, 589824, 22080, 110400, 168750, 168750),
        new(51, 983040, 36864, 184320, 300000, 300000), new(52, 2073600, 36864, 184320, 300000, 300000),
    ];

    /// <summary>Stable id of the quality: codec, size, cap, x26x preset, segment seconds, deinterlace, tonemap and the frame rate if converted.</summary>
    public static string QualityId(TranscodePlan plan, VideoRung rung) =>
        string.Create(Inv, $"{rung.Codec}|{rung.Width}x{rung.Height}|{rung.MaxKbps}|{plan.Preset}|{plan.SegmentSeconds}|{(plan.Deinterlace ? 1 : 0)}|{(plan.TonemapHdr ? 1 : 0)}{FrameRates.IdPart(rung.Fps)}");

    /// <summary>Takes a <see cref="QualityId"/> apart into the one with neither cap nor converted rate, and those two (0: no cap; null: not converted).</summary>
    internal static (string Quality, int MaxKbps, double? Fps) Split(string qualityId)
    {
        var (quality, fps) = FrameRates.Split(qualityId);
        var parts = quality.Split('|');
        if (parts.Length < 3 || !int.TryParse(parts[2], NumberStyles.Integer, Inv, out var cap))
            return (quality, 0, fps);
        parts[2] = "";
        return (string.Join('|', parts), cap, fps);
    }

    /// <summary>"上限 6,000", or "不限".</summary>
    internal static string CapText(int maxKbps) => maxKbps > 0 ? $"上限 {maxKbps.ToString("N0", Inv)}" : "不限";

    /// <summary>Display, e.g. "1080p · H.265".</summary>
    public static string QualityName(VideoRung rung)
    {
        var size = rung.Height > 0 ? $"{rung.Height}p" : rung.Width > 0 ? $"宽 {rung.Width}" : "原尺寸";
        var codec = rung.Codec switch { "h265" => "H.265", "h264" => "H.264", var c => c.ToUpperInvariant() };
        return $"{size} · {codec}";
    }

    /// <summary>Picture height, codec and their name ("1080p H.265") of a <see cref="QualityId"/>.</summary>
    internal static (int Height, string Codec, string Name) SizeOf(string qualityId)
    {
        var parts = qualityId.Split('|');
        var size = parts.Length > 1 ? parts[1].Split('x') : [];
        var height = size.Length == 2 && int.TryParse(size[1], NumberStyles.Integer, Inv, out var h) ? h : 0;
        var codec = parts[0] switch { "h265" => "H.265", "h264" => "H.264", var c => c.ToUpperInvariant() };
        return (height, codec, height > 0 ? $"{height}p {codec}" : codec);
    }

    /// <summary>
    /// Encodes (CPU: Worker args; GPU: NVENC), reads per-frame sizes (ffprobe on the output), measures per-frame VMAF.
    /// </summary>
    /// <param name="sourceFps">The frame rate nearly all of the source has; null: what the file says.</param>
    public static async Task<QualityRecord> RunAsync(string sha256, string source, TranscodePlan plan, VideoRung rung, double crf,
        ProbeEncoder encoder, ProbeScope scope, double duration, Action<double, string> onProgress, CancellationToken ct, string? keepEncodeAs = null,
        QualityTestSettings? sampling = null, LiveProbe? live = null, double? sourceFps = null)
    {
        if (duration <= 0)
            throw new InvalidOperationException("时长未知，无法测量");
        var parts = (sampling ?? new QualityTestSettings()).Normalized();
        var spans = scope == ProbeScope.Full ? [(0.0, duration)]
            : EncodeSpans.Auto(duration, parts.Spans, parts.SpanSeconds, parts.SkipStart / 100, parts.SkipEnd / 100);
        if (spans.Count == 0)
            throw new InvalidOperationException("时长未知，无法测量");
        var gpu = encoder == ProbeEncoder.Gpu;
        var hevc = rung.Codec != "h264";
        if (gpu && !await HasNvencAsync(hevc, ct))
            throw new InvalidOperationException("没有可用的 NVENC");
        var fps = !gpu && !hevc ? rung.Fps ?? await ProbeFpsAsync(source, ct) : 30;
        var chain = FilterChain(plan, rung, encoder);
        // x264 goes by the frames' own times.
        var capped = rung.MaxKbps > 0 && rung.Fps == null && (gpu || hevc)
            ? rung with { MaxKbps = CapFor(rung.MaxKbps, await EncoderFpsAsync(source, chain, ct), sourceFps ?? await ProbeFpsAsync(source, ct)) }
            : rung;
        var encodeArgs = gpu ? GpuArgs(plan, capped, crf) : CpuArgs(plan, capped, crf, fps);
        encodeArgs.AddRange(TimeArgs(rung));
        const double encodeShare = 0.5;
        var total = spans.Sum(s => s.End - s.Start);
        // A kept whole-file encode works next to its target, where a later session finds it and goes on.
        var temp = scope == ProbeScope.Full && keepEncodeAs != null ? Path.ChangeExtension(keepEncodeAs, QualityStore.WorkExtension)
            : Path.Combine(Path.GetTempPath(), "dousha-quality", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        const string ext = "mkv";
        try
        {
            if (scope == ProbeScope.Full)
            {
                var key = new QualityKey(sha256, QualityId(plan, rung), crf, encoder);
                Task<ProbeFrame[]> Encode() => RunFullAsync(source, plan, rung, encodeArgs, hevc ? TenBit : EightBit, temp, key,
                    duration, live ?? new LiveProbe(), onProgress, ct);
                ProbeFrame[] all;
                try
                {
                    all = await Encode();
                }
                catch (CannotContinueException e)
                {
                    Log.Warning("Quality", $"{e.Message}，从头开始：{Path.GetFileName(source)}");
                    Directory.Delete(temp, recursive: true);
                    all = await Encode();
                }
                if (keepEncodeAs != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(keepEncodeAs)!);
                    File.Move(Path.Combine(temp, FullFile), keepEncodeAs + ".tmp", overwrite: true);
                    File.Move(keepEncodeAs + ".tmp", keepEncodeAs, overwrite: true);
                }
                onProgress(1, "完成");
                return new QualityRecord
                {
                    Key = key,
                    Scope = scope,
                    SourceDuration = duration,
                    MaxKbps = rung.MaxKbps,
                    Spans = spans,
                    Frames = all,
                    Created = DateTimeOffset.UtcNow,
                };
            }
            var sizes = new List<(double Time, int Size)>[spans.Count];
            var done = 0.0;
            for (var k = 0; k < spans.Count; k++)
            {
                var (start, end) = spans[k];
                var length = end - start;
                var baseDone = done;
                var label = $"编码 {k + 1}/{spans.Count}";
                onProgress(encodeShare * baseDone / total, label);
                var args = Head();
                AddRange(args, (start, length));
                args.AddRange(["-i", source, "-filter_complex", $"[0:V:0]{chain}[e]", "-map", "[e]", "-an", "-sn", "-dn",
                    "-map_metadata", "-1", "-map_chapters", "-1"]);
                args.AddRange(encodeArgs);
                args.Add($"s{k}.{ext}");
                await RunFfmpegAsync(args, temp, secs => onProgress(encodeShare * (baseDone + Math.Min(secs, length)) / total, label), ct);
                sizes[k] = (await ReadSizesAsync(Path.Combine(temp, $"s{k}.{ext}"), ct)).Select(p => (p.Time + start, p.Size)).ToList();
                done += length;
            }
            onProgress(encodeShare, "计算 VMAF");

            var frames = new List<ProbeFrame>();
            done = 0;
            var vmafFormat = hevc ? TenBit : EightBit;
            for (var k = 0; k < spans.Count; k++)
            {
                var (start, end) = spans[k];
                var length = end - start;
                var baseDone = done;
                var encoded = $"s{k}.{ext}";
                var log = $"v{k}.json";
                void VmafProgress(double secs) =>
                    onProgress(encodeShare + (1 - encodeShare) * (baseDone + Math.Min(secs, length)) / total, $"VMAF {k + 1}/{spans.Count}");
                float[]? scores = null;
                try
                {
                    Task<float[]> Measure() => GpuVmafAsync(source, Path.Combine(temp, encoded), plan, chain, vmafFormat,
                        (start, length), log, temp, sizes[k].Count, VmafProgress, ct, converted: rung.Fps != null);
                    // An NVENC probe already holds the GPU slot.
                    scores = gpu ? await Measure()
                        : await EditService.RunOnGpuAsync(Measure, () => VmafProgress(0), ct);
                }
                catch (InvalidOperationException e)
                {
                    Log.Warning("Quality", $"VMAF 未能计算：{e.Message}");
                }
                for (var i = 0; i < sizes[k].Count; i++)
                {
                    var (time, size) = sizes[k][i];
                    frames.Add(new ProbeFrame(time, size, scores != null && i < scores.Length ? scores[i] : float.NaN));
                }
                done += length;
            }
            onProgress(1, "完成");
            return new QualityRecord
            {
                Key = new QualityKey(sha256, QualityId(plan, rung), crf, encoder),
                Scope = scope,
                SourceDuration = duration,
                MaxKbps = rung.MaxKbps,
                Spans = spans,
                Frames = frames.OrderBy(f => f.Time).ToArray(),
                Created = DateTimeOffset.UtcNow,
            };
        }
        finally
        {
            try
            {
                if (!PendingEncodes.SystemStopping)
                    Directory.Delete(temp, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- whole file: compared segment by segment while it is being encoded ----

    private const string FullFile = "full.mp4";
    /// <summary>Segments compared at once when comparing falls behind (starting the tool takes longer than one segment).</summary>
    private const int MaxBatch = 6;

    private static string PartFile(int index) => EncodeWork.PartFile(index);

    /// <summary>
    /// One encoder run writes the whole file and, through the tee muxer, every closed segment as a file of its own. Finished
    /// segments are read and compared with the same frames of the source at once; <paramref name="live"/> follows. What a crash
    /// or restart left in <paramref name="temp"/> is taken up: the encoder goes on behind the last closed segment.
    /// </summary>
    private static async Task<ProbeFrame[]> RunFullAsync(string source, TranscodePlan plan, VideoRung rung, List<string> encodeArgs,
        string format, string temp, QualityKey key, double duration, LiveProbe live, Action<double, string> onProgress,
        CancellationToken ct)
    {
        // An NVENC probe already holds the GPU slot.
        var gpu = key.Encoder == ProbeEncoder.Gpu;
        var chain = FilterChain(plan, rung, key.Encoder);
        var first = await FirstFrameTimeAsync(source, ct);
        // Converted frames lie on whole multiples of 1/fps of the source's clock: they are told apart by that number.
        if (rung.Fps is { } converted)
            first = NumberOf(first, converted) / converted;
        var measures = HasVmafTool();
        if (!measures)
            Log.Warning("Quality", $"VMAF 未能计算：没有 {VmafTool}");
        // MP4 keeps the encoder's time base for the later lossless fMP4 remux; the frame timing is what the MP4 muxer alone gets.
        using var work = EncodeWork.Open(temp, string.Join(' ', ["1", .. encodeArgs, chain, plan.SegmentSeconds.ToString(Inv)]));
        var parts = work.Parts;
        var compared = work.Compared;
        // A segment that was not compared and is gone: the whole file is compared at the end instead.
        if (Enumerable.Range(compared, parts.Count - compared).Any(i => !File.Exists(Path.Combine(temp, PartFile(i)))))
            measures = false;
        var resumed = parts.Count;
        if (resumed > 0)
            Log.Info("Quality", $"从 {BitrateMath.FormatTime(work.Frames[^1].Time)} 继续整片转码 {Path.GetFileName(source)}");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        live.Start(key, rung.MaxKbps, duration, measures, work.Frames, compared > 0 ? parts[compared - 1].Start + parts[compared - 1].Count : 0);
        var encode = Task.CompletedTask;
        if (work.Total == null)
        {
            var from = 0.0;
            var args = Head();
            if (resumed > 0)
            {
                // Halfway to the next frame. -copyts keeps the source's clock, so all runs share one time line.
                var (before, last) = (work.Frames[^2].Time, work.Frames[^1].Time);
                from = last + (last - before) / 2;
                var seek = from;
                if (rung.Fps is { } fps)
                {
                    var next = NumberOf(last, fps) + 1;
                    from = next / fps;
                    seek = Math.Max(0, from - LeadIn);
                    chain = FilterChain(plan, rung, key.Encoder, (next, null));
                }
                args.AddRange([.. SourceClock, "-ss", seek.ToString("0.######", Inv)]);
                encodeArgs = ContinueKeyframes(encodeArgs, plan, 2 * last - before - work.Frames[0].Time, last - before);
            }
            args.AddRange(["-i", source, "-filter_complex", $"[0:V:0]{chain}[e]", "-map", "[e]", "-an", "-sn", "-dn",
                "-map_metadata", "-1", "-map_chapters", "-1"]);
            args.AddRange(WithGlobalHeader(encodeArgs));
            work.BeginRun();
            args.AddRange(["-fps_mode", "vfr", "-f", "tee",
                $"[f=mp4:movflags=frag_keyframe+delay_moov+default_base_moof]{work.RunFile}"
                + $"|[f=segment:segment_time={Math.Max(1, plan.SegmentSeconds).ToString(Inv)}:segment_format=mp4"
                + $":segment_start_number={resumed.ToString(Inv)}]p%05d.mp4"]);
            encode = RunFfmpegAsync(args, temp, secs => live.Encoded(from + secs), stop.Token);
        }
        Task<float[]?>? measure = null;
        var modes = new List<VmafSource>();
        var batchEnd = 0;
        var shift = 0.0;
        try
        {
            while (true)
            {
                // Read before looking for files: after the end every file is complete, before it the newest is still written.
                var ended = encode.IsCompleted;
                if (ended)
                {
                    await encode;
                    if (work.Total == null)
                    {
                        var count = parts.Count;
                        while (File.Exists(Path.Combine(temp, PartFile(count))))
                            count++;
                        work.End(count);
                    }
                }
                while (File.Exists(Path.Combine(temp, PartFile(parts.Count + (ended ? 0 : 1)))))
                {
                    var sizes = await ReadSizesAsync(Path.Combine(temp, PartFile(parts.Count)), stop.Token);
                    // The segments start later than the source by the encoder's reordering delay.
                    if (parts.Count == 0 && sizes.Count > 0)
                        shift = sizes[0].Time - first;
                    if (resumed > 0 && parts.Count == resumed && sizes.Count > 0)
                        CheckGap(work.Frames, sizes[0].Time, rung.Fps != null);
                    var frames = sizes.Select(p => new ProbeFrame(p.Time - shift, p.Size, float.NaN)).ToList();
                    live.Add(frames);
                    work.AddPart(frames);
                }
                if (measure is { IsCompleted: true })
                {
                    if (await measure is { } scores)
                    {
                        live.SetVmaf(parts[compared].Start, scores);
                        work.SetScores(batchEnd, scores);
                    }
                    else
                    {
                        measures = false;
                        live.NotMeasured();
                    }
                    for (; compared < batchEnd; compared++)
                        TryDelete(Path.Combine(temp, PartFile(compared)));
                    measure = null;
                }
                if (measures && measure == null && compared < parts.Count)
                {
                    batchEnd = Math.Min(parts.Count, compared + MaxBatch);
                    measure = CompareAsync(compared, batchEnd);
                }
                onProgress(live.Progress, Describe(live.Take(withRecord: false)));
                if (ended && measure == null)
                    break;
                var pause = Task.Delay(250, stop.Token);
                await (measure != null ? Task.WhenAny(measure, pause) : pause);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await stop.CancelAsync();
            foreach (var task in new[] { encode, measure ?? Task.CompletedTask })
            {
                try { await task; }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            }
        }

        onProgress(live.Progress, "合并整片");
        // -copyts: a picture that starts later than the sound stays that late.
        var joined = await work.JoinAsync(ct);
        // Read here: the copy may start up to the reordering delay earlier.
        var begun = await FirstFrameTimeAsync(Path.Combine(temp, joined), ct, absolute: true);
        await RunFfmpegAsync([.. Head(), "-copyts", "-i", joined, "-map", "0:v:0", "-c", "copy", FullFile], temp, _ => { }, ct);
        var file = await ReadSizesAsync(Path.Combine(temp, FullFile), ct);
        if (resumed > 0 && file.Count != work.Frames.Count)
            throw new CannotContinueException($"续转后的帧数不符（{file.Count}/{work.Frames.Count}）");
        var vmaf = live.Scores();
        // The scores hold only when the frames really were paired: same number, and the encode starts where the source does.
        var paired = file.Count > 1 && vmaf.Length == file.Count && Math.Abs(begun - first) < (file[1].Time - file[0].Time) / 2;
        if ((!measures || !paired) && HasVmafTool())
        {
            Log.Warning("Quality", "分段 VMAF 不可用，改为整片计算");
            try
            {
                Task<float[]> Whole() => GpuVmafAsync(source, Path.Combine(temp, FullFile), plan, FilterChain(plan, rung, key.Encoder), format, null, "full.json", temp,
                    file.Count, secs => onProgress(0.5 + 0.5 * Math.Min(1, secs / duration), "计算 VMAF"), ct, converted: rung.Fps != null);
                vmaf = gpu ? await Whole() : await EditService.RunOnGpuAsync(Whole, () => onProgress(0.5, "等待其他 GPU 任务"), ct);
            }
            catch (InvalidOperationException e)
            {
                Log.Warning("Quality", $"VMAF 未能计算：{e.Message}");
                vmaf = [];
            }
        }
        return file.Select((p, i) => new ProbeFrame(p.Time, p.Size, vmaf.Length == file.Count ? vmaf[i] : float.NaN)).ToArray();

        // Null when it cannot be measured.
        async Task<float[]?> CompareAsync(int from, int to)
        {
            var begin = parts[from].Start;
            var count = parts.Skip(from).Take(to - from).Sum(p => p.Count);
            if (count < 2)
                return count == 1 ? [float.NaN] : null;
            var last = begin + count - 1;
            // Cut halfway between two frames, so rounded times cannot shift the pairing by one.
            var start = begin == 0 ? 0 : (live.TimeOf(begin - 1) + live.TimeOf(begin)) / 2;
            var after = live.Count > last + 1 ? live.TimeOf(last + 1) : 2 * live.TimeOf(last) - live.TimeOf(last - 1);
            // ffmpeg counts the length from the first frame it keeps, not from the start asked for.
            var length = (live.TimeOf(last) + after) / 2 - live.TimeOf(begin);
            var reference = chain;
            if (rung.Fps is { } fps)
            {
                // The source frame a converted frame shows may lie before it, and the one that ends it behind it.
                var (a, b) = (NumberOf(live.TimeOf(begin), fps), NumberOf(live.TimeOf(begin), fps) + count);
                reference = FilterChain(plan, rung, key.Encoder, (a, b));
                start = Math.Max(0, a / fps - LeadIn);
                length = b / fps + LeadIn - start;
            }
            var name = $"c{from.ToString(Inv)}";
            await File.WriteAllLinesAsync(Path.Combine(temp, name + ".txt"),
                Enumerable.Range(from, to - from).Select(i => $"file '{PartFile(i)}'"), stop.Token);
            try
            {
                Task<float[]> Measure() => GpuVmafAsync(source, Path.Combine(temp, PartFile(from)), plan, reference, format,
                    (start, length), name + ".json", temp, count, _ => { }, stop.Token, name + ".txt", modes, converted: rung.Fps != null);
                var scores = gpu ? await Measure() : await EditService.RunOnGpuAsync(Measure, () => { }, stop.Token);
                // VMAF's motion needs the frame before: the first one of a batch has none and would score too low.
                if (from > 0)
                    scores[0] = scores[1];
                return scores;
            }
            catch (InvalidOperationException e)
            {
                Log.Warning("Quality", $"分段 VMAF 未能计算：{e.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// The keyframes of a run that goes on <paramref name="offset"/> seconds behind the first frame: where one run would have them.
    /// ffmpeg counts t from the run's own first frame, which is a keyframe anyway.
    /// </summary>
    internal static List<string> ContinueKeyframes(List<string> encodeArgs, TranscodePlan plan, double offset, double frame)
    {
        var seconds = Math.Max(1, plan.SegmentSeconds);
        var next = (long)Math.Floor((offset + frame / 2) / seconds) + 1;
        var args = encodeArgs.ToList();
        args[args.IndexOf("-force_key_frames") + 1] = string.Create(Inv, $"expr:gte(t+{offset:0.######},(n_forced+{next})*{seconds})");
        return args;
    }

    /// <summary>Seconds read before (and after) a part of a converted source; a picture that stands still longer makes the part fail.</summary>
    private const double LeadIn = 5;

    /// <summary>Times as in the whole file, also behind a seek.</summary>
    private static readonly string[] SourceClock = ["-copyts", "-start_at_zero"];

    internal static long NumberOf(double time, double fps) => (long)Math.Round(time * fps, MidpointRounding.AwayFromZero);

    /// <summary>Guards against a source that cannot be read on from where the encode stopped: no film with a hole.</summary>
    /// <param name="constant">Converted to a constant frame rate: exactly the next frame must follow.</param>
    private static void CheckGap(List<ProbeFrame> done, double next, bool constant)
    {
        var (before, last) = (done[^2].Time, done[^1].Time);
        if (next <= last || next - last > (constant ? 1.5 * (last - before) : Math.Max(1, 5 * (last - before))))
            throw new CannotContinueException($"无法从 {BitrateMath.FormatTime(last)} 继续");
    }

    /// <summary>"18:08 / 40:20 · 9.2x · 剩余 2:24".</summary>
    internal static string Describe(ProbeSnapshot? s)
    {
        if (s == null)
            return "";
        var text = $"{BitrateMath.FormatTime(s.Encoded)} / {BitrateMath.FormatTime(s.Duration)}";
        if (s.Speed > 0)
            text += string.Create(Inv, $" · {s.Speed:0.0}x");
        return s.Remaining is { } left ? text + $" · 剩余 {BitrateMath.FormatTime(left.TotalSeconds)}" : text;
    }

    /// <summary>The tee muxer does not ask the encoder for it as the MP4 muxer does.</summary>
    private static List<string> WithGlobalHeader(List<string> encodeArgs)
    {
        var args = encodeArgs.ToList();
        var flags = args.IndexOf("-flags");
        if (flags >= 0)
            args[flags + 1] += "+global_header";
        else
            args.AddRange(["-flags", "+global_header"]);
        return args;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool HasVmafTool()
    {
        try { return Ffprobe.LocateTool(VmafTool).Length > 0; }
        catch (FileNotFoundException) { return false; }
    }

    /// <summary>When the first video frame shows, on the clock ffmpeg gives its output (the file's start is 0).</summary>
    /// <param name="absolute">As written in the file, without taking its start as 0.</param>
    internal static async Task<double> FirstFrameTimeAsync(string source, CancellationToken ct, bool absolute = false)
    {
        var begin = 0.0;
        var first = double.NaN;
        var missing = false;
        await Read("packet=pts_time");
        // VC-1 in WMV only has decoding times: the decoder knows when the frames show.
        if (missing)
        {
            first = double.NaN;
            await Read("frame=best_effort_timestamp_time");
        }
        return double.IsNaN(first) ? 0 : absolute ? first : Math.Max(0, first - begin);

        Task Read(string entry) => RunToolAsync("ffprobe.exe", ["-v", "error", "-select_streams", "V:0", "-read_intervals", "%+#16",
            "-show_entries", entry + ":format=start_time", "-of", "default=nw=1", source], null, line =>
        {
            var at = line.IndexOf('=');
            if (at < 0)
                return;
            var start = line.StartsWith("start_time", StringComparison.Ordinal);
            if (!double.TryParse(line.AsSpan(at + 1), NumberStyles.Float, Inv, out var value))
                missing |= !start;
            else if (start)
                begin = value;
            else if (!(value >= first))
                first = value;
        }, ct);
    }

    private static List<string> Head() => ["-hide_banner", "-nostdin", "-y", "-v", "error", "-nostats", "-progress", "pipe:1"];

    private static void AddRange(List<string> args, (double Start, double Length)? range)
    {
        if (range is { } r)
            args.AddRange(["-ss", r.Start.ToString("0.###", Inv), "-t", r.Length.ToString("0.###", Inv)]);
    }

    // ---- VMAF ----

    /// <summary>Second ffmpeg with libvmaf_cuda (no zscale, no encoders). Without it there is no VMAF: it never runs on the CPU.</summary>
    private const string VmafTool = "ffmpeg-vmaf.exe";

    /// <summary>How the source's frames reach the GPU, fastest first.</summary>
    internal enum VmafSource
    {
        /// <summary>Decoded on the GPU and compared as they are.</summary>
        Direct,
        /// <summary>Decoded on the GPU, filtered on the CPU (same lanczos as the encode).</summary>
        Filtered,
        /// <summary>Decoded and filtered by the normal ffmpeg (tonemapping needs its zscale), piped in as raw video.</summary>
        Piped,
    }

    internal static List<string> GpuVmafArgs(string source, string encoded, string chain, string format,
        (double Start, double Length)? range, string log, VmafSource mode, string? list = null, bool converted = false)
    {
        string[] decode = ["-hwaccel", "cuda", "-hwaccel_device", "cu"];
        string[] keep = ["-hwaccel_output_format", "cuda"];
        var planar = $"scale_cuda=format={format},{FrameClock}";
        List<string> args = ["-init_hw_device", "cuda=cu", "-filter_hw_device", "cu"];
        if (mode == VmafSource.Piped)
            args.AddRange(["-f", "nut", "-i", "pipe:0"]);
        else
        {
            args.AddRange(decode);
            if (mode == VmafSource.Direct)
                args.AddRange(keep);
            if (converted && list != null)
                args.AddRange(SourceClock);
            AddRange(args, range);
            args.AddRange(["-i", source]);
        }
        var reference = mode switch
        {
            VmafSource.Direct => planar,
            VmafSource.Filtered => $"{chain},format={format},{FrameClock},hwupload_cuda",
            _ => $"{FrameClock},hwupload_cuda",
        };
        string[] input = list != null ? ["-f", "concat", "-safe", "0", "-i", list] : ["-i", encoded];
        args.AddRange([.. decode, .. keep, .. input, "-filter_complex",
            $"[0:V:0]{reference}[r];[1:v]{planar}[d];[d][r]libvmaf_cuda=log_fmt=json:log_path={log}", "-an", "-sn", "-f", "null", "-"]);
        return args;
    }

    /// <summary>The normal ffmpeg's side of <see cref="VmafSource.Piped"/>.</summary>
    internal static List<string> PipeArgs(string source, string chain, string format, (double Start, double Length)? range,
        bool sourceClock = false)
    {
        List<string> args = ["-hide_banner", "-nostdin", "-v", "error"];
        if (sourceClock)
            args.AddRange(SourceClock);
        AddRange(args, range);
        args.AddRange(["-i", source, "-filter_complex", $"[0:V:0]{chain},format={format}[r]", "-map", "[r]",
            "-c:v", "rawvideo", "-f", "nut", "pipe:1"]);
        return args;
    }

    /// <summary>Pairs frames by number. The same color tags on both sides (pixels untouched): libvmaf_cuda refuses to link inputs
    /// whose tags differ, and piped video has none.</summary>
    private const string FrameClock = "settb=1/25,setpts=N,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709";

    /// <summary>Whether the filter chain would leave the source's pixels as they are (8 to 10 bit is exact, 10 to 8 is not).</summary>
    internal static bool SourceNeedsNoFilter(TranscodePlan plan, string format, (int Width, int Height, string Format) source,
        (int Width, int Height, string Format) encoded) =>
        !plan.Deinterlace && !plan.TonemapHdr && source.Width > 0 && source.Width == encoded.Width && source.Height == encoded.Height
        && (source.Format == EightBit || source.Format == format);

    /// <summary>
    /// Per-frame VMAF on the GPU of <paramref name="encoded"/> against the source (or its <paramref name="range"/>) filtered by
    /// <paramref name="chain"/>. Throws <see cref="InvalidOperationException"/> when it cannot be measured. The caller holds the GPU slot.
    /// </summary>
    /// <param name="list">A concat list to read instead of <paramref name="encoded"/>, its first file.</param>
    /// <param name="known">Remembers the mode that worked, for the next part of the same file.</param>
    /// <param name="converted">The chain changes the frame rate; with a <paramref name="list"/> it counts on the source's own times.</param>
    internal static async Task<float[]> GpuVmafAsync(string source, string encoded, TranscodePlan plan, string chain, string format,
        (double Start, double Length)? range, string log, string workDir, int frames, Action<double> onSeconds, CancellationToken ct,
        string? list = null, List<VmafSource>? known = null, bool converted = false)
    {
        if (!HasVmafTool())
            throw new InvalidOperationException($"没有 {VmafTool}");
        var modes = known?.ToList() ?? [];
        if (modes.Count == 0)
        {
            if (!converted && SourceNeedsNoFilter(plan, format, await ProbePictureAsync(source, ct), await ProbePictureAsync(encoded, ct)))
                modes.Add(VmafSource.Direct);
            if (!plan.TonemapHdr)
                modes.Add(VmafSource.Filtered);
            modes.Add(VmafSource.Piped);
        }

        var problem = "";
        foreach (var mode in modes)
        {
            try
            {
                // A log left by the previous attempt must not be read as this one's.
                File.Delete(Path.Combine(workDir, log));
                List<string> args = [.. Head(), .. GpuVmafArgs(source, encoded, chain, format, range, log, mode, list, converted)];
                await RunFfmpegAsync(args, workDir, onSeconds, ct, VmafTool,
                    mode == VmafSource.Piped ? PipeArgs(source, chain, format, range, converted && list != null) : null);
                var scores = ReadFrameVmaf(Path.Combine(workDir, log));
                if (scores != null && scores.Length == frames)
                {
                    if (known is { Count: 0 })
                        known.Add(mode);
                    return scores;
                }
                problem = $"帧数不符：{scores?.Length ?? 0}/{frames}";
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                problem = e.Message;
            }
            Log.Warning("Quality", $"GPU VMAF ({mode}) 未能计算：{problem}");
        }
        throw new InvalidOperationException(problem);
    }

    private static async Task<(int Width, int Height, string Format)> ProbePictureAsync(string path, CancellationToken ct)
    {
        (int, int, string) picture = (0, 0, "");
        await RunToolAsync("ffprobe.exe", ["-v", "error", "-select_streams", "V:0", "-show_entries", "stream=width,height,pix_fmt",
            "-of", "csv=p=0", path], null, line =>
        {
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 3 && int.TryParse(parts[0], NumberStyles.Integer, Inv, out var w)
                && int.TryParse(parts[1], NumberStyles.Integer, Inv, out var h))
                picture = (w, h, parts[2]);
        }, ct);
        return picture;
    }

    // ---- Worker argument port (DoushaMedia.Shared/Tools/delogo/encode.py) ----

    /// <summary>encode.py filter_chain, with the frame rate converted if wanted; GPU HEVC takes p010le.</summary>
    /// <param name="part">Only these converted frames, by their number on the source's clock.</param>
    internal static string FilterChain(TranscodePlan plan, VideoRung rung, ProbeEncoder encoder, (long From, long? To)? part = null)
    {
        var parts = new List<string>();
        if (plan.Deinterlace)
            parts.Add(Deinterlace);
        if (rung.Fps is { } fps)
        {
            parts.Add(string.Create(Inv, $"fps={fps:0.###}"));
            if (part is { } p)
                parts.Add(string.Create(Inv, $"trim=start_pts={p.From}") + (p.To is { } to ? string.Create(Inv, $":end_pts={to}") : ""));
        }
        if (plan.TonemapHdr)
            parts.Add(Tonemap);
        var w = rung.Width > 0 ? rung.Width.ToString(Inv) : "-2";
        var h = rung.Height > 0 ? rung.Height.ToString(Inv) : "-2";
        var pix = rung.Codec == "h264" ? EightBit : encoder == ProbeEncoder.Gpu ? "p010le" : TenBit;
        parts.Add($"scale=w={w}:h={h}:flags=lanczos,setsar=1,format={pix}");
        return string.Join(",", parts);
    }

    internal static string CrfText(double crf) => crf.ToString("0.##", Inv);

    /// <summary>
    /// The source's own clock for the encoder. Otherwise it counts in frames of the rate the source begins with, and frames that
    /// come faster later are dropped. Converted frames count in their own rate already.
    /// </summary>
    internal static string[] TimeArgs(VideoRung rung) => rung.Fps == null ? ["-enc_time_base", "demux"] : [];

    /// <summary>
    /// The cap to give an encoder that shares it out per frame at the rate ffmpeg tells it. That is the one a file begins with: with
    /// more frames per second later on, the bit rate would exceed the cap by as much. ffmpeg cannot be told another one without
    /// dropping or repeating frames.
    /// </summary>
    internal static int CapFor(int maxKbps, double? told, double real) =>
        told is > 0 and var t && real > 0 && Math.Abs(t / real - 1) > 0.01 ? Math.Max(1, (int)Math.Round(maxKbps * t / real)) : maxKbps;

    /// <summary>The frame rate ffmpeg gives the encoder behind <paramref name="chain"/>; null when it does not say.</summary>
    private static async Task<double?> EncoderFpsAsync(string source, string chain, CancellationToken ct)
    {
        var (_, log) = await RunToolAsync("ffmpeg.exe", ["-hide_banner", "-nostdin", "-nostats", "-i", source, "-filter_complex", $"[0:V:0]{chain}[e]",
            "-map", "[e]", "-frames:v", "1", "-enc_time_base", "demux", "-fps_mode", "vfr", "-f", "null", "-"], null, _ => { }, ct);
        return OutputFps(log);
    }

    internal static double? OutputFps(string log)
    {
        var output = log.IndexOf("Output #0", StringComparison.Ordinal);
        return output >= 0 && System.Text.RegularExpressions.Regex.Match(log[output..], @"Video:.*?, ([\d.]+) fps") is { Success: true } m
               && double.TryParse(m.Groups[1].Value, NumberStyles.Float, Inv, out var fps) ? fps : null;
    }

    private static List<string> KeyframeArgs(TranscodePlan plan) =>
        ["-force_key_frames", $"expr:gte(t,n_forced*{Math.Max(1, plan.SegmentSeconds).ToString(Inv)})", "-g", "99999", "-forced-idr", "1"];

    /// <summary>encode.py encoder_args.</summary>
    internal static List<string> CpuArgs(TranscodePlan plan, VideoRung rung, double crf, double fps)
    {
        var args = KeyframeArgs(plan);
        var maxKbps = Math.Max(0, rung.MaxKbps);
        if (rung.Codec != "h264")
        {
            var x265 = "open-gop=0:log-level=error";
            if (maxKbps > 0)
                x265 += $":vbv-maxrate={maxKbps.ToString(Inv)}:vbv-bufsize={(maxKbps * 2).ToString(Inv)}";
            args.AddRange(["-c:v", "libx265", "-preset", plan.Preset, "-crf", CrfText(crf), "-flags", "+cgop",
                "-x265-params", x265, "-profile:v", "main10", "-pix_fmt", TenBit, "-tag:v", "hvc1"]);
            return args;
        }
        int? cap = maxKbps > 0 ? maxKbps : null;
        var level = AvcLevelFor(rung.Width, rung.Height, fps > 0 ? fps : 30, cap);
        var refs = AvcRefs(plan.Preset, level, rung.Width, rung.Height);
        var rate = cap is { } c ? Math.Min(c, level.MaxKbps) : level.MaxKbps;
        var buf = cap is { } c2 ? Math.Min(c2 * 2, level.MaxCpbKbits) : level.MaxCpbKbits;
        var x264 = $"level={(level.Idc / 10).ToString(Inv)}.{(level.Idc % 10).ToString(Inv)}:ref={refs.ToString(Inv)}:vbv-maxrate={rate.ToString(Inv)}:vbv-bufsize={buf.ToString(Inv)}";
        args.AddRange(["-c:v", "libx264", "-preset", plan.Preset, "-crf", CrfText(crf), "-flags", "+cgop",
            "-x264-params", x264, "-profile:v", "high", "-pix_fmt", EightBit, "-tag:v", "avc1"]);
        return args;
    }

    /// <summary>
    /// NVENC; the CRF number is used as -cq. With uhq the preset hardly changes the speed. uhq (HEVC only) brings its own B-frames, references and
    /// temporal filter, so those are not set.
    /// </summary>
    internal static List<string> GpuArgs(TranscodePlan plan, VideoRung rung, double crf)
    {
        var hevc = rung.Codec != "h264";
        var args = KeyframeArgs(plan);
        args.AddRange(["-c:v", hevc ? "hevc_nvenc" : "h264_nvenc", "-preset", "p7", "-tune", hevc ? "uhq" : "hq",
            "-multipass", "fullres", "-rc-lookahead", "32", "-spatial_aq", "1", "-temporal_aq", "1", "-rc", "vbr",
            "-cq", CrfText(crf), "-b:v", "0", "-profile:v", hevc ? "main10" : "high"]);
        if (rung.MaxKbps > 0)
            args.AddRange(["-maxrate", $"{rung.MaxKbps.ToString(Inv)}k", "-bufsize", $"{(rung.MaxKbps * 2).ToString(Inv)}k"]);
        return args;
    }

    /// <summary>encode.py avc_level. Unknown (0) dimensions count as one macroblock.</summary>
    internal static AvcLevel AvcLevelFor(int width, int height, double fps, int? maxKbps)
    {
        var wm = Math.Max(1, (width + 15) / 16);
        var hm = Math.Max(1, (height + 15) / 16);
        var mbs = wm * hm;
        foreach (var lv in AvcLevels)
        {
            if (mbs <= lv.MaxFrameMbs && wm * wm <= 8 * lv.MaxFrameMbs && hm * hm <= 8 * lv.MaxFrameMbs
                && mbs * fps <= lv.MaxMbps + 1e-6 && (maxKbps ?? 0) <= lv.MaxKbps)
                return lv;
        }
        throw new InvalidOperationException($"H.264 没有能容纳 {width}x{height}@{fps:0.##} 的级别");
    }

    /// <summary>encode.py avc_refs.</summary>
    internal static int AvcRefs(string preset, AvcLevel level, int width, int height)
    {
        var byPreset = preset switch
        {
            "ultrafast" or "superfast" or "veryfast" => 1,
            "faster" or "fast" => 2,
            "slow" => 5,
            "slower" => 8,
            "veryslow" or "placebo" => 16,
            _ => 3,
        };
        var frameMbs = Math.Max(1, (width + 15) / 16) * Math.Max(1, (height + 15) / 16);
        return Math.Max(1, Math.Min(16, Math.Min(byPreset, level.MaxDpbMbs / frameMbs)));
    }

    // ---- ffmpeg / ffprobe ----

    /// <summary>Per-frame VMAF of a libvmaf JSON log in frame order; null when unreadable.</summary>
    internal static float[]? ReadFrameVmaf(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("frames", out var list))
                return null;
            var scores = new float[list.GetArrayLength()];
            var i = 0;
            foreach (var frame in list.EnumerateArray())
            {
                scores[i++] = frame.TryGetProperty("metrics", out var m) && m.TryGetProperty("vmaf", out var v)
                    && v.TryGetDouble(out var d) ? (float)d : float.NaN;
            }
            return scores;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Packet pts (seconds, output timeline) and size of the first video stream, in presentation order.</summary>
    private static async Task<List<(double Time, int Size)>> ReadSizesAsync(string path, CancellationToken ct)
    {
        var list = new List<(double Time, int Size)>();
        var (exit, error) = await RunToolAsync("ffprobe.exe",
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,size", "-of", "csv=p=0", path], null,
            line =>
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 && double.TryParse(parts[0], NumberStyles.Float, Inv, out var t)
                    && int.TryParse(parts[1], NumberStyles.Integer, Inv, out var size))
                    list.Add((t, size));
            }, ct);
        if (exit != 0)
            throw new InvalidOperationException($"ffprobe 失败：{Tail(error)}");
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    private static async Task<double> ProbeFpsAsync(string source, CancellationToken ct)
    {
        var fps = 0.0;
        try
        {
            await RunToolAsync("ffprobe.exe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=avg_frame_rate",
                "-of", "csv=p=0", source], null, line =>
            {
                var parts = line.Trim().Trim(',').Split('/');
                if (fps <= 0 && parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, Inv, out var n)
                    && double.TryParse(parts[1], NumberStyles.Float, Inv, out var d) && d > 0)
                    fps = n / d;
            }, ct);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Log.Warning("Quality", $"帧率未能读取：{e.Message}");
        }
        return fps > 0 ? fps : 30;
    }

    private static async Task RunFfmpegAsync(List<string> args, string workDir, Action<double> onSeconds, CancellationToken ct,
        string tool = "ffmpeg.exe", IReadOnlyList<string>? feeder = null)
    {
        var (exit, error) = await RunToolAsync(tool, args, workDir, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us >= 0)
                onSeconds(us / 1e6);
        }, ct, feeder);
        if (exit != 0)
            throw new InvalidOperationException($"ffmpeg 失败：{Tail(error)}");
    }

    internal static string Tail(string text) =>
        string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(5));

    /// <summary>
    /// Runs a tool, feeding stdout lines to <paramref name="onLine"/>; cancelling kills the whole process tree.
    /// <paramref name="feeder"/>: arguments of a normal ffmpeg whose stdout becomes the tool's stdin.
    /// </summary>
    internal static async Task<(int Exit, string Error)> RunToolAsync(string exe, IEnumerable<string> args, string? workDir,
        Action<string> onLine, CancellationToken ct, IReadOnlyList<string>? feeder = null)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool(exe))
        {
            RedirectStandardInput = feeder != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // The tools write UTF-8; read as the system's code page, a Chinese title can swallow the quote after it.
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir ?? "",
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException($"{exe} 未能启动");
        using var registration = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var error = process.StandardError.ReadToEndAsync();
        var feeding = feeder != null ? FeedAsync(feeder, process.StandardInput.BaseStream, ct) : null;
        while (await process.StandardOutput.ReadLineAsync() is { } line)
            onLine(line);
        await process.WaitForExitAsync();
        var fed = feeding != null ? await feeding : (0, "");
        ct.ThrowIfCancellationRequested();
        // The tool's own error comes first: a feeder usually only fails because the tool went away.
        return process.ExitCode == 0 ? fed.Item1 == 0 ? (0, await error) : fed : (process.ExitCode, await error);
    }

    /// <summary>Runs ffmpeg and copies its stdout into <paramref name="target"/>, closing it at the end.</summary>
    private static async Task<(int Exit, string Error)> FeedAsync(IReadOnlyList<string> args, Stream target, CancellationToken ct)
    {
        await using var _ = target;
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffmpeg.exe 未能启动");
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var broken = false;
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(target, 1 << 20, ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            broken = true;  // the reader is gone or the task was canceled
            try { process.Kill(entireProcessTree: true); }
            catch (Exception k) when (k is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        await process.WaitForExitAsync(CancellationToken.None);
        return (broken ? -1 : process.ExitCode, await error);
    }

    private static async Task<string> ListEncodersAsync()
    {
        try
        {
            var text = new System.Text.StringBuilder();
            var (exit, _) = await RunToolAsync("ffmpeg.exe", ["-hide_banner", "-encoders"], null, l => text.AppendLine(l), CancellationToken.None);
            return exit == 0 ? text.ToString() : "";
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>Whether ffmpeg lists the NVENC encoder (listing only; a missing GPU still fails at encode time).</summary>
    private static async Task<bool> HasNvencAsync(bool hevc, CancellationToken ct)
    {
        var list = await Encoders.Value.WaitAsync(ct);
        return list.Contains(hevc ? " hevc_nvenc " : " h264_nvenc ", StringComparison.Ordinal);
    }
}
