using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Reports how far a transfer is and the bytes of its last second: at most ~4 times a second while it moves, and every second
/// while it does not, so the speed goes down to 0. Reports never overlap and none comes after Dispose.
/// </summary>
internal sealed class TransferMeter : IDisposable
{
    private const int Window = 1000, Every = 250, Step = 50;

    private readonly object _gate = new();
    private readonly Action<long, double> _report;
    private readonly Func<long> _now;
    private readonly Queue<(long At, long Done)> _samples = [];
    private readonly Timer? _timer;
    private long _done, _sampled, _reported;
    private bool _closed;

    /// <param name="report">Bytes done and bytes per second.</param>
    /// <param name="clock">Milliseconds; for tests, which then call <see cref="Tick"/> themselves.</param>
    public TransferMeter(Action<long, double> report, Func<long>? clock = null)
    {
        _report = report;
        _now = clock ?? (() => Environment.TickCount64);
        _sampled = _now();
        _reported = _sampled - Every;
        _samples.Enqueue((_sampled, 0));
        if (clock == null)
            _timer = new Timer(_ => Tick(), null, Window, Window);
    }

    /// <param name="last">Nothing follows: reported in any case.</param>
    public void Add(long done, bool last = false)
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _done = done;
            var now = _now();
            if (last || now - _reported >= Every)
                Send(now);
            else if (now - _sampled >= Step)
                Sample(now);
        }
    }

    internal void Tick()
    {
        // A report is under way (perhaps waiting for the speed limit).
        if (!Monitor.TryEnter(_gate))
            return;
        try
        {
            if (!_closed)
                Send(_now());
        }
        catch (Exception e)
        {
            // Nobody above to catch it; the transfer itself notices what matters.
            Log.Debug("Upload", $"Progress not reported: {e.Message}");
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private void Send(long now)
    {
        Sample(now);
        _reported = now;
        while (_samples.Count > 1 && _samples.ElementAt(1).At <= now - Window)
            _samples.Dequeue();
        _report(_done, Math.Max(0, _done - _samples.Peek().Done));
    }

    private void Sample(long now)
    {
        _sampled = now;
        _samples.Enqueue((now, _done));
    }

    public void Dispose()
    {
        lock (_gate)
            _closed = true;
        _timer?.Dispose();
    }
}
