using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Transcode.Adopt;

internal sealed record PackageStream
{
    public int Index { get; init; }
    public required string CodecType { get; init; }
    public string? CodecName { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public int Channels { get; init; }
    public long? BitRate { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    public bool IsAttachedPicture { get; init; }
}

internal sealed record PackageProbeResult
{
    public double DurationSeconds { get; init; }
    public IReadOnlyList<PackageStream> Streams { get; init; } = [];

    /// <summary>The main video stream: the first one that is not a cover picture.</summary>
    public PackageStream? Video => Streams.FirstOrDefault(s => s.CodecType == "video" && !s.IsAttachedPicture);

    public IReadOnlyList<PackageStream> Audio => Streams.Where(s => s.CodecType == "audio").ToList();

    public IReadOnlyList<PackageStream> Subtitles => Streams.Where(s => s.CodecType == "subtitle").ToList();
}

/// <summary>ffprobe of the source, parsed exactly like the Worker does (its audio/subtitle ordinals must match).</summary>
internal static class PackageProbe
{
    public static async Task<PackageProbeResult> RunAsync(string path, CancellationToken ct)
    {
        var text = new StringBuilder();
        var (exit, error) = await QualityProbe.RunToolAsync("ffprobe.exe",
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], null, line => text.AppendLine(line), ct);
        if (exit != 0)
            throw new InvalidOperationException($"ffprobe 失败：{QualityProbe.Tail(error)}");
        return Parse(text.ToString());
    }

    public static PackageProbeResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var streams = new List<PackageStream>();
        if (root.TryGetProperty("streams", out var list))
        {
            foreach (var s in list.EnumerateArray())
            {
                var tags = s.TryGetProperty("tags", out var t) ? t : default;
                var disposition = s.TryGetProperty("disposition", out var d) ? d : default;
                streams.Add(new PackageStream
                {
                    Index = Int(s, "index"),
                    CodecType = Str(s, "codec_type") ?? "",
                    CodecName = Str(s, "codec_name"),
                    Width = Int(s, "width"),
                    Height = Int(s, "height"),
                    FrameRate = Rate(Str(s, "avg_frame_rate")) is > 0 and var avg ? avg : Rate(Str(s, "r_frame_rate")),
                    Channels = Int(s, "channels"),
                    BitRate = Long(Str(s, "bit_rate")) ?? Long(Tag(tags, "BPS")),
                    Language = Tag(tags, "language") is { } lang && lang != "und" ? lang : null,
                    Title = Tag(tags, "title"),
                    IsDefault = Int(disposition, "default") == 1,
                    IsForced = Int(disposition, "forced") == 1,
                    IsAttachedPicture = Int(disposition, "attached_pic") == 1,
                });
            }
        }

        var duration = root.TryGetProperty("format", out var format) ? Double(Str(format, "duration")) : 0;
        return new PackageProbeResult { DurationSeconds = duration, Streams = streams };
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
            : null;

    static int Int(JsonElement e, string name) =>
        int.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    static long? Long(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    static double Double(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    // Matroska keeps statistics such as BPS in tags, sometimes with a language suffix (BPS-eng).
    static string? Tag(JsonElement tags, string name)
    {
        if (tags.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in tags.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase))
                return p.Value.GetString();
        }

        return null;
    }

    static double Rate(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var parts = s.Split('/');
        var num = Double(parts[0]);
        var den = parts.Length > 1 ? Double(parts[1]) : 1;
        return den > 0 ? num / den : 0;
    }
}
