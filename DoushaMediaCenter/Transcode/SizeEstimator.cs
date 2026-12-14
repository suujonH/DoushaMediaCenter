using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

public enum EstimateEncoder { HevcNvenc, H264Nvenc, X265, X264 }

public sealed record SizeEstimatePoint(double Crf, double Kbps, long EstBytes, bool Capped);

/// <param name="Label">「GPU 估算」 or 「CPU 估算」.</param>
public sealed record SizeEstimate(string RungId, int Width, int Height, int MaxKbps, double PresetCrf, string Label,
    IReadOnlyList<SizeEstimatePoint> Points);

/// <summary>Quick video-size estimate: encodes ~10 s of samples at CRF -2/0/+2 (NVENC when available, else x265/x264 ultrafast) and scales to the full duration.</summary>
public sealed class SizeEstimator(string cacheDirectory)
{
    public const int Version = 1;
    public static SizeEstimator Default { get; } = new(Path.Combine(AppContext.BaseDirectory, "cache", "estimates"));

    private const string Tonemap = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<Task<string>> Encoders = new(ListEncodersAsync);
    private static volatile bool _nvencBroken;

    public SizeEstimate? LoadCached(string sha256, TranscodePlan plan, VideoRung rung, double duration)
    {
        var path = CachePath(sha256, plan, rung, duration);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<SizeEstimate>(File.ReadAllText(path), Json);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Warning("Estimate", $"Invalid estimate cache ignored: {path}: {e.Message}");
            return null;
        }
    }

    public async Task<SizeEstimate> EstimateAsync(string sha256, string source, TranscodePlan plan, VideoRung rung, double duration,
        Action<double> onProgress, CancellationToken cancellationToken, EstimateEncoder? force = null)
    {
        if (duration <= 0)
            throw new InvalidOperationException("时长未知，无法估算");
        var spans = EncodeSpans.Auto(duration, 4, 2.5);
        if (spans.Count == 0)
            throw new InvalidOperationException("时长未知，无法估算");
        var sampleSeconds = spans.Sum(s => s.End - s.Start);
        var encoder = force ?? await PickEncoderAsync(rung.Codec, cancellationToken);
        var crfs = Crfs(rung);
        var temp = Path.Combine(Path.GetTempPath(), "dousha-estimate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            long[] bytes;
            try
            {
                bytes = await EncodeSamplesAsync(source, plan, rung, encoder, spans, crfs, temp, onProgress, cancellationToken);
            }
            catch (Exception e) when (IsGpu(encoder) && e is not OperationCanceledException and not FileNotFoundException)
            {
                _nvencBroken = true;
                Log.Warning("Estimate", $"NVENC 不可用，改用 CPU：{e.Message}");
                encoder = encoder == EstimateEncoder.H264Nvenc ? EstimateEncoder.X264 : EstimateEncoder.X265;
                bytes = await EncodeSamplesAsync(source, plan, rung, encoder, spans, crfs, temp, onProgress, cancellationToken);
            }
            var points = crfs.Select((c, j) => Extrapolate(c, bytes[j], sampleSeconds, rung.MaxKbps, duration)).ToList();
            var result = new SizeEstimate(rung.Id, rung.Width, rung.Height, rung.MaxKbps, rung.Crf,
                IsGpu(encoder) ? "GPU 估算" : "CPU 估算", points);
            SaveCache(CachePath(sha256, plan, rung, duration), result);
            return result;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<long[]> EncodeSamplesAsync(string source, TranscodePlan plan, VideoRung rung, EstimateEncoder encoder,
        List<(double Start, double End)> spans, IReadOnlyList<double> crfs, string temp, Action<double> onProgress,
        CancellationToken cancellationToken)
    {
        var bytes = new long[crfs.Count];
        var chain = FilterChain(plan, rung, encoder);
        for (var k = 0; k < spans.Count; k++)
        {
            var (start, end) = spans[k];
            var labels = string.Concat(Enumerable.Range(0, crfs.Count).Select(j => $"[o{j}]"));
            var args = new List<string>
            {
                "-hide_banner", "-nostdin", "-y", "-v", "error",
                "-ss", start.ToString("0.###", Inv), "-t", (end - start).ToString("0.###", Inv), "-i", source,
                "-filter_complex", $"[0:V:0]{chain},split={crfs.Count}{labels}",
            };
            for (var j = 0; j < crfs.Count; j++)
            {
                args.AddRange(["-map", $"[o{j}]", "-an", "-sn", "-dn"]);
                args.AddRange(EncoderArgs(encoder, rung, crfs[j]));
                args.Add(Path.Combine(temp, $"{k}-{j}.bin"));
            }
            await RunFfmpegAsync(args, cancellationToken);
            for (var j = 0; j < crfs.Count; j++)
                bytes[j] += new FileInfo(Path.Combine(temp, $"{k}-{j}.bin")).Length;
            onProgress((k + 1.0) / spans.Count);
        }
        return bytes;
    }

    private static async Task RunFfmpegAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
        {
            var lines = (await error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            throw new InvalidOperationException($"ffmpeg 失败：{string.Join(" ", lines.TakeLast(5))}");
        }
    }

    private static async Task<string> ListEncodersAsync()
    {
        try
        {
            var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("-hide_banner");
            start.ArgumentList.Add("-encoders");
            using var process = Process.Start(start);
            if (process == null)
                return "";
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? await output : "";
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }

    internal static async Task<EstimateEncoder> PickEncoderAsync(string codec, CancellationToken cancellationToken)
    {
        var list = await Encoders.Value.WaitAsync(cancellationToken);
        if (codec == "h264")
            return list.Contains(" h264_nvenc ", StringComparison.Ordinal) && !_nvencBroken
                ? EstimateEncoder.H264Nvenc : EstimateEncoder.X264;
        return list.Contains(" hevc_nvenc ", StringComparison.Ordinal) && !_nvencBroken
            ? EstimateEncoder.HevcNvenc : EstimateEncoder.X265;
    }

    internal static bool IsGpu(EstimateEncoder encoder) => encoder is EstimateEncoder.HevcNvenc or EstimateEncoder.H264Nvenc;

    internal static IReadOnlyList<double> Crfs(VideoRung rung) => EncodeCrfs.Around(rung.Crf);

    internal static string CacheKey(TranscodePlan plan, VideoRung rung, double duration)
    {
        var text = string.Create(Inv,
            $"{Version}|{rung.Id}|{rung.Codec}|{rung.Width}x{rung.Height}|{rung.MaxKbps}|{rung.Crf:0.##}|{plan.Deinterlace}|{plan.TonemapHdr}|{duration:0.###}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..16];
    }

    internal static string FilterChain(TranscodePlan plan, VideoRung rung, EstimateEncoder encoder)
    {
        var parts = new List<string>();
        if (plan.Deinterlace)
            parts.Add("bwdif=mode=send_frame:deint=interlaced");
        if (plan.TonemapHdr)
            parts.Add(Tonemap);
        var w = rung.Width > 0 ? rung.Width.ToString(Inv) : "-2";
        var h = rung.Height > 0 ? rung.Height.ToString(Inv) : "-2";
        var pix = encoder switch
        {
            EstimateEncoder.HevcNvenc => "p010le",
            EstimateEncoder.X265 => "yuv420p10le",
            _ => "yuv420p",
        };
        parts.Add($"scale=w={w}:h={h}:flags=lanczos,setsar=1,format={pix}");
        return string.Join(",", parts);
    }

    internal static IReadOnlyList<string> EncoderArgs(EstimateEncoder encoder, VideoRung rung, double crf)
    {
        var crfText = crf.ToString("0.##", Inv);
        var cap = rung.MaxKbps;
        var args = new List<string>();
        switch (encoder)
        {
            case EstimateEncoder.HevcNvenc:
            case EstimateEncoder.H264Nvenc:
                args.AddRange(["-c:v", encoder == EstimateEncoder.HevcNvenc ? "hevc_nvenc" : "h264_nvenc",
                    "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", crfText, "-b:v", "0",
                    "-profile:v", encoder == EstimateEncoder.HevcNvenc ? "main10" : "high"]);
                break;
            case EstimateEncoder.X265:
                var x265 = "log-level=error";
                if (cap > 0)
                    x265 += $":vbv-maxrate={cap.ToString(Inv)}:vbv-bufsize={(2 * cap).ToString(Inv)}";
                args.AddRange(["-c:v", "libx265", "-preset", "ultrafast", "-crf", crfText, "-x265-params", x265]);
                break;
            default:
                args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-crf", crfText]);
                break;
        }
        if (cap > 0 && encoder != EstimateEncoder.X265)
            args.AddRange(["-maxrate", $"{cap.ToString(Inv)}k", "-bufsize", $"{(2 * cap).ToString(Inv)}k"]);
        args.AddRange(["-f", encoder is EstimateEncoder.H264Nvenc or EstimateEncoder.X264 ? "h264" : "hevc"]);
        return args;
    }

    internal static SizeEstimatePoint Extrapolate(double crf, long bytes, double sampleSeconds, int maxKbps, double duration)
    {
        var kbps = sampleSeconds > 0 ? bytes * 8 / sampleSeconds / 1000 : 0;
        var capped = maxKbps > 0 && kbps > maxKbps;
        if (capped)
            kbps = maxKbps;
        return new SizeEstimatePoint(crf, kbps, (long)Math.Round(kbps * 125 * duration), capped);
    }

    private string CachePath(string sha256, TranscodePlan plan, VideoRung rung, double duration) =>
        Path.Combine(cacheDirectory, $"{sha256}-{CacheKey(plan, rung, duration)}.json");

    private static void SaveCache(string path, SizeEstimate result)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(result, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Estimate", $"Could not save estimate cache {path}: {e.Message}");
            try { File.Delete(temp); }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }
}
