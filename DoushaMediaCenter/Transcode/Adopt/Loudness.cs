using System.Globalization;
using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>What the first pass measured: integrated loudness, true peak, loudness range and gating threshold.</summary>
internal sealed record LoudnessMeasure(double InputI, double InputTp, double InputLra, double InputThresh);

/// <summary>EBU R128 normalizing (measured by ebur128, applied by loudnorm) and the audio bit-rate rule (ARCHITECTURE §2).</summary>
internal static partial class Loudness
{
    public const double Lra = 11;

    /// <summary>Output kbps = min(requested, source); never above the source. Unknown source rate: the requested one.</summary>
    public static int CapKbps(int requestedKbps, long? sourceBitRate)
    {
        if (requestedKbps <= 0) requestedKbps = 128;
        if (sourceBitRate is not > 0) return requestedKbps;
        var source = (int)Math.Min(int.MaxValue, sourceBitRate.Value / 1000);
        return Math.Max(16, Math.Min(requestedKbps, source));
    }

    /// <summary>
    /// Measures the same values as loudnorm's own first pass many times faster: that one also runs its 192 kHz limiter.
    /// Only its target offset is missing, which moves the result by about 1 LU at most in loudnorm's dynamic mode.
    /// </summary>
    public const string MeasureFilter = "ebur128=peak=true:framelog=quiet";

    public static string ApplyFilter(double target, double truePeak, LoudnessMeasure m) =>
        string.Create(CultureInfo.InvariantCulture,
            $"loudnorm=I={target}:TP={truePeak}:LRA={Lra}:measured_I={m.InputI}:measured_TP={m.InputTp}:measured_LRA={m.InputLra}:measured_thresh={m.InputThresh}:linear=true:print_format=none");

    [GeneratedRegex(@"Integrated loudness:\s+I:\s+(\S+) LUFS\s+Threshold:\s+(\S+) LUFS\s+Loudness range:\s+LRA:\s+(\S+) LU\s[\s\S]*?True peak:\s+Peak:\s+(\S+) dBFS")]
    private static partial Regex Summary();

    [GeneratedRegex(@"\[out#0/[^\]]*\][^\n]*?audio:(\d+(?:\.\d+)?)(KiB|kB)")]
    private static partial Regex CopiedAudio();

    /// <summary>Bytes of the copied track from ffmpeg's final stats of output 0 (ffmpeg 7+); null when not found.</summary>
    public static long? ParseCopiedBytes(string stderr)
    {
        var m = CopiedAudio().Match(stderr);
        if (!m.Success) return null;
        return (long)(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1024);
    }

    /// <summary>The measure from ebur128's summary in the first pass's stderr; null when absent or the track is silent (-inf).</summary>
    public static LoudnessMeasure? Parse(string stderr)
    {
        var match = Summary().Matches(stderr).LastOrDefault();
        if (match is null) return null;
        double? Get(int group) =>
            double.TryParse(match.Groups[group].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

        // ebur128 reports -70 for silence.
        if (Get(1) is not { } i || Get(2) is not { } thresh || Get(3) is not { } lra || Get(4) is not { } tp || i <= -70) return null;
        return new LoudnessMeasure(i, tp, lra, thresh);
    }
}
