using System.Globalization;

namespace DoushaMediaCenter.Transcode;

/// <param name="Fps">For <see cref="VideoRung.Fps"/>; null keeps the source's own frames and times.</param>
public sealed record FrameRateOption(string Name, double? Fps)
{
    public override string ToString() => Name;
}

/// <summary>The frame rates a file can be encoded at.</summary>
public static class FrameRates
{
    private const double Tolerance = 0.005;  // 23.976 is not 24
    private static readonly double[] Common = [24, 30, 60];

    /// <summary>The source's own times, whatever they are.</summary>
    public static readonly FrameRateOption Dynamic = new("动态", null);

    /// <summary>For several files: each keeps its own.</summary>
    public static readonly FrameRateOption Current = new("当前", null);

    public static IReadOnlyList<FrameRateOption> Several { get; } = [Current, Dynamic, .. Common.Select(Fixed)];

    private static FrameRateOption Fixed(double fps) => new(Text(fps), fps);

    private static string Text(double fps) => fps.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>动态, then the common rates and the source's own in order. The own one converts nothing, just like 动态.</summary>
    /// <param name="source">Null when unknown.</param>
    public static IReadOnlyList<FrameRateOption> Of(double? source, bool variable)
    {
        var own = variable || source is not > 0 ? null : source;
        var rates = Common.Where(c => !Same(own, c)).Select(c => (Rate: c, Option: Fixed(c)));
        if (own is { } o)
            rates = rates.Append((o, new FrameRateOption(Text(o), null)));
        return [Dynamic, .. rates.OrderBy(r => r.Rate).Select(r => r.Option)];
    }

    /// <summary>The source's own rate, or 动态 when it has no constant (or known) one.</summary>
    public static FrameRateOption DefaultOf(IReadOnlyList<FrameRateOption> options) =>
        options.FirstOrDefault(o => o.Fps == null && o != Dynamic) ?? Dynamic;

    /// <summary>A choice made for several files, for one of them: null when it has that rate already.</summary>
    public static double? Resolve(double? fps, double? source, bool variable) => fps is { } f && !variable && Same(source, f) ? null : fps;

    /// <summary>A choice made for several files as the option one of them has for it.</summary>
    public static FrameRateOption For(FrameRateOption choice, double? source, bool variable)
    {
        var own = Of(source, variable);
        return own.FirstOrDefault(o => o.Name == choice.Name) ?? DefaultOf(own);
    }

    private static bool Same(double? a, double b) => a is { } v && Math.Abs(v - b) < Tolerance;

    /// <summary>" · 60fps"; empty when the source's own is kept.</summary>
    public static string Label(double? fps) => fps is { } f ? $" · {Text(f)}fps" : "";

    /// <summary>The rate an encode has: the one it was converted to, else the source's own. Empty when that is unknown.</summary>
    public static string LabelOf(string qualityId, double? source, bool variable) =>
        Split(qualityId).Fps is { } fps ? Label(fps) : source is > 0 ? Label(source) + (variable ? " (可变)" : "") : "";

    /// <summary>The rate of the frames an encode really has: the one nearly all of its time has, else the average, marked as variable.</summary>
    public static string LabelOf(QualityRecord record)
    {
        var times = record.Frames.Select(f => (int)Math.Round(f.Time * 1000)).Order().ToList();
        if (Library.BitrateMath.MainFrameRate(times) is { } main)
            return Label(main);
        return times.Count > 1 && times[^1] > times[0] ? Label((times.Count - 1) * 1000.0 / (times[^1] - times[0])) + " (可变)" : "";
    }

    private const string Unit = "fps";

    /// <summary>What a converted rate adds to the quality id; nothing otherwise, so ids made before it existed stay the same.</summary>
    internal static string IdPart(double? fps) => fps is { } f ? $"|{Text(f)}{Unit}" : "";

    /// <summary>Takes a quality id apart into the one without the rate and the rate.</summary>
    public static (string Quality, double? Fps) Split(string qualityId)
    {
        var at = qualityId.LastIndexOf('|');
        return at > 0 && qualityId.EndsWith(Unit, StringComparison.Ordinal)
               && double.TryParse(qualityId.AsSpan(at + 1, qualityId.Length - at - 1 - Unit.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var fps)
            ? (qualityId[..at], fps) : (qualityId, null);
    }
}
