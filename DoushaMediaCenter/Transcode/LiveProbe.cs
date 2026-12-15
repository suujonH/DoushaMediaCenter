using System.Diagnostics;

namespace DoushaMediaCenter.Transcode;

/// <param name="Encoded">Seconds of the source encoded so far.</param>
/// <param name="Speed">Encoded seconds per second.</param>
/// <param name="Remaining">Until both encoding and comparing are done; null while unknown.</param>
/// <param name="Record">The finished part as a record: its span, average bit rate, estimated size and VMAF; null before the first segment.</param>
public sealed record ProbeSnapshot(double Encoded, double Duration, double Speed, TimeSpan? Remaining, QualityRecord? Record);

/// <summary>How fast a value grew over the last second. Times in seconds. Not thread-safe.</summary>
internal sealed class RateWindow
{
    // ffmpeg reports about every half second: two reports make the second, even when they come a little early.
    private const double Span = 0.9;
    // No report for this long: it stands still.
    private const double Silence = 3;

    private readonly List<(double At, double Value)> _samples = [];

    public void Clear() => _samples.Clear();

    public void Add(double at, double value)
    {
        _samples.Add((at, value));
        while (_samples.Count > 2 && at - _samples[1].At >= Span)
            _samples.RemoveAt(0);
    }

    /// <summary>Null before the second report.</summary>
    public double? At(double now)
    {
        if (_samples.Count < 2)
            return null;
        var (first, last) = (_samples[0], _samples[^1]);
        if (now - last.At > Silence)
            return 0;
        return last.At > first.At ? (last.Value - first.Value) / (last.At - first.At) : null;
    }
}

/// <summary>What a running whole-file encode has produced so far, one segment after the other. Thread-safe.</summary>
public sealed class LiveProbe
{
    private readonly Lock _lock = new();
    private readonly List<ProbeFrame> _frames = [];
    private readonly Stopwatch _watch = new();
    private readonly RateWindow _rate = new();
    private QualityKey? _key;
    private int _maxKbps;
    private double _duration;
    private double _encoded;
    private double _measured;
    private bool _measures;
    private double _encodedBefore;
    private double _measuredBefore;

    /// <param name="done">The frames of an earlier session, the first <paramref name="scored"/> of them compared.</param>
    internal void Start(QualityKey key, int maxKbps, double duration, bool measures, IReadOnlyList<ProbeFrame>? done = null, int scored = 0)
    {
        lock (_lock)
        {
            (_key, _maxKbps, _duration, _measures) = (key, maxKbps, duration, measures);
            // What an earlier session did counts as progress, not as speed.
            _frames.Clear();
            _frames.AddRange(done ?? []);
            _encoded = _encodedBefore = _frames.Count > 0 ? Math.Min(duration, _frames[^1].Time) : 0;
            _measured = _measuredBefore = scored > 0 ? Math.Min(duration, _frames[scored - 1].Time) : 0;
            _rate.Clear();
            _watch.Restart();
        }
    }

    internal void Encoded(double seconds)
    {
        lock (_lock)
        {
            _encoded = Math.Max(_encoded, Math.Min(seconds, _duration));
            _rate.Add(_watch.Elapsed.TotalSeconds, _encoded);
        }
    }

    /// <summary>Encoded seconds per second over the last second, comparing left out; null while unknown.</summary>
    public double? Rate
    {
        get
        {
            lock (_lock)
                return _rate.At(_watch.Elapsed.TotalSeconds);
        }
    }

    internal void NotMeasured()
    {
        lock (_lock)
            _measures = false;
    }

    internal int Count
    {
        get
        {
            lock (_lock)
                return _frames.Count;
        }
    }

    internal void Add(IEnumerable<ProbeFrame> frames)
    {
        lock (_lock)
            _frames.AddRange(frames);
    }

    internal double TimeOf(int index)
    {
        lock (_lock)
            return _frames[index].Time;
    }

    internal void SetVmaf(int start, float[] scores)
    {
        lock (_lock)
        {
            for (var i = 0; i < scores.Length; i++)
                _frames[start + i] = _frames[start + i] with { Vmaf = scores[i] };
            _measured = Math.Min(_duration, _frames[start + scores.Length - 1].Time);
        }
    }

    internal float[] Scores()
    {
        lock (_lock)
            return _frames.Select(f => f.Vmaf).ToArray();
    }

    /// <summary>0..1 over encoding and comparing.</summary>
    internal double Progress
    {
        get
        {
            lock (_lock)
                return _duration <= 0 ? 0 : (_measures ? (_encoded + _measured) / 2 : _encoded) / _duration;
        }
    }

    /// <summary>Null until the encode has started.</summary>
    public ProbeSnapshot? Take(bool withRecord = true)
    {
        lock (_lock)
        {
            if (_key == null)
                return null;
            var elapsed = _watch.Elapsed.TotalSeconds;
            var speed = elapsed > 0 ? (_encoded - _encodedBefore) / elapsed : 0;
            double? left = speed > 0 ? (_duration - _encoded) / speed : null;
            if (left != null && _measures)
                left = _measured > _measuredBefore
                    ? Math.Max(left.Value, (_duration - _measured) * elapsed / (_measured - _measuredBefore)) : null;
            QualityRecord? record = null;
            if (withRecord && _frames.Count > 1)
            {
                var end = Math.Min(_duration, 2 * _frames[^1].Time - _frames[^2].Time);
                record = new QualityRecord
                {
                    Key = _key, Scope = ProbeScope.Sample, SourceDuration = _duration, MaxKbps = _maxKbps, Spans = [(0, end)],
                    Frames = _frames.ToArray(), Created = DateTimeOffset.UtcNow,
                };
            }
            return new ProbeSnapshot(_encoded, _duration, speed, left is { } s ? TimeSpan.FromSeconds(s) : null, record);
        }
    }
}
