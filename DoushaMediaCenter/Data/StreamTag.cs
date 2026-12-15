using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Data;

/// <summary>One quality of a file's current stream in the list: "1080p: H.264 (20)|H.265 (22)" (CRF in brackets), all encoded the same way.</summary>
public sealed record StreamTag(string Text, bool Gpu)
{
    public string Encoder => Gpu ? "GPU 转码" : "CPU 转码";

    /// <summary>One tag per quality and way of encoding (highest quality first); codecs of the same two share a tag.</summary>
    public static IReadOnlyList<StreamTag> Of(IEnumerable<(string Id, string Codec, int Height, bool Gpu, double? Crf)> videos) =>
        videos.Select(v => (Quality: QualityOf(v.Id, v.Height), Codec: CodecName(v.Codec) + (v.Crf is { } crf ? $" ({crf.ToString("0.##", CultureInfo.InvariantCulture)})" : ""), v.Gpu))
            .GroupBy(v => (v.Quality, v.Gpu))
            .OrderByDescending(g => g.Key.Quality).ThenByDescending(g => g.Key.Gpu)
            .Select(g => new StreamTag(
                $"{g.Key.Quality}p: {string.Join("|", g.Select(v => v.Codec).Distinct().Order(StringComparer.Ordinal))}", g.Key.Gpu))
            .ToList();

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
