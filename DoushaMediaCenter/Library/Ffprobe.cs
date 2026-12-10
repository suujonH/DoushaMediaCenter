using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Library;

public sealed record VideoStreamInfo(
    int StreamIndex, string? Codec, string? Profile, string? PixelFormat, int? Width,
    int? Height, int? FrameRateNum, int? FrameRateDen, long? BitRate, int? Rotation, bool IsImage, bool IsDefault,
    string? Language, string? Title);

public sealed record AudioStreamInfo(
    int StreamIndex, string? Codec, string? Profile, int? SampleRate, int? Channels,
    string? ChannelLayout, long? BitRate, bool IsDefault, string? Language, string? Title);

public sealed record MediaProbeResult(IReadOnlyList<VideoStreamInfo> Video, IReadOnlyList<AudioStreamInfo> Audio);

/// <summary>Reads stream information with ffprobe (next to the executable, else on PATH).</summary>
public static class Ffprobe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Returns null if ffprobe cannot read the file as media.</summary>
    public static async Task<MediaProbeResult?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_streams", path },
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
        var video = new List<VideoStreamInfo>();
        var audio = new List<AudioStreamInfo>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("streams", out var streams))
            return new MediaProbeResult(video, audio);

        foreach (var s in streams.EnumerateArray())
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
                case "video":
                    var (num, den) = Rate(Str(s, "avg_frame_rate")) ?? Rate(Str(s, "r_frame_rate")) ?? (null, null);
                    video.Add(new VideoStreamInfo(index, Str(s, "codec_name"), Str(s, "profile"), Str(s, "pix_fmt"), Int(s, "width"), Int(s, "height"), num, den, bitRate,
                        Rotation(s, tags), Flag(s, "attached_pic") || Flag(s, "still_image"), isDefault, language, title));
                    break;
                case "audio":
                    audio.Add(new AudioStreamInfo(index, Str(s, "codec_name"), Str(s, "profile"), Int(s, "sample_rate"), Int(s, "channels"), Str(s, "channel_layout"),
                        bitRate, isDefault, language, title));
                    break;
            }
        }
        return new MediaProbeResult(video, audio);
    }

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
