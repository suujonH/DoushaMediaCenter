using System.Globalization;

namespace DoushaMediaCenter.Edit;

/// <summary>Test spans of 编码: where in the source the trial encodes are cut from.</summary>
public static class EncodeSpans
{
    public const int MaxSpans = 8;
    public const double DefaultLength = 3;

    /// <summary>Evenly spread spans, keeping 5% of the duration free at both ends.</summary>
    public static List<(double Start, double End)> Auto(double duration, int count = 4, double length = DefaultLength)
    {
        if (duration <= 0)
            return [];
        var margin = duration * 0.05;
        var usable = duration - 2 * margin;
        if (usable < length)
            return usable >= 0.5 ? [(margin, duration - margin)] : [(0, duration)];
        var n = Math.Clamp((int)Math.Floor(usable / length), 1, Math.Max(1, count));
        var list = new List<(double Start, double End)>();
        for (var i = 0; i < n; i++)
        {
            var c = margin + usable * (i + 0.5) / n;
            list.Add((Math.Round(c - length / 2, 3), Math.Round(c + length / 2, 3)));
        }
        return list;
    }

    /// <summary>Adds a span centered at <paramref name="at"/>; unchanged when full or overlapping an existing one.</summary>
    public static List<(double Start, double End)> AddAt(IReadOnlyList<(double Start, double End)> spans, double at,
        double duration, double length = DefaultLength)
    {
        var result = spans.ToList();
        if (spans.Count < MaxSpans && duration > 0)
        {
            var len = Math.Min(length, duration);
            var start = Math.Clamp(at - len / 2, 0, duration - len);
            var added = (Start: Math.Round(start, 3), End: Math.Round(start + len, 3));
            if (!result.Any(b => added.Start < b.End && b.Start < added.End))
                result.Add(added);
        }
        return result.OrderBy(s => s.Start).ToList();
    }

    /// <summary>Seconds from "h:m:s", "m:s" or "s" (full-width colon accepted); null when invalid.</summary>
    public static double? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var parts = text.Trim().Replace('：', ':').Split(':');
        if (parts.Length is < 1 or > 3)
            return null;
        if (!double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds < 0
            || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return null;
        var total = seconds;
        var unit = 60.0;
        for (var i = parts.Length - 2; i >= 0; i--)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                return null;
            total += v * unit;
            unit *= 60;
        }
        return total;
    }
}

/// <summary>The CRF list of a test encode.</summary>
public static class EncodeCrfs
{
    private static readonly char[] Separators = [',', '，', '、', ' ', ';'];

    private static double Clamp(double v) => Math.Clamp(Math.Round(v * 2, MidpointRounding.AwayFromZero) / 2, 0, 51);

    public static IReadOnlyList<double> Around(double crf) =>
        new[] { crf - 2, crf, crf + 2 }.Select(Clamp).Distinct().Order().ToList();

    /// <summary>Every whole step from crf - reach to crf + reach, e.g. 20…24 around 22.</summary>
    public static IReadOnlyList<double> Spread(double crf, int reach) =>
        Enumerable.Range(-reach, 2 * reach + 1).Select(d => Clamp(crf + d)).Distinct().Order().ToList();

    public static IReadOnlyList<double>? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var list = new List<double>();
        foreach (var item in text.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!double.TryParse(item, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || v > 51)
                return null;
            list.Add(Math.Round(v * 2, MidpointRounding.AwayFromZero) / 2);
        }
        var result = list.Distinct().Order().ToList();
        return result.Count is >= 1 and <= 4 ? result : null;
    }

    public static string Format(IReadOnlyList<double> crfs) =>
        string.Join(", ", crfs.Select(c => c.ToString("0.#", CultureInfo.InvariantCulture)));
}
