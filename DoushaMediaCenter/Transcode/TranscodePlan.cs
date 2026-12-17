using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Transcode;

/// <summary>Job.plan of the dispatch protocol (ARCHITECTURE §4).</summary>
public sealed record TranscodePlan(
    int SegmentSeconds,
    string Preset,
    IReadOnlyList<VideoRung> Video,
    IReadOnlyList<AudioRendition> Audio,
    IReadOnlyList<SubtitleRendition> Subtitles,
    bool TonemapHdr,
    bool Deinterlace);

/// <param name="Id">Box height and codec, e.g. "1080-h265".</param>
/// <param name="Fps">Constant frame rate to convert to; null (not written) keeps the source's frames and times.</param>
public sealed record VideoRung(string Id, string Codec, int Width, int Height, double Crf, int MaxKbps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Fps = null);

/// <param name="TrackIndex">Ordinal among the source's audio streams (ffmpeg 0:a:N).</param>
public sealed record AudioRendition(
    int TrackIndex, string Codec, int Kbps, int Channels, bool Normalize, double LoudnessTarget, double TruePeak);

/// <param name="TrackIndex">Ordinal among the source's subtitle streams (ffmpeg 0:s:N).</param>
/// <param name="Format">"webvtt" for text subtitles, "pgs" for Blu-ray bitmaps (kept as .sup).</param>
public sealed record SubtitleRendition(int TrackIndex, string Format);

/// <summary>What the planner needs to know about a source, from MediaInfo/AudioInfo/SubtitleInfo.</summary>
/// <param name="BitRate">Video bit rate in bit/s; 0 if unknown.</param>
/// <param name="FrameRate">The average one when <paramref name="VariableFrameRate"/>; null if unknown.</param>
public sealed record SourceInfo(
    int Width, int Height, int Rotation, long BitRate, string? PixelFormat,
    IReadOnlyList<SourceAudio> Audio, IReadOnlyList<SourceSubtitle> Subtitles, long? DurationMs = null,
    bool Interlaced = false, string? ColorTransfer = null, double? FrameRate = null, bool VariableFrameRate = false);

/// <param name="BitRate">bit/s; 0 if unknown.</param>
public sealed record SourceAudio(int TrackIndex, int Channels, long BitRate, string? Language);

public sealed record SourceSubtitle(int TrackIndex, string Format, string? Language);

/// <summary>JSON shape shared with the Worker and the Backend: camelCase, enums as strings.</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        if (!options.Converters.OfType<JsonStringEnumConverter>().Any())
            options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
