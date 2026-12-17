using System.Diagnostics;
using System.Text.Json;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Tests;

// Integration: needs ffmpeg with libx264 and libvmaf on the machine; returns early without ffmpeg.
public sealed class AdoptPackagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dousha-test-" + Guid.NewGuid().ToString("N"));

    public AdoptPackagerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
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
        catch (Exception e) when (e is FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [Fact]
    public async Task Kept_full_encode_packages_into_the_worker_layout()
    {
        var clip = Path.Combine(_dir, "clip.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=20",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20",
                "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-b:a", "128k", "-shortest", clip))
            return;

        const int seg = 6;
        var audio = new AudioRendition(0, "aac", 96, 2, false, -16, -1.5);
        var plan = new TranscodePlan(seg, "ultrafast", [], [audio], [], false, false);
        var rung = new VideoRung("360-h264", "h264", 640, 360, 26, 0);
        var kept = Path.Combine(_dir, "kept", "full.mp4");
        await QualityProbe.RunAsync("sha", clip, plan, rung, 26, ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) => { },
            CancellationToken.None, kept);
        Assert.True(File.Exists(kept));

        var directory = Path.Combine(_dir, "pkg");
        var manifest = await AdoptPackager.RunAsync(
            new PackageInput("sha", "job1", clip, kept, rung, seg, [audio], [], directory), (_, _) => { }, CancellationToken.None);

        var outDir = AdoptPackager.OutDir(directory);
        Assert.True(File.Exists(Path.Combine(outDir, "video", "360-h264.mp4")));
        Assert.True(File.Exists(Path.Combine(outDir, "video", "360-h264.m3u8")));
        Assert.True(File.Exists(Path.Combine(outDir, "audio", "0.mp4")));
        Assert.True(File.Exists(Path.Combine(outDir, "audio", "0.m3u8")));
        Assert.True(File.Exists(Path.Combine(outDir, "bitrate.json")));
        Assert.True(File.Exists(Path.Combine(directory, AdoptPackager.PackageFile)));
        Assert.False(Directory.Exists(Path.Combine(directory, "seg")));

        // 20 s in 6 s segments: 4 segments (6 + 6 + 6 + 2).
        var lines = File.ReadAllLines(Path.Combine(outDir, "video", "360-h264.m3u8"));
        var segments = lines.Count(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal));
        Assert.InRange(segments, 3, 5);
        Assert.Equal("#EXT-X-ENDLIST", lines.Last(l => l.Length > 0));

        var video = Assert.Single(manifest.Video);
        Assert.Equal("360-h264", video.Id);
        Assert.Equal(640, video.Width);
        Assert.Equal(360, video.Height);
        Assert.StartsWith("avc1.", video.Codecs);
        Assert.Equal("video/360-h264.mp4", video.Key);
        Assert.Equal("video/360-h264.m3u8", video.PlaylistKey);
        Assert.Equal(24, video.FrameRate, 0.01);
        Assert.True(video.BitRate > 0);
        Assert.Equal(new FileInfo(Path.Combine(outDir, "video", "360-h264.mp4")).Length, video.Size);
        var track = Assert.Single(manifest.Audio);
        Assert.Equal(96_000, track.BitRate);
        Assert.Equal("audio/0.mp4", track.Key);
        Assert.StartsWith("mp4a.", track.Codecs);
        Assert.InRange(manifest.DurationMs, 19_500, 20_500);
        Assert.Equal("bitrate.json", manifest.BitrateKey);
        Assert.Equal("job1", manifest.JobId);
        Assert.Equal("sha", manifest.SourceSha256);

        var loaded = AdoptPackager.Load(directory);
        Assert.NotNull(loaded);
        Assert.Equal(manifest.Video[0].Codecs, loaded!.Video[0].Codecs);
        Assert.Null(AdoptPackager.Load(Path.Combine(_dir, "missing")));

        using var bitrate = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "bitrate.json")));
        Assert.Equal(1, bitrate.RootElement.GetProperty("intervalSeconds").GetInt32());
        Assert.Equal("360-h264", bitrate.RootElement.GetProperty("video")[0].GetProperty("id").GetString());
        Assert.Equal("0", bitrate.RootElement.GetProperty("audio")[0].GetProperty("id").GetString());

        // Fmp4 / SegmentMerger on the merged bytes: the video is 24 fps and 20 s without gaps.
        var bytes = File.ReadAllBytes(Path.Combine(outDir, "video", "360-h264.mp4"));
        var init = Fmp4.ReadInit(bytes);
        var samples = Fmp4.ReadSamples(bytes, init);
        Assert.InRange(samples.Count, 470, 490);
        long expected = samples[0].DecodeTime;
        foreach (var s in samples)
        {
            Assert.Equal(expected, s.DecodeTime);
            expected += s.Duration;
        }
        Assert.InRange((expected - samples[0].DecodeTime) / (double)init.Timescale, 19.5, 20.5);

        var audioBytes = File.ReadAllBytes(Path.Combine(outDir, "audio", "0.mp4"));
        var audioInit = Fmp4.ReadInit(audioBytes);
        var audioSamples = Fmp4.ReadSamples(audioBytes, audioInit);
        Assert.InRange(audioSamples.Sum(s => (double)s.Duration) / audioInit.Timescale, 19.5, 20.5);
    }

    [Fact]
    public async Task Measured_track_is_normalized_to_the_target()
    {
        var clip = Path.Combine(_dir, "quiet.mka");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20", "-c:a", "flac", clip))
            return;

        async Task<LoudnessMeasure?> Measure(string file)
        {
            var (exit, stderr) = await QualityProbe.RunToolAsync("ffmpeg.exe",
                PackageArgs.AudioAnalyze(file, new AudioRendition(0, "aac", 192, 1, true, -16, -1.5), true), null, _ => { }, CancellationToken.None);
            Assert.Equal(0, exit);
            Assert.NotNull(Loudness.ParseCopiedBytes(stderr));
            return Loudness.Parse(stderr);
        }

        var before = await Measure(clip);
        Assert.NotNull(before);
        Assert.InRange(before!.InputI, -40, -18);
        var after = Path.Combine(_dir, "normal.mka");
        Assert.True(await TryRunFfmpeg("-v", "error", "-y", "-i", clip, "-af", Loudness.ApplyFilter(-16, -1.5, before) + ",aresample=48000", "-c:a", "flac", after));
        Assert.InRange((await Measure(after))!.InputI, -16.5, -15.5);
    }

    // Two damaged AAC frames; from then on the decoder reports 19 channels and ffmpeg stops.
    private const string BadFrame1 = "bfd4a8c7f8e4b75bb15afd3d59ac9d444a755e8b71";
    private const string BadFrame2 =
        "a4e9c8049b7874d2d2dc1ed9e38262f6565c950880ea7aa925e67dd0ee3e0900816db0af92ba1ee5f04345d3dcafe769" +
        "0155220c5aac0a64cdc2901cd51c5dc440a01272a7c3ca4f9861b52a74adbc998859bb7374aba4c207d7890ded887c9f" +
        "b4bd00cc9c1a4a34079492925efac96b6d643c307b7f290aef05b5f7ae4b5e15f869276abb74ca3205be606efdfc775e" +
        "9e42c21082635d42d25d97e4d8660ccf62c2c60593f5370f56417a408671a717057576b2ba887481de9f3c79982b0161" +
        "ae5a6aa2edf5fe976d0a1fd0a71b72c96b0d49ac0fc108ddb0243baec624e4700bd3006bcbbdd0b10fb3332499c6e21c" +
        "e268e964678f473eb7b366cd055e9d8540357bf9729d5863a87575d70023ecfc";

    [Fact]
    public async Task Damaged_aac_frames_do_not_stop_the_packaging()
    {
        var clip = Path.Combine(_dir, "clip.mp4");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24:duration=24",
                "-f", "lavfi", "-i", "anoisesrc=a=0.1:r=48000:d=24",
                "-c:v", "libx264", "-preset", "ultrafast", "-g", "24", "-c:a", "aac", "-b:a", "192k", "-ac", "2", clip))
            return;
        var packets = new List<string>();
        await QualityProbe.RunToolAsync("ffprobe.exe",
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "packet=size,pos", "-of", "csv=p=0", clip], null, packets.Add, CancellationToken.None);
        var bytes = File.ReadAllBytes(clip);
        foreach (var (index, hex) in new[] { (300, BadFrame1), (301, BadFrame2) })
        {
            var parts = packets[index].Split(',');
            var (size, at) = (int.Parse(parts[0]), int.Parse(parts[1]));
            var bad = Convert.FromHexString(hex);
            Assert.True(bad.Length <= size);
            bytes.AsSpan(at, size).Clear();
            bad.CopyTo(bytes, at);
        }
        File.WriteAllBytes(clip, bytes);

        var audio = new AudioRendition(0, "aac", 192, 2, true, -16, -1.5);
        var (exit, _) = await QualityProbe.RunToolAsync("ffmpeg.exe", PackageArgs.AudioAnalyze(clip, audio, true), null, _ => { }, CancellationToken.None);
        Assert.NotEqual(0, exit);

        var directory = Path.Combine(_dir, "pkg");
        var manifest = await AdoptPackager.RunAsync(new PackageInput("sha", "job1", clip, clip, new VideoRung("180-h264", "h264", 320, 180, 26, 0), 6,
            [audio], [], directory), (_, _) => { }, CancellationToken.None);
        Assert.Equal(-16, Assert.Single(manifest.Audio).Loudness);

        // The sound after the damage is still there: the last seconds are as loud as the target.
        var tail = Path.Combine(_dir, "tail.flac");
        Assert.True(await TryRunFfmpeg("-v", "error", "-y", "-ss", "16", "-i", Path.Combine(AdoptPackager.OutDir(directory), "audio", "0.mp4"), "-c:a", "flac", tail));
        var (_, stderr) = await QualityProbe.RunToolAsync("ffmpeg.exe", PackageArgs.AudioAnalyze(tail, audio, true), null, _ => { }, CancellationToken.None);
        Assert.InRange(Loudness.Parse(stderr)!.InputI, -18, -14);
        var merged = File.ReadAllBytes(Path.Combine(AdoptPackager.OutDir(directory), "audio", "0.mp4"));
        var init = Fmp4.ReadInit(merged);
        Assert.InRange(Fmp4.ReadSamples(merged, init).Sum(s => (double)s.Duration) / init.Timescale, 23.8, 24.2);
    }

    [Fact]
    public async Task Probe_reads_titles_of_any_language()
    {
        var clip = Path.Combine(_dir, "title.mka");
        string[] titles = ["简体中文字", "中文（简体）", "日本語", "Français"];
        var args = new List<string> { "-v", "error", "-y", "-f", "lavfi", "-i", "sine=duration=1" };
        for (var i = 0; i < titles.Length; i++)
            args.AddRange(["-map", "0:a", $"-metadata:s:a:{i}", "title=" + titles[i]]);
        if (!await TryRunFfmpeg([.. args, "-c:a", "flac", clip]))
            return;
        Assert.Equal(titles, (await PackageProbe.RunAsync(clip, CancellationToken.None)).Audio.Select(a => a.Title));
    }

    [Fact]
    public void Probe_parse_matches_the_worker()
    {
        var json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"avg_frame_rate":"24000/1001","disposition":{"default":1,"attached_pic":0}},
              {"index":1,"codec_type":"audio","codec_name":"aac","channels":6,"tags":{"language":"jpn","BPS-eng":"640000"},"disposition":{"default":1}},
              {"index":2,"codec_type":"video","codec_name":"mjpeg","disposition":{"attached_pic":1}},
              {"index":3,"codec_type":"subtitle","codec_name":"subrip","tags":{"language":"und","title":"x"},"disposition":{"forced":1}}
            ],"format":{"duration":"61.5"}}
            """;
        var probe = PackageProbe.Parse(json);
        Assert.Equal(61.5, probe.DurationSeconds);
        Assert.Equal(0, probe.Video!.Index);
        Assert.Equal(24000.0 / 1001, probe.Video.FrameRate, 5);
        var audio = Assert.Single(probe.Audio);
        Assert.Equal("jpn", audio.Language);
        Assert.Equal(640000, audio.BitRate);
        Assert.True(audio.IsDefault);
        var subtitle = Assert.Single(probe.Subtitles);
        Assert.Null(subtitle.Language);
        Assert.True(subtitle.IsForced);
    }

    [Fact]
    public async Task Missing_inputs_are_reported()
    {
        var input = new PackageInput("sha", "job", Path.Combine(_dir, "no-source.mkv"), Path.Combine(_dir, "no-encode.mp4"),
            new VideoRung("360-h264", "h264", 640, 360, 26, 0), 6, [], [], Path.Combine(_dir, "pkg"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => AdoptPackager.RunAsync(input, (_, _) => { }, CancellationToken.None));
        Assert.Contains("整片编码文件不存在", e.Message);
    }
}
