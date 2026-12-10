using System.Diagnostics;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>A generated clip goes through ffprobe, the packet analysis and resource.db into a plan.</summary>
public sealed class ProbeToPlanTests
{
    [Fact]
    public async Task Generated_clip_is_planned_from_its_recorded_info()
    {
        using var db = new TestDatabase();
        var clip = Path.Combine(db.Directory, "clip.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=24:duration=3",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=3:sample_rate=48000",
                "-f", "lavfi", "-i", "sine=frequency=220:duration=3:sample_rate=48000",
                "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "1500k",
                "-c:a", "aac", "-b:a:0", "96k", "-ac:a:0", "2", "-b:a:1", "64k", "-ac:a:1", "1", clip))
            return;  // no ffmpeg on this machine

        var probe = await Ffprobe.ProbeAsync(clip, CancellationToken.None);
        Assert.NotNull(probe?.Video);
        var streams = probe!.Audio.Select(a => a.StreamIndex).Append(probe.Video!.StreamIndex).ToList();
        var packets = await Ffprobe.AnalyzePacketsAsync(clip, streams, probe.Video.StreamIndex, probe.Duration, _ => { }, CancellationToken.None);
        var result = probe with
        {
            Video = probe.Video with { BitRate = packets.Streams[probe.Video.StreamIndex].BitRate, IsVariableFrameRate = packets.IsVariableFrameRate ?? false, Rotation = 0 },
            Audio = probe.Audio.Select(a => a with
            {
                BitRate = packets.Streams[a.StreamIndex].BitRate,
                Duration = packets.Streams[a.StreamIndex].Duration,
                ChannelLayout = a.ChannelLayout ?? $"{a.Channels} channels",
            }).ToList(),
        };
        var sha = new string('e', 64);
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/x-matroska', 1)",
            ("$sha", sha), ("$size", new FileInfo(clip).Length));
        var media = new MediaInfoStore(db.Database);
        media.Replace(sha, result);

        var source = media.LoadSource(sha)!;
        Assert.Equal((1280, 720), (source.Width, source.Height));
        Assert.Equal(2, source.Audio.Count);

        var plan = TranscodePlanner.Plan(source, new TranscodePreset { AudioKbps = 192 }, new AudioSettings());
        Assert.Equal(["720-h265", "480-h265", "240-h265"], plan.Video.Select(v => v.Id));
        var sourceKbps = (int)(source.BitRate / 1000);
        Assert.All(plan.Video, v => Assert.True(v.MaxKbps <= sourceKbps));
        // 96k stereo and 64k mono sources: the output never exceeds them.
        Assert.True(plan.Audio[0].Kbps <= source.Audio[0].BitRate / 1000 && plan.Audio[0].Channels == 2);
        Assert.True(plan.Audio[1].Kbps <= source.Audio[1].BitRate / 1000 && plan.Audio[1].Channels == 1);
    }

    private static async Task<bool> TryRunFfmpeg(params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe")) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
