using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Turns a preset into a plan for one source: rungs fitted to the picture (never upscaled), bit-rate caps scaled by
/// pixel count and capped at the source, audio bit rate capped at each source track.
/// </summary>
public static class TranscodePlanner
{
    /// <summary>A rung is kept only if the one above it has at least this many times its pixels.</summary>
    public const double MinPixelStep = 1.5;

    private const double ReferencePixels = 1920.0 * 1080;

    /// <summary>Text formats ffmpeg can turn into WebVTT.</summary>
    private static readonly HashSet<string> TextSubtitles =
        new(["SRT", "ASS", "SSA", "WebVTT", "TX3G", "MicroDVD", "Text"], StringComparer.OrdinalIgnoreCase);

    public static TranscodePlan Plan(SourceInfo source, TranscodePreset preset, AudioSettings audio)
    {
        var (displayWidth, displayHeight) = source.Rotation is 90 or 270 or -90 or -270
            ? (source.Height, source.Width)
            : (source.Width, source.Height);
        if (displayWidth <= 0 || displayHeight <= 0)
            throw new InvalidOperationException("源视频没有有效的分辨率");

        var ladder = Ladder(displayWidth, displayHeight, preset.Heights);
        if (preset.MaxRungs > 0)
            ladder = ladder.Take(preset.MaxRungs).ToList();

        var sourceKbps = source.BitRate > 0 ? (int)(source.BitRate / 1000) : 0;
        var video = new List<VideoRung>();
        foreach (var (box, width, height) in ladder)
        {
            foreach (var codec in preset.Codecs.Distinct())
            {
                var (crf, capAt1080) = codec == "h264" ? (preset.CrfH264, preset.MaxKbps1080H264) : (preset.CrfH265, preset.MaxKbps1080H265);
                video.Add(new VideoRung($"{box}-{codec}", codec, width, height, crf, Cap(capAt1080, width, height, sourceKbps)));
            }
        }

        var audioPlans = source.Audio.Select(a =>
        {
            var channels = Math.Clamp(a.Channels <= 0 ? 2 : a.Channels, 1, Math.Max(1, preset.MaxAudioChannels));
            return new AudioRendition(a.TrackIndex, "aac", AudioKbps(preset.AudioKbps, channels, a.BitRate), channels,
                audio.Normalize, audio.LoudnessTarget, audio.TruePeak);
        }).ToList();

        var subtitles = preset.IncludeSubtitles
            ? source.Subtitles.Select(s => SubtitleFormat(s.Format) is { } format ? new SubtitleRendition(s.TrackIndex, format) : null)
                .OfType<SubtitleRendition>().ToList()
            : [];

        return new TranscodePlan(preset.SegmentSeconds, preset.EncoderPreset, video, audioPlans, subtitles,
            TonemapHdr: source.ColorTransfer is "smpte2084" or "arib-std-b67", Deinterlace: source.Interlaced);
    }

    /// <summary>
    /// Rungs largest first as (box height, width, height). Each is the picture fitted into the 16:9 box of that height,
    /// never enlarged, both sides even; a rung the same size as the one above replaces it (keeping the smaller box
    /// name), and a rung with less than <see cref="MinPixelStep"/>× fewer pixels than the one above is dropped.
    /// </summary>
    public static List<(int Box, int Width, int Height)> Ladder(double displayWidth, double displayHeight, IEnumerable<int> heights)
    {
        var boxes = heights.Where(h => h > 0).Distinct().OrderDescending().ToList();
        if (boxes.Count == 0)
            boxes = [2160, 1440, 1080, 720, 480, 240];

        var kept = new List<(int Box, int Width, int Height)>();
        foreach (var box in boxes)
        {
            var (w, h) = Fit(displayWidth, displayHeight, box);
            if (kept.Count == 0)
            {
                kept.Add((box, w, h));
                continue;
            }
            var last = kept[^1];
            if (last.Width == w && last.Height == h)
                kept[^1] = (box, w, h);
            else if ((long)last.Width * last.Height >= MinPixelStep * w * h)
                kept.Add((box, w, h));
        }
        return kept;
    }

    /// <summary>The size class of a rung as named in its id ("1080-h265"): the height of its 16:9 box.</summary>
    public static int Box(VideoRung rung) =>
        int.TryParse(rung.Id.AsSpan(0, Math.Max(0, rung.Id.IndexOf('-'))), out var box) ? box : rung.Height;

    /// <summary>
    /// The best rung of a file that is not above <paramref name="box"/>: a smaller file gets the largest it has. Of the codec
    /// wanted when there is one. Null without rungs.
    /// </summary>
    public static VideoRung? AtMost(IReadOnlyList<VideoRung> rungs, int box, string codec)
    {
        var own = rungs.Where(r => r.Codec == codec).ToList();
        var sorted = (own.Count > 0 ? own : rungs).OrderByDescending(Box).ToList();
        return sorted.FirstOrDefault(r => Box(r) <= box) ?? sorted.LastOrDefault();
    }

    /// <summary>The picture fitted into a 16:9 box of <paramref name="boxHeight"/>, never enlarged, both sides even.</summary>
    public static (int Width, int Height) Fit(double displayWidth, double displayHeight, int boxHeight)
    {
        var scale = Math.Min(1, Math.Min(boxHeight * 16.0 / 9 / displayWidth, boxHeight / displayHeight));
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
        return (Even(displayWidth * scale), Even(displayHeight * scale));
    }

    /// <summary>
    /// The 1080p cap scaled by pixel count to the power 0.75 (bits per pixel fall as resolution rises), rounded to
    /// 100 kbps, and never above the source's own bit rate.
    /// </summary>
    public static int Cap(int capAt1080, int width, int height, int sourceKbps)
    {
        var scaled = capAt1080 * Math.Pow(width * (double)height / ReferencePixels, 0.75);
        var cap = Math.Max(100, (int)Math.Round(scaled / 100) * 100);
        return sourceKbps > 0 ? Math.Max(100, Math.Min(cap, sourceKbps)) : cap;
    }

    /// <summary>The preset's stereo rate (half for mono, double above stereo), never above the source track.</summary>
    public static int AudioKbps(int stereoKbps, int channels, long sourceBitRate)
    {
        var kbps = channels switch
        {
            1 => stereoKbps / 2,
            2 => stereoKbps,
            _ => stereoKbps * 2,
        };
        kbps = Math.Max(32, kbps);
        if (sourceBitRate > 0)
            kbps = Math.Min(kbps, Math.Max(8, (int)(sourceBitRate / 1000)));
        return kbps;
    }

    /// <summary>Whether a subtitle of this format makes it into the output.</summary>
    public static bool CanOutputSubtitle(string format) => SubtitleFormat(format) != null;

    private static string? SubtitleFormat(string format) =>
        TextSubtitles.Contains(format) ? "webvtt" : string.Equals(format, "PGS", StringComparison.OrdinalIgnoreCase) ? "pgs" : null;
}
