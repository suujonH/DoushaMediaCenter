using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Writes the probed streams, with measured bit rates and defaults filled in, to MediaInfo/AudioInfo.</summary>
public sealed class SaveMediaInfoTask(MetadataGroup job) : TrackedTask(TaskKind.Save, "保存")
{
    protected internal override Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        var sha256 = job.Sha256 ?? throw new InvalidOperationException("No hash");
        var probe = job.Probe ?? throw new InvalidOperationException("Not probed");
        var measured = job.Measures;

        var result = probe with
        {
            Video = probe.Video is { } v
                ? v with
                {
                    BitRate = measured.TryGetValue(v.StreamIndex, out var vm) ? vm.BitRate : null,
                    Rotation = v.Rotation ?? 0,
                    IsVariableFrameRate = job.IsVariableFrameRate,
                    IsInterlaced = job.IsInterlaced,
                }
                : null,
            Audio = probe.Audio.Select(a => a with
            {
                BitRate = measured.TryGetValue(a.StreamIndex, out var am) ? am.BitRate : null,
                Duration = measured.TryGetValue(a.StreamIndex, out var ad) ? ad.Duration : null,
                ChannelLayout = a.ChannelLayout ?? $"{a.Channels} channels",
            }).ToList(),
        };
        job.Store.MediaInfo.Replace(sha256, result);
        if (job.VideoPackets is { } packets)
        {
            try
            {
                job.Store.Packets.Save(sha256, packets);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning("Packets", $"Could not save packet sizes of {sha256[..12]}…: {e.Message}");
            }
        }

        var parts = new[] { result.Video }.OfType<VideoStreamInfo>().Select(v =>
                $"{v.Codec} {v.Width}×{v.Height}" +
                (v.FrameRateNum is { } num && v.FrameRateDen is { } den ? $" {(double)num / den:0.###} fps" : "") +
                (v.IsVariableFrameRate == true ? " VFR" : "") +
                (v.IsInterlaced == true ? " 隔行" : "") +
                (v.IsHdr ? " HDR" : "") +
                (v.BitRate is { } b ? $" {b / 1e6:0.##} Mbps" : ""))
            .Concat(result.Audio.Select(a => $"{a.Codec} {a.ChannelLayout}" + (a.BitRate is { } b ? $" {b / 1000:0} kbps" : "")))
            .Concat(new[] { result.Image }.OfType<ImageFileInfo>().Select(i =>
                $"{i.Format} {i.Width}×{i.Height}" + (i.FrameCount > 1 ? $" {i.FrameCount} 帧" : "")))
            .Concat(result.Subtitles is { Count: > 0 } subs ? [$"{subs.Count} 字幕"] : [])
            .Concat(result.Covers.Count > 0 ? [$"{result.Covers.Count} 封面"] : []);
        progress.Report(1, string.Join(" · ", parts) is { Length: > 0 } text ? text : "没有可记录的内容");
        return Task.CompletedTask;
    }
}
