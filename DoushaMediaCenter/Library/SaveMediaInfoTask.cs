using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Writes the probed streams, with measured bit rates and defaults filled in, to MediaInfo/AudioInfo.</summary>
public sealed class SaveMediaInfoTask(MetadataGroup job) : TrackedTask(TaskKind.Save, "保存")
{
    protected internal override Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var sha256 = job.Sha256 ?? throw new InvalidOperationException("No hash");
        var probe = job.Probe ?? throw new InvalidOperationException("Not probed");
        var measured = job.MeasuredBitRates;

        var result = probe with
        {
            Video = probe.Video is { } v
                ? v with
                {
                    BitRate = v.BitRate ?? (measured.TryGetValue(v.StreamIndex, out var vb) ? vb : null),
                    Rotation = v.Rotation ?? 0,
                    IsVariableFrameRate = job.IsVariableFrameRate,
                }
                : null,
            Audio = probe.Audio.Select(a => a with
            {
                BitRate = a.BitRate ?? (measured.TryGetValue(a.StreamIndex, out var ab) ? ab : null),
                ChannelLayout = a.ChannelLayout ?? $"{a.Channels} channels",
            }).ToList(),
        };
        job.Store.MediaInfo.Replace(sha256, result);

        var parts = new[] { result.Video }.OfType<VideoStreamInfo>().Select(v =>
                $"{v.Codec} {v.Width}×{v.Height}" +
                (v.FrameRateNum is { } num && v.FrameRateDen is { } den ? $" {(double)num / den:0.###} fps" : "") +
                (v.IsVariableFrameRate == true ? " VFR" : "") +
                (v.BitRate is { } b ? $" {b / 1e6:0.##} Mbps" : ""))
            .Concat(result.Audio.Select(a => $"{a.Codec} {a.ChannelLayout}" + (a.BitRate is { } b ? $" {b / 1000:0} kbps" : "")))
            .Concat(result.Covers.Count > 0 ? [$"{result.Covers.Count} 封面"] : []);
        progress.Report(1, string.Join(" · ", parts) is { Length: > 0 } text ? text : "没有音视频流");
        return Task.CompletedTask;
    }
}
