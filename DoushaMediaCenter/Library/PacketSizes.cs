namespace DoushaMediaCenter.Library;

/// <summary>One video packet: presentation time in ms from the stream's first packet, size in bytes, key-frame flag.</summary>
public readonly record struct PacketSample(int PtsMs, uint Size, bool IsKey);

/// <summary>Per-packet sizes of a file's main video stream, sorted by PtsMs ascending.</summary>
public sealed class PacketSizes
{
    public PacketSizes(long startMs, int durationMs, PacketSample[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentOutOfRangeException.ThrowIfNegative(durationMs);
        StartMs = startMs;
        DurationMs = durationMs;
        Samples = samples;
        long total = 0;
        var keys = 0;
        foreach (var s in samples)
        {
            total += s.Size;
            if (s.IsKey)
                keys++;
        }
        TotalBytes = total;
        KeyFrames = keys;
    }

    /// <summary>Absolute pts (ms, rounded) of the first packet; informational.</summary>
    public long StartMs { get; }

    /// <summary>Span from the first packet's pts to the end of the last packet (ms), >= last PtsMs + 1 when Samples is non-empty.</summary>
    public int DurationMs { get; }

    public PacketSample[] Samples { get; }

    public double DurationSeconds => DurationMs / 1000.0;

    /// <summary>Sum of Size, computed once in the constructor.</summary>
    public long TotalBytes { get; }

    /// <summary>Number of key-frame packets, computed once in the constructor.</summary>
    public int KeyFrames { get; }
}

/// <summary>Collects packets as ffprobe prints them (any order); thread-safe: Add from the reader thread, Build from any thread.</summary>
public sealed class PacketSizeCollector
{
    private readonly object _gate = new();
    private readonly List<(double Time, double Duration, uint Size, bool Key)> _items = [];

    public void Add(double? ptsSeconds, double? dtsSeconds, double? durationSeconds, long? size, bool isKey)
    {
        var t = ptsSeconds ?? dtsSeconds;
        if (t is not { } time || !double.IsFinite(time) || size is not > 0)
            return;
        var bytes = size.Value > uint.MaxValue ? uint.MaxValue : (uint)size.Value;
        var length = durationSeconds is { } d && double.IsFinite(d) && d > 0 ? d : 0;
        lock (_gate)
            _items.Add((time, length, bytes, isKey));
    }

    /// <summary>Samples accepted so far.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _items.Count;
        }
    }

    /// <summary>Null when nothing was accepted; may be called repeatedly for live snapshots.</summary>
    public PacketSizes? Build()
    {
        (double Time, double Duration, uint Size, bool Key)[] items;
        lock (_gate)
            items = _items.ToArray();
        if (items.Length == 0)
            return null;
        var order = new int[items.Length];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            var c = items[a].Time.CompareTo(items[b].Time);
            return c != 0 ? c : a.CompareTo(b);
        });
        var origin = items[order[0]].Time;
        var end = double.MinValue;
        var samples = new PacketSample[items.Length];
        for (var i = 0; i < order.Length; i++)
        {
            var item = items[order[i]];
            end = Math.Max(end, item.Time + item.Duration);
            samples[i] = new PacketSample((int)Math.Round((item.Time - origin) * 1000), item.Size, item.Key);
        }
        var durationMs = (int)Math.Round((end - origin) * 1000);
        var last = samples[^1].PtsMs;
        if (durationMs <= last)
            durationMs = last + 1;
        return new PacketSizes((long)Math.Round(origin * 1000), durationMs, samples);
    }
}
