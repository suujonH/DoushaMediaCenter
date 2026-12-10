using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Reads the file's streams with ffprobe (header only, fast). For media files it adds the packet analysis and the
/// save step after it.
/// </summary>
public sealed class ProbeMediaTask(MetadataGroup job) : TrackedTask(TaskKind.Probe, "读取流信息")
{
    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Ffprobe];

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "读取中…");
        var result = await Ffprobe.ProbeAsync(job.FilePath, cancellationToken);
        if (result == null)
        {
            // Not an error: e.g. a script or document dropped by accident.
            Log.Info("Probe", $"Not a media file: {job.FilePath}");
            progress.Report(1, "不是音视频或图片文件");
            return;
        }
        if (result.Image is { } image)
        {
            // Images are small: count frames here (more than 1 = animated) instead of a packet analysis.
            progress.Report(null, "统计帧数…");
            var frames = await Ffprobe.CountFramesAsync(job.FilePath, image.StreamIndex, cancellationToken);
            result = result with { Image = image with { FrameCount = frames } };
        }
        job.Probe = result;

        // Bit rates are always measured from packets; one pass covers the video and every audio track.
        var save = new SaveMediaInfoTask(job);
        if (job.Hash != null)
            save.After(job.Hash);
        if (result.Video != null || result.Audio.Count > 0)
            save.After(job.Add(new AnalyzePacketsTask(job)));
        job.Add(save);
        if (result.Covers.Count > 0)
        {
            // After the save: the video's MediaInfo row must exist to receive the default cover.
            var extract = new ExtractPicturesTask(job);
            extract.After(save);
            job.Add(extract);
        }

        if (result.Image != null)
        {
            progress.Report(1, "图片");
            return;
        }
        progress.Report(1, $"{(result.Video != null ? 1 : 0)} 视频 · {result.Audio.Count} 音频 · {result.Subtitles?.Count ?? 0} 字幕 · {result.Covers.Count} 封面");
    }
}
