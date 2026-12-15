namespace DoushaMediaCenter.Settings;

/// <summary>The import window's 测试: which parts of the file are encoded, and at which CRFs.</summary>
public sealed class QualityTestSettings
{
    public const int MaxCrf = 51;
    public const double MaxSkip = 90;

    /// <summary>Length of one span in seconds.</summary>
    public double SpanSeconds { get; set; } = 5;

    /// <summary>Number of spans, spread evenly over the part that is not skipped.</summary>
    public int Spans { get; set; } = 2;

    /// <summary>Percent of the duration left out at the start.</summary>
    public double SkipStart { get; set; } = 5;

    /// <summary>Percent of the duration left out at the end.</summary>
    public double SkipEnd { get; set; } = 5;

    /// <summary>CRFs 测试全部 measures; empty = the file's current one. 测试 alone measures only the current one.</summary>
    public List<int> Crfs { get; set; } = [];

    /// <summary>A copy with every value in its range (the file can be edited by hand).</summary>
    public QualityTestSettings Normalized()
    {
        var start = Within(SkipStart, 0, MaxSkip, 5);
        return new QualityTestSettings
        {
            SpanSeconds = Within(SpanSeconds, 1, 60, 5),
            Spans = Math.Clamp(Spans, 1, 20),
            SkipStart = start,
            SkipEnd = Math.Min(Within(SkipEnd, 0, MaxSkip, 5), MaxSkip - start),
            Crfs = (Crfs ?? []).Where(c => c is >= 0 and <= MaxCrf).Distinct().Order().ToList(),
        };
    }

    private static double Within(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
