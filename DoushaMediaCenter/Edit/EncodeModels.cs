using System.Text.Json;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Edit;

public static class EncodeTest
{
    /// <summary>Part of the cache key; bump when the Python output changes.</summary>
    public const int Version = 1;
}

/// <summary>One test encode: a rung's exact video arguments at several CRFs over several source spans (seconds).</summary>
public sealed record EncodeTestRequest(
    string Codec, int Width, int Height, int MaxKbps, string Preset, int SegmentSeconds, bool Deinterlace, bool Tonemap,
    IReadOnlyList<double> Crfs, IReadOnlyList<(double Start, double End)> Spans, int Frames = 12, int Dark = 2)
{
    public static EncodeTestRequest For(TranscodePlan plan, VideoRung rung, IReadOnlyList<double> crfs,
        IReadOnlyList<(double Start, double End)> spans) =>
        new(rung.Codec, rung.Width, rung.Height, rung.MaxKbps, plan.Preset, plan.SegmentSeconds, plan.Deinterlace, plan.TonemapHdr,
            crfs, spans);
}

public sealed record EncodeSpanInfo(double Start, double End, int Frames);

public sealed record EncodeMeasure(double Crf, double Kbps, long Bytes, double Seconds, long EstBytes);

public sealed record EncodeSampleFrame(double Crf, string Path, string? Type, double? Psnr);

public sealed record EncodeSample(int Span, int Index, double Time, int Frame, bool Dark, double Luma, string Source,
    IReadOnlyList<EncodeSampleFrame> Encodes);

public sealed record EncodeTestResult(string Directory, double Fps, double Duration, IReadOnlyList<EncodeSpanInfo> Spans,
    IReadOnlyList<EncodeMeasure> Encodes, IReadOnlyList<EncodeSample> Samples)
{
    public static EncodeTestResult Parse(string json, string directory)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Abs(string rel) =>
            Path.GetFullPath(Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar)));

        var spans = root.GetProperty("spans").EnumerateArray()
            .Select(s => new EncodeSpanInfo(s.GetProperty("start").GetDouble(), s.GetProperty("end").GetDouble(),
                s.GetProperty("frames").GetInt32()))
            .ToList();
        var encodes = root.GetProperty("encodes").EnumerateArray()
            .Select(e => new EncodeMeasure(e.GetProperty("crf").GetDouble(), e.GetProperty("kbps").GetDouble(),
                e.GetProperty("bytes").GetInt64(), e.GetProperty("seconds").GetDouble(), e.GetProperty("estBytes").GetInt64()))
            .ToList();
        var samples = root.GetProperty("samples").EnumerateArray()
            .Select(s => new EncodeSample(
                s.GetProperty("span").GetInt32(), s.GetProperty("index").GetInt32(), s.GetProperty("time").GetDouble(),
                s.GetProperty("frame").GetInt32(), s.GetProperty("dark").GetBoolean(), s.GetProperty("luma").GetDouble(),
                Abs(s.GetProperty("source").GetString()!),
                s.GetProperty("encodes").EnumerateArray().Select(e => new EncodeSampleFrame(
                    e.GetProperty("crf").GetDouble(),
                    Abs(e.GetProperty("path").GetString()!),
                    e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                    e.TryGetProperty("psnr", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null)).ToList()))
            .ToList();
        return new EncodeTestResult(directory, root.GetProperty("fps").GetDouble(), root.GetProperty("duration").GetDouble(),
            spans, encodes, samples);
    }
}
