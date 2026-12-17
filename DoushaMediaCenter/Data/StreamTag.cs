using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Data;

/// <summary>One quality of a file's current stream in the list: "1080p: H.265 (22)|H.264 (20)" (CRF in brackets), all encoded the same way.</summary>
/// <param name="Local">Encoded on this computer and not uploaded yet.</param>
public sealed record StreamTag(string Text, bool Gpu, bool Local = false)
{
    public string Encoder => (Gpu ? "GPU 转码" : "CPU 转码") + (Local ? "，未上传" : "");

    /// <summary>
    /// One tag per quality and way of encoding; codecs of the same two share a tag. In order: highest quality, H.265 before
    /// H.264, best CRF.
    /// </summary>
    public static IReadOnlyList<StreamTag> Of(IEnumerable<(string Id, string Codec, int Height, bool Gpu, double? Crf)> videos, bool local = false) =>
        videos.Select(v => (Quality: QualityOf(v.Id, v.Height), Codec: CodecName(v.Codec), v.Crf, v.Gpu))
            .OrderByDescending(v => v.Quality).ThenByDescending(v => v.Codec, StringComparer.Ordinal)
            .ThenBy(v => v.Crf ?? double.MaxValue).ThenByDescending(v => v.Gpu)
            .GroupBy(v => (v.Quality, v.Gpu))  // keeps the order
            .Select(g => new StreamTag($"{g.Key.Quality}p: {string.Join("|", g.Select(v => Name(v.Codec, v.Crf)).Distinct())}", g.Key.Gpu, local))
            .ToList();

    private static string Name(string codec, double? crf) =>
        crf is { } c ? $"{codec} ({c.ToString("0.##", CultureInfo.InvariantCulture)})" : codec;

    /// <summary>The tags of a stored manifest; none when it cannot be read. <paramref name="crfOf"/>: by video id, null = unknown.</summary>
    public static IReadOnlyList<StreamTag> Read(string manifest, bool gpu, Func<string, double?> crfOf)
    {
        try
        {
            return Of((JsonSerializer.Deserialize<Manifest>(manifest, ProtocolJson.Options)?.Video ?? [])
                .Select(v => (v.Id, v.Codec, v.Height, gpu, crfOf(v.Id))));
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The rung a video belongs to (1920×800 is 1080p), from an id like "1080-h265".</summary>
    internal static int QualityOf(string id, int height) =>
        int.TryParse(id.Split('-', 'p')[0], out var rung) && rung > 0 ? rung : height;

    internal static string CodecName(string codec) => codec switch
    {
        "h264" => "H.264",
        "h265" => "H.265",
        _ => codec.ToUpperInvariant(),
    };
}
