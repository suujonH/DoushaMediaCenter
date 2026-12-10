using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Reads all packets of one stream. The main video stream always gets this, for its frame timing (variable frame
/// rate or not) and its bit rate if undeclared; audio tracks only when the file declares no bit rate.
/// </summary>
public sealed class AnalyzeStreamTask(MetadataGroup job, int streamIndex, bool isVideo, string title)
    : TrackedTask(isVideo ? TaskKind.Analyze : TaskKind.BitRate, title)
{
    private readonly long _size = new FileInfo(job.FilePath).Length;

    /// <summary>Reads the whole file, so it also holds the disk.</summary>
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(job.FilePath), ResourcePools.Ffprobe];

    public override double Weight => _size;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "读取数据包…");
        var result = await Ffprobe.AnalyzeStreamAsync(job.FilePath, streamIndex, isVideo, job.Probe?.Duration,
            p => progress.Report(p, p is { } v ? $"{v:P0}" : null), cancellationToken);
        job.MeasuredBitRates[streamIndex] = result.BitRate;
        if (isVideo)
            job.IsVariableFrameRate = result.IsVariableFrameRate;
        progress.Report(1, $"{result.BitRate / 1000.0:0.#} kbps" +
                           (isVideo ? result.IsVariableFrameRate ? " · 可变帧率" : " · 恒定帧率" : ""));
    }
}
