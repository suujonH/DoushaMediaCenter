namespace DoushaMediaCenter.Edit;

/// <summary>Time-range arithmetic of 剪辑: the removed ranges and what is left of the file.</summary>
public static class CutRanges
{
    /// <summary>The allowed cut point nearest to t: one of the sorted points, or the nearest frame when points is null.</summary>
    public static double Snap(IReadOnlyList<double>? points, double t, double fps)
    {
        if (points == null || points.Count == 0)
            return fps > 0 ? Math.Round(t * fps) / fps : t;
        int lo = 0, hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid] < t)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo > 0 && t - points[lo - 1] <= points[lo] - t ? points[lo - 1] : points[lo];
    }

    /// <summary>The allowed cut point after (or before) t, or null when there is none. A point t already stands on is passed over.</summary>
    public static double? Step(IReadOnlyList<double>? points, double t, double fps, double duration, bool forward)
    {
        // The player reports frame times rounded, so "on a point" allows a part of a frame.
        var near = Tolerance(fps);
        if (points == null || points.Count == 0)
        {
            if (fps <= 0)
                return null;
            var frame = forward ? Math.Floor((t + near) * fps) + 1 : Math.Ceiling((t - near) * fps) - 1;
            return frame >= 0 && frame / fps <= duration ? frame / fps : null;
        }
        foreach (var p in forward ? points : points.Reverse())
            if (forward ? p > t + near : p < t - near)
                return p;
        return null;
    }

    /// <summary>How far a reported position may be from a cut point and still show its frame.</summary>
    public static double Tolerance(double fps) => fps > 0 ? 0.25 / fps : 0.001;

    /// <summary>Typical distance between allowed cut points (median), or one frame when any frame is allowed.</summary>
    public static double Spacing(IReadOnlyList<double>? points, double fps)
    {
        if (points == null || points.Count < 2)
            return fps > 0 ? 1 / fps : 0;
        var gaps = points.Zip(points.Skip(1), (a, b) => b - a).Order().ToList();
        return gaps[gaps.Count / 2];
    }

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
