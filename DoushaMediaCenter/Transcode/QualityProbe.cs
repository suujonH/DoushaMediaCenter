using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Quality measurement of one (source, quality, CRF, encoder): encodes 10 s of samples (2 spans) or the whole file, reads
/// every frame's encoded size and measures every frame's VMAF against the same frames scaled but not encoded. The sample's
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

    public const int SampleSpans = 2;
    public const double SampleSeconds = 5;

    /// <summary>One row of the H.264 level table (DoushaMediaWorker AvcLevels.Table).</summary>
    internal readonly record struct AvcLevel(int Idc, int MaxMbps, int MaxFrameMbs, int MaxDpbMbs, int MaxKbps, int MaxCpbKbits);

    internal static readonly AvcLevel[] AvcLevels =
    [
        new(30, 40500, 1620, 8100, 12500, 12500), new(31, 108000, 3600, 18000, 17500, 17500),
        new(32, 216000, 5120, 20480, 25000, 25000), new(41, 245760, 8192, 32768, 62500, 78125),
        new(42, 522240, 8704, 34816, 62500, 78125), new(50, 589824, 22080, 110400, 168750, 168750),
        new(51, 983040, 36864, 184320, 300000, 300000), new(52, 2073600, 36864, 184320, 300000, 300000),
    ];

    /// <summary>Stable id of the quality: codec, size, cap, x26x preset, segment seconds, deinterlace, tonemap.</summary>
    public static string QualityId(TranscodePlan plan, VideoRung rung) =>
        string.Create(Inv, $"{rung.Codec}|{rung.Width}x{rung.Height}|{rung.MaxKbps}|{plan.Preset}|{plan.SegmentSeconds}|{(plan.Deinterlace ? 1 : 0)}|{(plan.TonemapHdr ? 1 : 0)}");

    /// <summary>Display, e.g. "1080p · H.265 · 上限 6,000 kbps".</summary>
    public static string QualityName(VideoRung rung)
    {
        var size = rung.Height > 0 ? $"{rung.Height}p" : rung.Width > 0 ? $"宽 {rung.Width}" : "原尺寸";
        var codec = rung.Codec switch { "h265" => "H.265", "h264" => "H.264", var c => c.ToUpperInvariant() };
        var cap = rung.MaxKbps > 0 ? $"上限 {rung.MaxKbps.ToString("N0", Inv)} kbps" : "不限码率";
        return $"{size} · {codec} · {cap}";
    }

    /// <summary>
    /// Encodes (CPU: Worker args; GPU: NVENC), reads per-frame sizes (ffprobe on the output), measures per-frame VMAF.
    /// </summary>
    public static async Task<QualityRecord> RunAsync(string sha256, string source, TranscodePlan plan, VideoRung rung, double crf,
        ProbeEncoder encoder, ProbeScope scope, double duration, Action<double, string> onProgress, CancellationToken ct, string? keepEncodeAs = null)
    {
        if (duration <= 0)
            throw new InvalidOperationException("时长未知，无法测量");
        var spans = scope == ProbeScope.Full ? [(0.0, duration)] : EncodeSpans.Auto(duration, SampleSpans, SampleSeconds);
        if (spans.Count == 0)
            throw new InvalidOperationException("时长未知，无法测量");
        var gpu = encoder == ProbeEncoder.Gpu;
        var hevc = rung.Codec != "h264";
        if (gpu && !await HasNvencAsync(hevc, ct))
            throw new InvalidOperationException("没有可用的 NVENC");
        var fps = !gpu && !hevc ? await ProbeFpsAsync(source, ct) : 30;
        var encodeArgs = gpu ? GpuArgs(plan, rung, crf) : CpuArgs(plan, rung, crf, fps);
        var chain = FilterChain(plan, rung, encoder);
        var encodeShare = scope == ProbeScope.Full ? 0.6 : 0.5;
        var total = spans.Sum(s => s.End - s.Start);
        var temp = Path.Combine(Path.GetTempPath(), "dousha-quality", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var ext = scope == ProbeScope.Full ? "mp4" : "mkv";  // MP4 keeps the encoder's time base for the later lossless fMP4 remux
        try
        {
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
                AddRange(args, scope, start, length);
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
                var scores = scope == ProbeScope.Full && !plan.TonemapHdr
                    ? await GpuVmafAsync(source, Path.Combine(temp, encoded), plan, chain, vmafFormat, log, temp, sizes[k].Count, VmafProgress, ct)
                    : null;
                if (scores == null)
                {
                    try
                    {
                        var args = Head();
                        AddRange(args, scope, start, length);
                        args.AddRange(CpuVmafArgs(source, encoded, chain, vmafFormat, log));
                        await RunFfmpegAsync(args, temp, VmafProgress, ct);
                        scores = ReadFrameVmaf(Path.Combine(temp, log));
                    }
                    catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                    {
                        Log.Warning("Quality", $"VMAF 未能计算：{e.Message}");
                    }
                }
                for (var i = 0; i < sizes[k].Count; i++)
                {
                    var (time, size) = sizes[k][i];
                    frames.Add(new ProbeFrame(time, size, scores != null && i < scores.Length ? scores[i] : float.NaN));
                }
                done += length;
            }
            if (scope == ProbeScope.Full && keepEncodeAs != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(keepEncodeAs)!);
                File.Move(Path.Combine(temp, "s0.mp4"), keepEncodeAs + ".tmp", overwrite: true);
                File.Move(keepEncodeAs + ".tmp", keepEncodeAs, overwrite: true);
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
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static List<string> Head() => ["-hide_banner", "-nostdin", "-y", "-v", "error", "-nostats", "-progress", "pipe:1"];

    private static void AddRange(List<string> args, ProbeScope scope, double start, double length)
    {
        if (scope == ProbeScope.Sample)
            args.AddRange(["-ss", start.ToString("0.###", Inv), "-t", length.ToString("0.###", Inv)]);
    }

    // ---- VMAF ----

    /// <summary>Optional second ffmpeg with libvmaf_cuda (no zscale, no encoders); null = VMAF runs on the CPU.</summary>
    private const string VmafTool = "ffmpeg-vmaf.exe";

    internal static List<string> CpuVmafArgs(string source, string encoded, string chain, string format, string log)
    {
        var compare = $"format={format},{FrameClock}";
        var threads = Math.Max(1, Environment.ProcessorCount / 2).ToString(Inv);
        return ["-i", source, "-i", encoded, "-filter_complex",
            $"[0:V:0]{chain},{compare}[r];[1:v]{compare}[d];[d][r]libvmaf=log_fmt=json:log_path={log}:n_threads={threads}",
            "-f", "null", "-"];
    }

    /// <summary>Both inputs decode on the GPU. The source is scaled on the CPU (same lanczos as the encode) unless
    /// <paramref name="sourceOnGpu"/>: then it needs no scaling and its frames never leave the GPU.</summary>
    internal static List<string> GpuVmafArgs(string source, string encoded, string chain, string format, string log, bool sourceOnGpu)
    {
        string[] decode = ["-hwaccel", "cuda", "-hwaccel_device", "cu"];
        string[] keep = ["-hwaccel_output_format", "cuda"];
        var planar = $"scale_cuda=format={format},{FrameClock}";
        var reference = sourceOnGpu ? planar : $"{chain},format={format},{FrameClock},hwupload_cuda";
        List<string> args = ["-init_hw_device", "cuda=cu", "-filter_hw_device", "cu", .. decode];
        if (sourceOnGpu)
            args.AddRange(keep);
        args.AddRange(["-i", source, .. decode, .. keep, "-i", encoded, "-filter_complex",
            $"[0:V:0]{reference}[r];[1:v]{planar}[d];[d][r]libvmaf_cuda=log_fmt=json:log_path={log}", "-an", "-sn", "-f", "null", "-"]);
        return args;
    }

    private const string FrameClock = "settb=1/25,setpts=N";

    /// <summary>Whether the filter chain would leave the source's pixels as they are (8 to 10 bit is exact, 10 to 8 is not).</summary>
    internal static bool SourceNeedsNoFilter(TranscodePlan plan, string format, (int Width, int Height, string Format) source,
        (int Width, int Height, string Format) encoded) =>
        !plan.Deinterlace && !plan.TonemapHdr && source.Width > 0 && source.Width == encoded.Width && source.Height == encoded.Height
        && (source.Format == EightBit || source.Format == format);

    /// <summary>Per-frame VMAF on the GPU; null (the caller uses the CPU) without the tool or when it fails.</summary>
    internal static async Task<float[]?> GpuVmafAsync(string source, string encoded, TranscodePlan plan, string chain, string format, string log,
        string workDir, int frames, Action<double> onSeconds, CancellationToken ct)
    {
        try { Ffprobe.LocateTool(VmafTool); }
        catch (FileNotFoundException) { return null; }
        var direct = SourceNeedsNoFilter(plan, format, await ProbePictureAsync(source, ct), await ProbePictureAsync(encoded, ct));
        foreach (var sourceOnGpu in direct ? new[] { true, false } : [false])
        {
            try
            {
                await RunFfmpegAsync([.. Head(), .. GpuVmafArgs(source, encoded, chain, format, log, sourceOnGpu)], workDir, onSeconds, ct, VmafTool);
                var scores = ReadFrameVmaf(Path.Combine(workDir, log));
                if (scores != null && scores.Length == frames)
                    return scores;
                Log.Warning("Quality", $"GPU VMAF 帧数不符：{scores?.Length ?? 0}/{frames}");
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                Log.Warning("Quality", $"GPU VMAF 未能计算：{e.Message}");
            }
        }
        return null;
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

    /// <summary>encode.py filter_chain; GPU HEVC takes p010le.</summary>
    internal static string FilterChain(TranscodePlan plan, VideoRung rung, ProbeEncoder encoder)
    {
        var parts = new List<string>();
        if (plan.Deinterlace)
            parts.Add(Deinterlace);
        if (plan.TonemapHdr)
            parts.Add(Tonemap);
        var w = rung.Width > 0 ? rung.Width.ToString(Inv) : "-2";
        var h = rung.Height > 0 ? rung.Height.ToString(Inv) : "-2";
        var pix = rung.Codec == "h264" ? EightBit : encoder == ProbeEncoder.Gpu ? "p010le" : TenBit;
        parts.Add($"scale=w={w}:h={h}:flags=lanczos,setsar=1,format={pix}");
        return string.Join(",", parts);
    }

    internal static string CrfText(double crf) => crf.ToString("0.##", Inv);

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

    /// <summary>NVENC: the CRF number is used as -cq.</summary>
    internal static List<string> GpuArgs(TranscodePlan plan, VideoRung rung, double crf)
    {
        var hevc = rung.Codec != "h264";
        var args = KeyframeArgs(plan);
        args.AddRange(["-c:v", hevc ? "hevc_nvenc" : "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr",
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
        string tool = "ffmpeg.exe")
    {
        var (exit, error) = await RunToolAsync(tool, args, workDir, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us >= 0)
                onSeconds(us / 1e6);
        }, ct);
        if (exit != 0)
            throw new InvalidOperationException($"ffmpeg 失败：{Tail(error)}");
    }

    internal static string Tail(string text) =>
        string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(5));

    /// <summary>Runs a tool, feeding stdout lines to <paramref name="onLine"/>; cancelling kills the whole process tree.</summary>
    internal static async Task<(int Exit, string Error)> RunToolAsync(string exe, IEnumerable<string> args, string? workDir,
        Action<string> onLine, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool(exe))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir ?? "",
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{exe} 未能启动");
        using var registration = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var error = process.StandardError.ReadToEndAsync();
        while (await process.StandardOutput.ReadLineAsync() is { } line)
            onLine(line);
        await process.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        return (process.ExitCode, await error);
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
