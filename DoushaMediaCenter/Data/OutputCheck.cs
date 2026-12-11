using System.Globalization;
using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Checks an output setting the user typed into the metadata panel (codec, resolution, bit rate…) against what the
/// transcode pipeline can produce. Each returns a short warning, or null when the value can be honoured.
/// </summary>
public static partial class OutputCheck
{
    public static string? VideoCodec(string value) =>
        value.Trim().ToLowerInvariant() is "h264" or "avc" or "h.264" or "x264" or "hevc" or "h265" or "h.265" or "x265"
            ? null
            : "目前视频只能输出 H.264 或 H.265";

    public static string? Resolution(string value, int width, int height)
    {
        var m = ResolutionPattern().Match(value);
        if (!m.Success)
            return "格式应为 宽×高";
        var (w, h) = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        if (w > width || h > height)
            return $"不会放大，最高 {width}×{height}";
        return w % 2 != 0 || h % 2 != 0 ? "宽和高需为偶数" : null;
    }

    public static string? Scan(string value) => value.Trim() switch
    {
        "逐行" => null,
        "隔行" => "只能输出逐行（隔行片源会去隔行）",
        _ => "应为 逐行 或 隔行",
    };

    public static string? Hdr(string value) =>
        value.Trim().Equals("SDR", StringComparison.OrdinalIgnoreCase) ? null : "只能输出 SDR（HDR 片源会转为 SDR）";

    /// <summary>A bit rate such as "5000", "5000 kb/s" or "5 Mb/s"; never above the source.</summary>
    public static string? BitRate(string value, long? sourceBps)
    {
        if (ParseKbps(value) is not { } kbps)
            return "无法识别的码率，如 5000 kb/s";
        return sourceBps is > 0 and var s && kbps * 1000 > s ? $"不会超过原码率 {s / 1000} kb/s" : null;
    }

    /// <summary>The worker encodes AAC, Opus or FLAC.</summary>
    public static string? AudioCodec(string value) =>
        value.Trim().ToLowerInvariant() is "aac" or "opus" or "flac" ? null : "音频只能输出 AAC、Opus 或 FLAC";

    /// <summary>The worker always resamples audio to 48 kHz.</summary>
    public static string? SampleRate(string value) =>
        SampleRatePattern().Match(value) is { Success: true } m
        && double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (m.Groups[2].Value.Length > 0 ? 1000 : 1) is 48 or 48000
            ? null
            : "输出固定为 48 kHz";

    /// <summary>Channels as a count ("2", "6 声道") or a layout ("stereo", "5.1"); never more than the source.</summary>
    public static string? Channels(string value, int sourceChannels)
    {
        if (ParseChannels(value) is not { } channels)
            return "无法识别的声道，如 stereo、5.1、2";
        return sourceChannels > 0 && channels > sourceChannels ? $"不会增加声道，原为 {sourceChannels}" : null;
    }

    public const string Unsupported = "目前不能修改，输出保持原值";

    /// <summary>HLS marks only subtitles as forced (EXT-X-MEDIA FORCED); an audio track's flag is lost.</summary>
    public static string? AudioForced(string value) => value == "是" ? "HLS 输出不支持音轨的强制标记，会被忽略" : null;

    /// <summary>Text subtitles become WebVTT and PGS is kept; other picture formats cannot be output.</summary>
    public static string? SubtitleFormat(string format) =>
        Transcode.TranscodePlanner.CanOutputSubtitle(format) ? null : $"{format} 字幕目前无法输出，会被跳过";

    public static double? ParseKbps(string value)
    {
        var m = BitRatePattern().Match(value);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0)
            return null;
        return m.Groups[2].Value.StartsWith('m') || m.Groups[2].Value.StartsWith('M') ? n * 1000 : n;
    }

    public static int? ParseChannels(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (v.StartsWith("mono")) return 1;
        if (v.StartsWith("stereo")) return 2;
        var m = LayoutPattern().Match(v);
        if (m.Success)
            return int.Parse(m.Groups[1].Value) + int.Parse(m.Groups[2].Value);
        m = CountPattern().Match(v);
        return m.Success && int.Parse(m.Groups[1].Value) is > 0 and <= 16 and var n ? n : null;
    }

    [GeneratedRegex(@"^\s*(\d+)\s*[×xX*]\s*(\d+)\s*$")]
    private static partial Regex ResolutionPattern();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*([kKmM]?)(?:b(?:ps|/s|it/s)?)?\s*$")]
    private static partial Regex BitRatePattern();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*(k?)(?:hz)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SampleRatePattern();

    [GeneratedRegex(@"^(\d)\.(\d)")]
    private static partial Regex LayoutPattern();

    [GeneratedRegex(@"^(\d+)\s*(?:声道|ch|channels?)?$")]
    private static partial Regex CountPattern();
}
