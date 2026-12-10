using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Reads the file's streams with ffprobe (header only, fast). For media files it adds a bit-rate measurement for
/// each stream the file does not declare one for, and the save step after them.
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
            progress.Report(1, "不是音视频文件");
            return;
        }
        job.Probe = result;

        // The video stream is always read frame by frame (variable frame rate check); audio only to fill a bit rate.
        var measure = new[] { result.Video }.OfType<VideoStreamInfo>()
            .Select(v => (v.StreamIndex, IsVideo: true, Title: "分析视频帧"))
            .Concat(result.Audio.Where(a => a.BitRate == null).Select(a => (a.StreamIndex, IsVideo: false, Title: $"计算码率 · 音轨 {a.TrackIndex}")))
            .Select(s => (TrackedTask)job.Add(new AnalyzeStreamTask(job, s.StreamIndex, s.IsVideo, s.Title)))
            .ToList();
        var save = new SaveMediaInfoTask(job);
        if (job.Hash != null)
            save.After(job.Hash);
        save.After([.. measure]);
        job.Add(save);

        progress.Report(1, $"{(result.Video != null ? 1 : 0)} 视频 · {result.Audio.Count} 音频 · {result.Covers.Count} 封面" +
                           (measure.Count > 0 ? $" · {measure.Count} 条流需读取数据包" : ""));
    }
}
