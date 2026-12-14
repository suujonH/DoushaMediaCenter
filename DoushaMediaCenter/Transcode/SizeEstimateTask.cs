using System.Collections.Concurrent;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Estimates a video's output size for the default rung from a short sample. Runs one at a time (the encoder pool) and
/// takes the same GPU slot as the editing tasks.
/// </summary>
public sealed class SizeEstimateTask : TrackedTask
{
    private static readonly ConcurrentDictionary<string, SizeEstimateTask> Running = new();

    private readonly string _source;
    private readonly TranscodePlan _plan;
    private readonly VideoRung _rung;
    private readonly double _duration;

    private SizeEstimateTask(string sha256, string source, string fileName, TranscodePlan plan, VideoRung rung, double duration)
        : base(TaskKind.Encode, "估算体积 · " + fileName)
    {
        Sha256 = sha256;
        _source = source;
        _plan = plan;
        _rung = rung;
        _duration = duration;
    }

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Encoder];

    public string Sha256 { get; }

    /// <summary>Set when the task completed.</summary>
    public SizeEstimate? Result { get; private set; }

    /// <summary>The running task for this hash, else a new one enqueued in <paramref name="tasks"/>.</summary>
    public static SizeEstimateTask Start(TaskCenter tasks, string sha256, string source, string fileName, TranscodePlan plan,
        VideoRung rung, double duration)
    {
        if (Running.TryGetValue(sha256, out var running) && running.IsActive)
            return running;
        var task = new SizeEstimateTask(sha256, source, fileName, plan, rung, duration);
        Running[sha256] = task;
        tasks.Enqueue(task);
        _ = task.Completion.ContinueWith(_ => Running.TryRemove(new KeyValuePair<string, SizeEstimateTask>(sha256, task)),
            TaskScheduler.Default);
        return task;
    }

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "排队等待 GPU…");
        var result = await EditService.RunOnGpuAsync(
            () => SizeEstimator.Default.EstimateAsync(Sha256, _source, _plan, _rung, _duration,
                p => progress.Report(p, $"{p:P0}"), cancellationToken),
            () => progress.Report(null, "等待其他 GPU 任务"), cancellationToken);
        Result = result;
        progress.Report(1, $"{result.Label} · {string.Join(" / ", result.Points.Select(p => Size.Format(p.EstBytes)))}");
    }
}
