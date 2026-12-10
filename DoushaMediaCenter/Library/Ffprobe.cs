using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Library;

/// <param name="StreamIndex">Index in the file, for ffprobe/ffmpeg stream selection; not stored.</param>
public sealed record VideoStreamInfo(
    int StreamIndex, string? Codec, string? Profile, string? PixelFormat, int? Width, int? Height, int? FrameRateNum,
    int? FrameRateDen, long? BitRate, int? Rotation, string? Language, string? Title, bool? IsVariableFrameRate = null);

/// <param name="TrackIndex">0-based among the file's audio streams (ffmpeg's a:N).</param>
public sealed record AudioStreamInfo(
    int StreamIndex, int TrackIndex, string? Codec, string? Profile, int? SampleRate, int? Channels,
    string? ChannelLayout, long? BitRate, bool IsDefault, string? Language, string? Title);

/// <summary>A still picture stored as a stream, e.g. cover art.</summary>
public sealed record CoverInfo(int StreamIndex, int CoverIndex, string? Codec, int? Width, int? Height, string? Title);

/// <param name="Video">The main video stream (the default one, else the first), or null for audio-only files.</param>
/// <param name="Container">ffprobe's demuxer name, e.g. "matroska,webm".</param>
/// <param name="Duration">Container duration in seconds, if known.</param>
/// <param name="BitRate">Overall bit rate of the file, if known.</param>
/// <summary>Result of reading all packets of a stream.</summary>
public sealed record StreamAnalysis(long BitRate, bool IsVariableFrameRate);

public sealed record MediaProbeResult(
    VideoStreamInfo? Video, IReadOnlyList<AudioStreamInfo> Audio, IReadOnlyList<CoverInfo> Covers,
    string? Container, double? Duration, long? BitRate);

/// <summary>Reads stream information with ffprobe (next to the executable, else on PATH).</summary>
public static class Ffprobe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Returns null if ffprobe cannot read the file as media.</summary>
    public static async Task<MediaProbeResult?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", path },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            // A non-zero exit means the input is not readable media (e.g. "Invalid data found").
            if (process.ExitCode != 0)
            {
                Logging.Log.Debug("Probe", $"ffprobe {path}: {(await error).Trim()}");
                return null;
            }
            return Parse(await output);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"ffprobe took longer than {Timeout.TotalSeconds:0} s");
        }
    }

    private static string Locate()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffprobe.exe");
        if (File.Exists(local))
            return local;
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir.Trim(), "ffprobe.exe"))
            .FirstOrDefault(File.Exists);
        return onPath ?? throw new FileNotFoundException("ffprobe.exe not found: put it in lib/ or on PATH");
    }

    private static MediaProbeResult Parse(string json)
    {
        var video = new List<(VideoStreamInfo Info, bool IsDefault)>();
        var audio = new List<AudioStreamInfo>();
        var covers = new List<CoverInfo>();
        using var doc = JsonDocument.Parse(json);
        var format = doc.RootElement.TryGetProperty("format", out var f) ? f : default;
        var duration = Str(format, "duration") is { } d ? ParseSeconds(d) : null;
        var streams = doc.RootElement.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToList()
            : [];

        foreach (var s in streams)
        {
            var index = Int(s, "index") ?? 0;
            var tags = s.TryGetProperty("tags", out var t) ? t : default;
            // "und" (undetermined, MP4's default) means the same as no tag.
            var language = Str(tags, "language") is { } lang && lang != "und" ? lang : null;
            var title = Str(tags, "title");
            // Matroska files usually carry the bitrate only as a statistics tag.
            var bitRate = Long(s, "bit_rate") ?? Long(tags, "BPS");
            var isDefault = Flag(s, "default");
            switch (Str(s, "codec_type"))
            {
                case "video" when Flag(s, "attached_pic") || Flag(s, "still_image"):
                    // Matroska names cover attachments by file name; ID3 pictures carry their type as a comment.
                    covers.Add(new CoverInfo(index, covers.Count, Str(s, "codec_name"), Int(s, "width"), Int(s, "height"),
                        title ?? Str(tags, "filename") ?? Str(tags, "comment")));
                    break;
                case "video":
                    var (num, den) = Rate(Str(s, "avg_frame_rate")) ?? Rate(Str(s, "r_frame_rate")) ?? (null, null);
                    video.Add((new VideoStreamInfo(index, Str(s, "codec_name"), Str(s, "profile"), Str(s, "pix_fmt"),
                        Int(s, "width"), Int(s, "height"), num, den, bitRate, Rotation(s, tags), language, title), isDefault));
                    break;
                case "audio":
                    audio.Add(new AudioStreamInfo(index, audio.Count, Str(s, "codec_name"), Str(s, "profile"),
                        Int(s, "sample_rate"), Int(s, "channels"), Str(s, "channel_layout"), bitRate, isDefault, language, title));
                    break;
            }
        }
        // One video stream per file is recorded: the default one, else the first.
        var main = video.FirstOrDefault(v => v.IsDefault).Info ?? video.FirstOrDefault().Info;
        return new MediaProbeResult(main, audio, covers, Str(format, "format_name"), duration, Long(format, "bit_rate"));
    }

    /// <summary>
    /// Reads every packet of one stream: average bit rate = total size × 8 / time span, and (when
    /// <paramref name="checkFrameRate"/>) whether frame timing varies. Reads the whole file, so it is slow on large
    /// files; <paramref name="onProgress"/> gets 0..1 when <paramref name="duration"/> is known.
    /// </summary>
    public static async Task<StreamAnalysis> AnalyzeStreamAsync(string path, int streamIndex, bool checkFrameRate,
        double? duration, Action<double?> onProgress, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList =
            {
                "-v", "error", "-select_streams", streamIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-show_entries", "packet=pts,pts_time,duration_time,size", "-of", "compact=p=0", path,
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        long bytes = 0;
        double? first = null, end = null;
        var ticks = new List<long>();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                double? pts = null, length = null;
                foreach (var field in line.Split('|'))
                {
                    var eq = field.IndexOf('=');
                    if (eq < 0)
                        continue;
                    var value = field[(eq + 1)..];
                    switch (field[..eq])
                    {
                        case "size" when long.TryParse(value, out var size): bytes += size; break;
                        case "pts" when checkFrameRate && long.TryParse(value, out var tick): ticks.Add(tick); break;
                        case "pts_time": pts = ParseSeconds(value); break;
                        case "duration_time": length = ParseSeconds(value); break;
                    }
                }
                if (pts is not { } p)
                    continue;
                first = first is { } f ? Math.Min(f, p) : p;
                end = Math.Max(end ?? p, p + (length ?? 0));
                if (duration is > 0)
                    onProgress(Math.Clamp((p - first.Value) / duration.Value, 0, 1));
            }
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed: {(await error).Trim()}");

        // Packet timestamps give the stream's own span; fall back to the container duration.
        var span = first is { } a && end is { } b && b > a ? b - a : duration ?? 0;
        if (bytes == 0 || span <= 0)
            throw new InvalidOperationException("No packets or duration to measure the bit rate from");
        return new StreamAnalysis((long)Math.Round(bytes * 8 / span), checkFrameRate && IsVariable(ticks));
    }

    /// <summary>
    /// True if frame intervals differ. Timestamps are sorted into presentation order (B-frames are stored out of
    /// order); intervals may differ by one tick of the time base, which is rounding (e.g. 23.976 fps in a 1 ms
    /// time base alternates 41/42 ms). Anything more, a single dropped frame included, counts as variable.
    /// </summary>
    private static bool IsVariable(List<long> ticks)
    {
        if (ticks.Count < 3)
            return false;
        ticks.Sort();
        long min = long.MaxValue, max = long.MinValue;
        for (var i = 1; i < ticks.Count; i++)
        {
            var interval = ticks[i] - ticks[i - 1];
            min = Math.Min(min, interval);
            max = Math.Max(max, interval);
        }
        return max - min > 1;
    }

    private static double? ParseSeconds(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    /// <summary>"24000/1001" → (24000, 1001); "0/0" (unknown) → null.</summary>
    private static (int?, int?)? Rate(string? text)
    {
        var parts = text?.Split('/');
        if (parts is not [var n, var d] || !int.TryParse(n, out var num) || !int.TryParse(d, out var den) || num <= 0 || den <= 0)
            return null;
        return (num, den);
    }

    /// <summary>Clockwise degrees; ffprobe reports the display-matrix rotation counter-clockwise.</summary>
    private static int? Rotation(JsonElement stream, JsonElement tags)
    {
        if (stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var degrees))
                    return (int)(((-Math.Round(degrees)) % 360 + 360) % 360);
            }
        }
        return Int(tags, "rotate");
    }

    private static bool Flag(JsonElement stream, string name) =>
        stream.TryGetProperty("disposition", out var d) && Int(d, name) == 1;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static long? Long(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        // ffprobe writes some numbers (bit_rate, sample_rate) as strings.
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return n;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : null;
    }

    private static int? Int(JsonElement e, string name) => Long(e, name) is { } v ? (int)v : null;
}
