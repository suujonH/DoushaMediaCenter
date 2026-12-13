namespace DoushaMediaCenter.Edit;

public static class EditRanges
{
    /// <summary>Samples with a detection at or above threshold merged into ranges (a single missed sample is bridged, so a one-off miss does not let the logo flash), each widened by half a step.</summary>
    public static IReadOnlyList<DetectedRange> FromSamples(IReadOnlyList<ScanSample> samples, double threshold,
        double interval, double fps, double duration)
    {
        var step = Step(interval, fps);
        var hits = samples.OrderBy(s => s.At)
            .Where(s => s.Detections.Any(d => d.Score >= threshold))
            .ToList();
        var result = new List<DetectedRange>();
        var from = 0;
        for (var i = 1; i <= hits.Count; i++)
        {
            if (i < hits.Count && hits[i].At - hits[i - 1].At <= 2.5 * step + 1e-9)
                continue;
            var group = hits.GetRange(from, i - from);
            from = i;
            // Union of the boxes of every hit in the group.
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            foreach (var d in group.SelectMany(s => s.Detections).Where(d => d.Score >= threshold))
            {
                x0 = Math.Min(x0, d.X);
                y0 = Math.Min(y0, d.Y);
                x1 = Math.Max(x1, d.X + d.W);
                y1 = Math.Max(y1, d.Y + d.H);
            }
            result.Add(new DetectedRange(
                Math.Max(0, group[0].At - step / 2),
                Math.Min(duration, group[^1].At + step / 2),
                x0, y0, x1 - x0, y1 - y0));
        }
        return result;
    }

    /// <summary>Ranges minus the excluded spans (a range may be cut in two; parts shorter than one frame are dropped).</summary>
    public static IReadOnlyList<DetectedRange> Subtract(IReadOnlyList<DetectedRange> ranges,
        IReadOnlyList<(double Start, double End)> excluded, double fps)
    {
        var minimum = fps > 0 ? 1 / fps : 0;
        var current = ranges.ToList();
        foreach (var (cutStart, cutEnd) in excluded)
        {
            var next = new List<DetectedRange>();
            foreach (var r in current)
            {
                if (cutEnd <= r.Start || cutStart >= r.End)
                {
                    next.Add(r);
                    continue;
                }
                if (cutStart - r.Start >= minimum)
                    next.Add(r with { End = cutStart });
                if (r.End - cutEnd >= minimum)
                    next.Add(r with { Start = cutEnd });
            }
            current = next;
        }
        return current;
    }

    /// <summary>Splits detected ranges into the used ones (overlapping an accepted span; all when accepted is null) and the pending matches.</summary>
    public static (IReadOnlyList<DetectedRange> Used, IReadOnlyList<DetectedRange> Matches) Split(
        IReadOnlyList<DetectedRange> ranges, IReadOnlyList<double[]>? accepted)
    {
        if (accepted == null)
            return (ranges, []);
        var used = new List<DetectedRange>();
        var matches = new List<DetectedRange>();
        foreach (var r in ranges)
            (accepted.Any(a => a[0] < r.End && a[1] > r.Start) ? used : matches).Add(r);
        return (used, matches);
    }

    /// <summary>Detections to show at time t: the nearest sample within half a step, filtered by threshold.</summary>
    public static IReadOnlyList<Detection> At(IReadOnlyList<ScanSample> samples, double t, double threshold,
        double interval, double fps)
    {
        if (samples.Count == 0)
            return [];
        // Binary search for the first sample at or after t (samples are written in time order).
        int lo = 0, hi = samples.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (samples[mid].At < t)
                lo = mid + 1;
            else
                hi = mid;
        }
        var best = lo;
        if (lo > 0 && (lo == samples.Count || t - samples[lo - 1].At <= samples[lo].At - t))
            best = lo - 1;
        var sample = samples[best];
        if (Math.Abs(sample.At - t) > Step(interval, fps) / 2 + 1e-9)
            return [];
        return sample.Detections.Where(d => d.Score >= threshold).ToList();
    }

    /// <summary>The span 试看 processes: the chosen range, else t ± 10 s, clamped to [0, duration].</summary>
    public static (double Start, double End) TrialSpan(DetectedRange? chosen, double t, double duration) =>
        chosen != null
            ? (chosen.Start, chosen.End)
            : (Math.Max(0, t - 10), Math.Min(duration, t + 10));

    private static double Step(double interval, double fps) =>
        interval > 0 ? interval : fps > 0 ? 1 / fps : 0.04;
}
