using System.Globalization;

namespace DoushaMediaCenter.Library;

public sealed record BitrateSummary(double DurationSeconds, int Frames, int KeyFrames, double AverageKbps,
    double Peak1sKbps, double Peak1sAtSeconds, double PeakGopKbps, double PeakGopAtSeconds);

/// <param name="MaxKbps">Highest 1-second rate touching the bucket; equals AverageKbps when the bucket is shorter than 1 s.</param>
public readonly record struct BitrateBucket(double StartSeconds, double EndSeconds, double AverageKbps, double MaxKbps, bool HasKey);

/// <summary>Pure calculations behind the bit-rate chart. kbps = bytes × 8 / ms.</summary>
public static class BitrateMath
{
    /// <summary>
    /// Median of the bit rates of the whole seconds from <paramref name="start"/> to <paramref name="end"/>; null when there is none.
    /// Short peaks do not move it as they do the average.
    /// </summary>
    public static double? MedianKbps(IEnumerable<(double Time, long Size)> frames, double start, double end)
    {
        var count = (int)Math.Floor(end - start + 1e-6);
        if (count <= 0)
            return null;
        var seconds = new long[count];
        foreach (var (time, size) in frames)
        {
            var at = Math.Floor(time - start);
            if (at >= 0 && at < count)
                seconds[(int)at] += size;
        }
        Array.Sort(seconds);
        return (seconds[(count - 1) / 2] + seconds[count / 2]) / 2.0 * 8 / 1000;
    }

    /// <summary>The packets from <paramref name="start"/> to <paramref name="end"/> (seconds) as a piece of their own, starting at 0.</summary>
    public static PacketSizes Cut(PacketSizes data, double start, double end)
    {
        var from = Math.Max(0, (int)Math.Round(start * 1000));
        var to = Math.Min(data.DurationMs, (int)Math.Round(end * 1000));
        if (from == 0 && to == data.DurationMs)
            return data;
        return new PacketSizes(data.StartMs + from, Math.Max(0, to - from),
            data.Samples.Where(s => s.PtsMs >= from && s.PtsMs < to).Select(s => s with { PtsMs = s.PtsMs - from }).ToArray());
    }

    public static BitrateSummary Summarize(PacketSizes data)
    {
        var samples = data.Samples;
        var n = samples.Length;
        if (n == 0)
            return new BitrateSummary(0, 0, 0, 0, 0, 0, 0, 0);
        var average = data.DurationMs > 0 ? data.TotalBytes * 8.0 / data.DurationMs : 0;

        double peak1s, peak1sAt;
        if (data.DurationMs < 1000)
        {
            peak1s = average;
            peak1sAt = 0;
        }
        else
        {
            long sum = 0, best = 0;
            var bestAt = samples[0].PtsMs;
            var j = 0;
            for (var i = 0; i < n; i++)
            {
                if (j < i)
                    j = i;
                while (j < n && samples[j].PtsMs < samples[i].PtsMs + 1000)
                    sum += samples[j++].Size;
                if (sum > best)
                {
                    best = sum;
                    bestAt = samples[i].PtsMs;
                }
                sum -= samples[i].Size;
            }
            peak1s = best * 8 / 1000.0;
            peak1sAt = bestAt / 1000.0;
        }

        var keys = new List<int>();
        for (var i = 0; i < n; i++)
            if (samples[i].IsKey)
                keys.Add(i);
        if (keys.Count == 0)
            keys.Add(0);
        double peakGop = 0, peakGopAt = 0;
        for (var g = 0; g < keys.Count; g++)
        {
            var a = keys[g];
            var b = g + 1 < keys.Count ? keys[g + 1] : n;
            var end = b < n ? samples[b].PtsMs : data.DurationMs;
            var span = end - samples[a].PtsMs;
            if (span <= 0)
                continue;
            long bytes = 0;
            for (var i = a; i < b; i++)
                bytes += samples[i].Size;
            var kbps = bytes * 8.0 / span;
            if (kbps > peakGop)
            {
                peakGop = kbps;
                peakGopAt = samples[a].PtsMs / 1000.0;
            }
        }
        return new BitrateSummary(data.DurationSeconds, n, data.KeyFrames, average, peak1s, peak1sAt, peakGop, peakGopAt);
    }

    /// <summary>
    /// kbps of each whole second (index = second). The last, partial second is divided by a full second too, so
    /// it reads lower than its true rate.
    /// </summary>
    public static double[] PerSecondKbps(PacketSizes data)
    {
        var length = Math.Max(1, (int)Math.Ceiling(data.DurationMs / 1000.0));
        var result = new double[length];
        foreach (var s in data.Samples)
            result[Math.Min(length - 1, s.PtsMs / 1000)] += s.Size;
        for (var i = 0; i < result.Length; i++)
            result[i] = result[i] * 8 / 1000.0;
        return result;
    }

    /// <summary>Splits [from, to) seconds into <paramref name="count"/> equal buckets; one linear pass.</summary>
    public static BitrateBucket[] Bucket(PacketSizes data, double[] perSecond, double fromSeconds, double toSeconds, int count)
    {
        if (count <= 0 || toSeconds <= fromSeconds)
            return [];
        var samples = data.Samples;
        var width = (toSeconds - fromSeconds) / count;
        var i = LowerBound(samples, (int)Math.Floor(fromSeconds * 1000));
        var result = new BitrateBucket[count];
        for (var b = 0; b < count; b++)
        {
            var start = fromSeconds + b * width;
            var end = start + width;
            long bytes = 0;
            var key = false;
            while (i < samples.Length && samples[i].PtsMs < end * 1000)
            {
                bytes += samples[i].Size;
                key |= samples[i].IsKey;
                i++;
            }
            var avg = bytes * 8.0 / (width * 1000);
            var max = avg;
            if (width >= 1 && perSecond.Length > 0)
            {
                var last = perSecond.Length - 1;
                var s0 = Math.Clamp((int)Math.Floor(start), 0, last);
                var s1 = Math.Clamp((int)Math.Ceiling(end) - 1, s0, last);
                for (var s = s0; s <= s1; s++)
                    max = Math.Max(max, perSecond[s]);
            }
            result[b] = new BitrateBucket(start, end, avg, max, key);
        }
        return result;
    }

    /// <summary>
    /// The one rate a file has but for a few places, such as an opening at another rate or lost frames: null when less than 99% of
    /// its time has it.
    /// </summary>
    /// <param name="times">Milliseconds, sorted.</param>
    public static double? MainFrameRate(IReadOnlyList<int> times)
    {
        if (times.Count < 3)
            return null;
        var intervals = new Dictionary<int, long>();
        for (var i = 1; i < times.Count; i++)
            intervals[times[i] - times[i - 1]] = intervals.GetValueOrDefault(times[i] - times[i - 1]) + 1;
        var usual = intervals.MaxBy(p => p.Value).Key;
        // The times are whole milliseconds: 33 and 34 are the same rate.
        var same = intervals.Where(p => p.Key > 0 && Math.Abs(p.Key - usual) <= 1).ToList();
        var length = same.Sum(p => p.Key * p.Value);
        if (length < 0.99 * ((long)times[^1] - times[0]) || length == 0)
            return null;
        var rate = 1000.0 * same.Sum(p => p.Value) / length;
        double[] known = [24000 / 1001.0, 24, 25, 30000 / 1001.0, 30, 48, 50, 60000 / 1001.0, 60];
        var near = known.MinBy(k => Math.Abs(k - rate));
        return Math.Abs(near - rate) < near * 0.0003 ? near : rate;
    }

    /// <summary>
    /// Frames per second between two times, measured from frame to frame (sorted times): a constant rate stays constant whatever
    /// the window cuts through. NaN without two frames to measure.
    /// </summary>
    /// <param name="end">Frames from here on belong to another part and are not measured to.</param>
    public static double FrameRate(double[] times, double from, double to, double end = double.PositiveInfinity)
    {
        var count = LowerBound(times, end);
        var a = LowerBound(times, from);
        var b = LowerBound(times, to);
        // No frame starts in the window: the one before still shows.
        if (a == b)
            a--;
        b = Math.Min(b, count - 1);
        if (a < 0 || b <= a)
        {
            // The last frame has no next one; it lasts as long as the one before.
            (a, b) = (count - 2, count - 1);
            if (a < 0 || times[b] < from || times[b] >= to)
                return double.NaN;
        }
        return times[b] > times[a] ? (b - a) / (times[b] - times[a]) : double.NaN;
    }

    /// <summary>Index of the first time >= <paramref name="time"/>; Length when all are smaller.</summary>
    public static int LowerBound(double[] times, double time)
    {
        int lo = 0, hi = times.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (times[mid] < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    /// <summary>Gaussian smoothing over <paramref name="sigma"/> columns; gaps (NaN) stay gaps and nothing crosses them.</summary>
    public static double[] Smooth(double[] values, double sigma)
    {
        var radius = (int)Math.Ceiling(sigma * 3);
        if (radius < 1)
            return values;
        var weights = Enumerable.Range(0, radius + 1).Select(i => Math.Exp(-i * i / (2 * sigma * sigma))).ToArray();
        var result = new double[values.Length];
        for (var c = 0; c < values.Length; c++)
        {
            if (double.IsNaN(values[c]))
            {
                result[c] = double.NaN;
                continue;
            }
            double sum = values[c], total = 1;
            foreach (var step in new[] { -1, 1 })
            {
                for (var i = 1; i <= radius; i++)
                {
                    var at = c + step * i;
                    if (at < 0 || at >= values.Length || double.IsNaN(values[at]))
                        break;
                    sum += values[at] * weights[i];
                    total += weights[i];
                }
            }
            result[c] = sum / total;
        }
        return result;
    }

    /// <summary>Index of the first sample with PtsMs >= <paramref name="ptsMs"/>; Length when all are smaller.</summary>
    public static int LowerBound(PacketSample[] samples, int ptsMs)
    {
        int lo = 0, hi = samples.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (samples[mid].PtsMs < ptsMs)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public static double NiceStep(double max, int targetTicks)
    {
        if (max <= 0)
            return 1;
        var raw = max / Math.Max(1, targetTicks);
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
            if (m * mag >= raw)
                return m * mag;
        return 10 * mag;
    }

    public static double NiceTimeStep(double spanSeconds, int targetTicks)
    {
        var raw = spanSeconds / Math.Max(1, targetTicks);
        foreach (var step in new[] { 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14400 })
            if (step >= raw)
                return step;
        return 14400;
    }

    public static string FormatKbps(double kbps) => kbps >= 1000
        ? (kbps / 1000).ToString("0.##", CultureInfo.InvariantCulture) + " Mbps"
        : kbps.ToString("0", CultureInfo.InvariantCulture) + " kbps";

    public static string FormatTime(double seconds, bool fraction = false)
    {
        if (!(seconds > 0))
            seconds = 0;
        var tenths = (long)Math.Floor(seconds * 10);
        var whole = tenths / 10;
        var h = whole / 3600;
        var m = whole / 60 % 60;
        var s = whole % 60;
        var text = h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
        return fraction ? text + "." + (tenths % 10).ToString(CultureInfo.InvariantCulture) : text;
    }
}
