using System.Diagnostics;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Shared byte-rate limiter: callers say how much they are about to move and wait the returned time, so all
/// concurrent transfers together stay under the limit. Limit 0 = unlimited (no waiting, no bookkeeping).
/// </summary>
public sealed class RateLimiter(Func<long>? clock = null)
{
    private readonly Func<long> _now = clock ?? (() => Stopwatch.GetTimestamp());
    private readonly long _frequency = clock == null ? Stopwatch.Frequency : TimeSpan.TicksPerSecond;
    private readonly object _gate = new();
    private long _bytesPerSecond;
    private long _next;

    /// <summary>Bytes per second; 0 = unlimited. Takes effect for the next wait.</summary>
    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = Math.Max(0, value);
                _next = 0;
            }
        }
    }

    /// <summary>Books <paramref name="bytes"/> and returns how long the caller should wait before moving them.</summary>
    public TimeSpan Reserve(long bytes)
    {
        var rate = BytesPerSecond;
        if (rate <= 0 || bytes <= 0)
            return TimeSpan.Zero;
        lock (_gate)
        {
            var now = _now();
            var start = Math.Max(now, _next);
            _next = start + (long)((double)bytes / _bytesPerSecond * _frequency);
            return TimeSpan.FromSeconds((double)(start - now) / _frequency);
        }
    }

    public async ValueTask WaitAsync(long bytes, CancellationToken cancellationToken)
    {
        var delay = Reserve(bytes);
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken);
    }

    /// <summary>Blocking variant for callers inside synchronous callbacks (e.g. SDK progress events).</summary>
    public void Wait(long bytes, CancellationToken cancellationToken)
    {
        var delay = Reserve(bytes);
        if (delay > TimeSpan.Zero)
            cancellationToken.WaitHandle.WaitOne(delay);
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>The app-wide limits from Settings → 常规 → 上传.</summary>
public static class Throttle
{
    /// <summary>Everything this app sends to the NAS archive or S3, all uploads combined.</summary>
    public static RateLimiter Upload { get; } = new();

    /// <summary>Bytes the app itself reads back from the NAS archive. Playback and ffmpeg/ffprobe are not counted.</summary>
    public static RateLimiter Download { get; } = new();

    public static void Apply(Settings.TransferSettings settings)
    {
        Upload.BytesPerSecond = Math.Max(0, settings.UploadLimitKBps) * 1024L;
        Download.BytesPerSecond = Math.Max(0, settings.DownloadLimitKBps) * 1024L;
    }
}
