using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Measures one stream's average bit rate from its packets, for files that do not declare it.</summary>
public sealed class MeasureBitRateTask(MetadataGroup job, int streamIndex, string stream)
    : TrackedTask(TaskKind.BitRate, $"计算码率 · {stream}")
{
    private readonly long _size = new FileInfo(job.FilePath).Length;

    /// <summary>Reads the whole file, so it also holds the disk.</summary>
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(job.FilePath), ResourcePools.Ffprobe];

    public override double Weight => _size;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "统计数据包…");
        var bitRate = await Ffprobe.MeasureBitRateAsync(job.FilePath, streamIndex, job.Probe?.Duration,
            p => progress.Report(p, p is { } v ? $"{v:P0}" : null), cancellationToken);
        job.MeasuredBitRates[streamIndex] = bitRate;
        progress.Report(1, $"{bitRate / 1000.0:0.#} kbps");
    }
}
