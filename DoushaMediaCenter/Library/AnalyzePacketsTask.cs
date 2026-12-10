using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Reads every packet of the main video stream and all audio tracks in one pass: measures each stream's bit rate
/// and checks whether the video's frame timing varies.
/// </summary>
public sealed class AnalyzePacketsTask(MetadataGroup job) : TrackedTask(TaskKind.Analyze, "分析数据包")
{
    private readonly long _size = new FileInfo(job.FilePath).Length;

    /// <summary>Reads the whole file, so it also holds the disk.</summary>
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Disk(job.FilePath), ResourcePools.Ffprobe];

    public override double Weight => _size;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var probe = job.Probe ?? throw new InvalidOperationException("Not probed");
        var streams = probe.Audio.Select(a => a.StreamIndex).ToList();
        if (probe.Video is { } video)
            streams.Add(video.StreamIndex);

        progress.Report(null, "读取数据包…");
        var result = await Ffprobe.AnalyzePacketsAsync(job.FilePath, streams, probe.Video?.StreamIndex, probe.Duration,
            p => progress.Report(p, p is { } v ? $"{v:P0}" : null), cancellationToken);
        foreach (var (stream, measure) in result.Streams)
            job.Measures[stream] = measure;
        job.IsVariableFrameRate = result.IsVariableFrameRate;
        progress.Report(1, $"{streams.Count} 条流" + result.IsVariableFrameRate switch
        {
            true => " · 可变帧率",
            false => " · 恒定帧率",
            null => "",
        });
    }
}
