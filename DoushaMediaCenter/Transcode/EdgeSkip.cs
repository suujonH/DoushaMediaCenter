using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Roughly how long the intro and the credits are (seconds). A filter for showing VMAF and bit rate without them: measuring and
/// the stored records always cover the whole file, and sizes are always those of the whole file. Both 0 = no filter.
/// </summary>
public readonly partial record struct EdgeSkip(double Intro, double Outro)
{
    [GeneratedRegex(@"^(?:(?<h>\d+)\s*(?:小时|时|h)\s*)?(?:(?<m>\d+(?:\.\d+)?)\s*(?:分钟|分|min|m)\s*)?(?:(?<s>\d+(?:\.\d+)?)\s*(?:秒钟|秒|s))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Units();

    /// <summary>
    /// Seconds of a typed length: a number alone is minutes ("2", "0.5", "61"); "1:30" and "1:01:30" are read as written, and so are
    /// units ("90秒", "61分钟"). Null when it is none of them.
    /// </summary>
    public static double? ParseLength(string? text)
    {
        text = text?.Normalize(NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (Number(text) is { } minutes)
            return double.IsFinite(minutes) && minutes >= 0 ? minutes * 60 : null;
        if (Units().Match(text) is { Success: true } m)
            return 3600 * (Number(m.Groups["h"].Value) ?? 0) + 60 * (Number(m.Groups["m"].Value) ?? 0) + (Number(m.Groups["s"].Value) ?? 0);
        return Edit.EncodeSpans.ParseTime(text);

        static double? Number(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>The part of a file that counts; all of it when the two leave less than a second.</summary>
    public (double Start, double End) Window(double duration)
    {
        var (start, end) = (Math.Max(0, Intro), duration - Math.Max(0, Outro));
        return end - start < 1 ? (0, duration) : (start, end);
    }

    /// <summary>The parts of a file that do not count.</summary>
    public IReadOnlyList<(double Start, double End)> Skipped(double duration)
    {
        var (start, end) = Window(duration);
        return new[] { (Start: 0.0, End: start), (Start: end, End: duration) }.Where(r => r.End > r.Start).ToList();
    }

    /// <summary>Whether a frame counts. An edge that is not skipped has no limit: the last frames may lie past the duration.</summary>
    public bool Counts(double time, double duration)
    {
        var (start, end) = Window(duration);
        return (start <= 0 || time >= start) && (end >= duration || time < end);
    }

    /// <summary>Bit rate of a record's frames that count; the whole record's when none of its parts count.</summary>
    public double Kbps(QualityRecord record)
    {
        if (Intro <= 0 && Outro <= 0)
            return record.Kbps;
        var (start, end) = Window(record.SourceDuration);
        var seconds = record.Spans.Sum(s => Math.Max(0, Math.Min(s.End, end) - Math.Max(s.Start, start)));
        if (seconds <= 0)
            return record.Kbps;
        var skip = this;
        return record.Frames.Where(f => skip.Counts(f.Time, record.SourceDuration)).Sum(f => (long)f.Size) * 8 / seconds / 1000;
    }

    /// <summary>Median bit rate per second of a whole-file record's part that counts; null when it is shorter than a second.</summary>
    public double? MedianKbps(QualityRecord record)
    {
        var (start, end) = Window(record.SourceDuration);
        return Library.BitrateMath.MedianKbps(record.Frames.Select(f => (f.Time, (long)f.Size)), start, end);
    }

    /// <summary>A copy to show, without the VMAF of the skipped frames; its sizes stay (see <see cref="Kbps"/> for the bit rate).</summary>
    public QualityRecord Apply(QualityRecord record)
    {
        if (Intro <= 0 && Outro <= 0)
            return record;
        var skip = this;
        return new QualityRecord
        {
            Key = record.Key, Scope = record.Scope, SourceDuration = record.SourceDuration, MaxKbps = record.MaxKbps, Spans = record.Spans,
            Created = record.Created,
            Frames = record.Frames.Select(f => skip.Counts(f.Time, record.SourceDuration) ? f : f with { Vmaf = float.NaN }).ToArray(),
        };
    }
}
