using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Reads a file's video/audio streams with ffprobe and records them in MediaInfo/AudioInfo.</summary>
public sealed class ProbeMediaTask(string path, string sha256, MediaInfoStore store)
    : TrackedTask(TaskKind.Probe, Path.GetFileName(path))
{
    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "读取流信息…");
        var result = await Ffprobe.ProbeAsync(path, cancellationToken);
        if (result == null)
        {
            // Not an error: e.g. a script or document dropped by accident.
            Log.Info("Probe", $"Not a media file: {path}");
            progress.Report(1, "不是音视频文件");
            return;
        }

        store.Replace(sha256, result);
        var parts = result.Video.Where(v => !v.IsImage).Select(v =>
                $"{v.Codec} {v.Width}×{v.Height}" +
                (v.FrameRateNum is { } num && v.FrameRateDen is { } den ? $" {(double)num / den:0.###} fps" : ""))
            .Concat(result.Audio.Select(a => $"{a.Codec} {a.ChannelLayout ?? $"{a.Channels} ch"}"));
        progress.Report(1, string.Join(" · ", parts) is { Length: > 0 } text ? text : "没有音视频流");
    }
}
