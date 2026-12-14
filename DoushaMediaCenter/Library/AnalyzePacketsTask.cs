using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Reads every packet of the main video stream and all audio tracks in one pass: measures each stream's bit rate,
/// checks whether the video's frame timing varies and collects every video packet's size on the way.
/// </summary>
public sealed class AnalyzePacketsTask(MetadataGroup job) : TrackedTask(TaskKind.Analyze, "分析数据包")
{
    /// <summary>Frames idet looks at, and the interlaced share from which the picture is treated as interlaced.</summary>
    private const int InterlaceSampleFrames = 500;
    private const double InterlacedThreshold = 0.02;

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
            p => progress.Report(p, p is { } v ? $"{v:P0}" : null), cancellationToken, job.LivePackets);
        job.VideoPackets = result.VideoPackets;
        foreach (var (stream, measure) in result.Streams)
            job.Measures[stream] = measure;
        job.IsVariableFrameRate = result.IsVariableFrameRate;

        // Broadcast streams are often flagged interlaced while carrying progressive pictures; sample with idet.
        if (probe.Video is { MayBeInterlaced: true } interlacedVideo)
        {
            progress.Report(null, "检测隔行扫描…");
            var share = await Ffmpeg.InterlacedShareAsync(job.FilePath, interlacedVideo.StreamIndex, (probe.Duration ?? 0) * 0.1, InterlaceSampleFrames, cancellationToken);
            job.IsInterlaced = share is { } s ? s >= InterlacedThreshold : true;
        }
        else if (probe.Video != null)
            job.IsInterlaced = false;

        progress.Report(1, $"{streams.Count} 条流" + result.IsVariableFrameRate switch
        {
            true => " · 可变帧率",
            false => " · 恒定帧率",
            null => "",
        } + (job.IsInterlaced == true ? " · 隔行" : "") +
            (result.VideoPackets is { } vp ? $" · {vp.Samples.Length} 帧" : ""));
    }
}
