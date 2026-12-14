namespace DoushaMediaCenter.Edit;

/// <summary>Time-range arithmetic of 剪辑: the removed ranges and what is left of the file.</summary>
public static class CutRanges
{
    /// <summary>Sorted, clamped to [0, duration], overlapping or touching ranges merged, empty ones dropped.</summary>
    public static IReadOnlyList<(double Start, double End)> Normalize(IEnumerable<(double Start, double End)> ranges, double duration)
    {
        var result = new List<(double Start, double End)>();
        foreach (var (s, e) in ranges.Select(r => (Math.Clamp(Math.Min(r.Start, r.End), 0, duration), Math.Clamp(Math.Max(r.Start, r.End), 0, duration)))
                     .Where(r => r.Item2 > r.Item1)
                     .OrderBy(r => r.Item1))
        {
            if (result.Count > 0 && s <= result[^1].End)
                result[^1] = (result[^1].Start, Math.Max(result[^1].End, e));
            else
                result.Add((s, e));
        }
        return result;
    }

    /// <summary>The complement of normalized <paramref name="removed"/> within [0, duration].</summary>
    public static IReadOnlyList<(double Start, double End)> Kept(IReadOnlyList<(double Start, double End)> removed, double duration)
    {
        var kept = new List<(double Start, double End)>();
        var at = 0.0;
        foreach (var (s, e) in removed)
        {
            if (s > at)
                kept.Add((at, s));
            at = Math.Max(at, e);
        }
        if (duration > at)
            kept.Add((at, duration));
        return kept;
    }

    public static double KeptDuration(IReadOnlyList<(double Start, double End)> removed, double duration) =>
        Kept(removed, duration).Sum(k => k.End - k.Start);

    /// <summary>Original time to the time in the cut file (inside a removed range: where the range starts).</summary>
    public static double ToCut(IReadOnlyList<(double Start, double End)> removed, double t)
    {
        var cut = t;
        foreach (var (s, e) in removed)
            if (s < t)
                cut -= Math.Min(e, t) - s;
        return cut;
    }

    /// <summary>Time in the cut file to original time.</summary>
    public static double FromCut(IReadOnlyList<(double Start, double End)> removed, double c)
    {
        var t = c;
        foreach (var (s, e) in removed)
        {
            if (t < s)
                break;
            t += e - s;
        }
        return t;
    }

    /// <summary>The end of the removed range containing <paramref name="t"/> (start inclusive, end exclusive), or null.</summary>
    public static double? SkipTarget(IReadOnlyList<(double Start, double End)> removed, double t)
    {
        foreach (var (s, e) in removed)
            if (t >= s && t < e)
                return e;
        return null;
    }
}
