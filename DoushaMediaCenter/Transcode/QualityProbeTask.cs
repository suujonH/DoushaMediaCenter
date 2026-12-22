using System.Collections.Concurrent;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// One quality measurement (sample spans or whole file). The encoder pool limits how many run at once; the GPU variant keeps
/// editing tasks off the GPU throughout, the CPU variant only for its VMAF. The result is saved in <see cref="QualityStore.Default"/>; a whole-file run keeps
/// its encode next to the record.
/// </summary>
public sealed class QualityProbeTask : TrackedTask
{
    private static readonly ConcurrentDictionary<QualityKey, QualityProbeTask> Running = new();

    private readonly string _source;
    private readonly TranscodePlan _plan;
    private readonly VideoRung _rung;
    private readonly double _duration;
    private readonly QualityTestSettings? _sampling;
    // Written on the UI thread, read by the task when it ends.
    private readonly Lock _skipLock = new();
    private EdgeSkip _skip;

    private QualityProbeTask(QualityKey key, string source, string fileName, TranscodePlan plan, VideoRung rung, ProbeScope scope,
        double duration, QualityTestSettings? sampling, EdgeSkip skip)
        : base(TaskKind.Encode, (scope == ProbeScope.Sample ? "测试画质 · " : "整片测量 · ") + fileName)
    {
        Key = key;
        Scope = scope;
        MediaName = fileName;
        _source = source;
        _plan = plan;
        _rung = rung;
        _duration = duration;
        _sampling = sampling;
        _skip = skip;
    }

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Encoder];

    public override double Weight => Scope == ProbeScope.Sample ? 1 : Math.Max(1, _duration);

    public override string? MediaName { get; }
    public override string? MediaSha256 => Key.Sha256;
    public override string StageName => $"{StageKey} {_rung.Height}p CRF {Key.Crf}{FrameRates.Label(_rung.Fps)}";

    /// <summary>Another quality is the same stage done again.</summary>
    internal override string StageKey => Scope == ProbeScope.Sample ? "测试画质" : "编码";

    public QualityKey Key { get; }

    public ProbeScope Scope { get; }

    /// <summary>The frame rate converted to; null when the source's is kept.</summary>
    public double? Fps => _rung.Fps;

    /// <summary>What a whole-file encode has produced so far.</summary>
    public LiveProbe Live { get; } = new();

    /// <summary>Set when the task completed (the stored record: an existing Full wins over a Sample).</summary>
    public QualityRecord? Result { get; private set; }

    /// <summary>
    /// Intro and credits, left out of the VMAF and bit rate shown for this task. Only a filter: everything is measured and stored.
    /// Set on the UI thread.
    /// </summary>
    public EdgeSkip Skip
    {
        get
        {
            lock (_skipLock)
                return _skip;
        }
        set
        {
            lock (_skipLock)
                _skip = value;
            if (State == TaskState.Completed && Result is { } record)
                Message = Describe(record, value);
        }
    }

    internal static string Describe(QualityRecord record, EdgeSkip skip) =>
        $"{skip.Kbps(record):0} kbps" + (skip.Apply(record).MeanVmaf is { } v ? $" · VMAF {v:0.0}" : "");

    /// <summary>The running task for this key (any scope), if any.</summary>
    public static QualityProbeTask? Find(QualityKey key) =>
        Running.TryGetValue(key, out var task) && task.IsActive ? task : null;

    /// <summary>Whether a test or whole-file encode of this file is running (not just queued).</summary>
    public static bool IsRunning(string sha256) =>
        Running.Values.Any(t => t.Key.Sha256 == sha256 && t.ScheduledState == TaskState.Running);

    /// <summary>The queued and running tasks of this file.</summary>
    public static IReadOnlyList<QualityProbeTask> ActiveOf(string sha256) =>
        Running.Values.Where(t => t.Key.Sha256 == sha256 && t.IsActive).OrderBy(t => t.CreatedAt).ToList();

    /// <summary>The running task for this key, else a new one enqueued in <paramref name="tasks"/>.</summary>
    /// <param name="set">The caller sets the whole-file encode afterwards and then removes it from <see cref="QualityStore.Pending"/>.</param>
    public static QualityProbeTask Start(TaskCenter tasks, QualityKey key, string source, string fileName, TranscodePlan plan,
        VideoRung rung, ProbeScope scope, double duration, QualityTestSettings? sampling = null, EdgeSkip skip = default, bool set = false)
    {
        var pending = QualityStore.Default.Pending;
        if (scope == ProbeScope.Full && Find(key) is null or { Scope: ProbeScope.Full })
            pending.Put(new PendingEncode(key, source, SizeOf(source), fileName, plan, rung, duration, set, DateTimeOffset.UtcNow));
        if (Find(key) is { } running)
            return running;
        var task = new QualityProbeTask(key, source, fileName, plan, rung, scope, duration, sampling, skip);
        Running[key] = task;
        tasks.Enqueue(task);
        _ = task.Completion.ContinueWith(done =>
        {
            Running.TryRemove(new KeyValuePair<QualityKey, QualityProbeTask>(key, task));
            // A finished one that is to be set stays until that is done too.
            if (scope == ProbeScope.Full && (done.Result != TaskState.Completed || pending.Get(key) is not { Set: true }))
                pending.Remove(key);
        }, TaskScheduler.Default);
        return task;
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// <summary>The rate nearly all of the source has, else its average, from its packet times; null without them.</summary>
    private double? SourceFps()
    {
        try
        {
            if (PacketSizeStore.Default.Load(Key.Sha256) is not { Samples.Length: > 2 } data)
                return null;
            var times = data.Samples.Select(s => s.PtsMs).Order().ToList();
            return BitrateMath.MainFrameRate(times) ?? (times[^1] > times[0] ? (times.Count - 1) * 1000.0 / (times[^1] - times[0]) : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Quality", $"Could not read the packet sizes of {Path.GetFileName(_source)}: {e.Message}");
            return null;
        }
    }

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        Task<QualityRecord> Work() => QualityProbe.RunAsync(Key.Sha256, _source, _plan, _rung, Key.Crf, Key.Encoder, Scope, _duration,
            (p, text) => progress.Report(p, text), cancellationToken,
            Scope == ProbeScope.Full ? QualityStore.Default.EncodePathOf(Key) : null, _sampling, Live, SourceFps());

        QualityRecord record;
        if (Key.Encoder == ProbeEncoder.Gpu)
        {
            progress.Report(null, "排队等待 GPU…");
            record = await EditService.RunOnGpuAsync(Work, () => progress.Report(null, "等待其他 GPU 任务"), cancellationToken);
        }
        else
            record = await Work();
        Result = QualityStore.Default.Save(record);
        QualityStore.Default.DeleteOtherSamples(record);
        progress.Report(1, Describe(record, Skip));
    }
}
