using System.ComponentModel;
using System.Diagnostics;

namespace DoushaMediaEditor.Tests;

/// <summary>On generated clips; they pass without doing anything where ffmpeg is missing.</summary>
public sealed class VideoMergeTests
{
    private static async Task<string?> RunAsync(string tool, string directory, params string[] args)
    {
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await error);
            return output;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static async Task<MergeSource?> MakeAsync(TempDirectory t, string name, string size = "320x180", string seconds = "2", params string[] codec)
    {
        File.WriteAllText(Path.Combine(t.Directory, "s.srt"), "1\n00:00:00,500 --> 00:00:01,000\n" + name + "\n");
        string[] video = codec.Length > 0 ? codec : ["-c:v", "libx264"];
        return await RunAsync("ffmpeg", t.Directory, ["-v", "error", "-f", "lavfi", "-i", $"testsrc2=s={size}:r=24:d={seconds}",
            "-f", "lavfi", "-i", $"sine=d={seconds}", "-i", "s.srt", "-map", "0", "-map", "1", "-map", "2", .. video, "-pix_fmt", "yuv420p", "-c:a", "aac",
            "-c:s", name.EndsWith(".mp4") ? "mov_text" : "srt", "-metadata:s:a:0", "language=jpn", name]) == null
            ? null : await VideoMerge.ReadAsync(Path.Combine(t.Directory, name), CancellationToken.None);
    }

    private static async Task<string[]> FramesAsync(string path) =>
        (await RunAsync("ffmpeg", Path.GetDirectoryName(path)!, "-v", "error", "-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5", "-"))!
        .Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')[^1].Trim()).ToArray();

    private static Task MergeAsync(TempDirectory t, string output, params MergeSource[] sources) =>
        VideoMerge.MergeAsync(sources, output, Path.Combine(t.Directory, "work"), null, CancellationToken.None);

    [Theory]
    [InlineData(".mkv", "libx264")]
    [InlineData(".mp4", "libx264")]
    [InlineData(".mkv", "libx265")]
    [InlineData(".mp4", "libx265")]
    public async Task Files_are_joined_unchanged_with_a_chapter_each(string extension, string encoder)
    {
        using var t = new TempDirectory();
        // The second one is encoded with other parameters, so its headers differ.
        string[] other = encoder == "libx264" ? ["-c:v", encoder, "-bf", "0", "-refs", "1", "-coder", "0", "-crf", "30"]
            : ["-c:v", encoder, "-x265-params", "log-level=error:ctu=32:bframes=0:crf=30"];
        string[] plain = encoder == "libx264" ? ["-c:v", encoder] : ["-c:v", encoder, "-x265-params", "log-level=error"];
        if (await MakeAsync(t, "第1集 it's" + extension, seconds: "2", codec: plain) is not { } a)
            return;
        var b = (await MakeAsync(t, "b" + extension, seconds: "3", codec: other))!;
        var c = (await MakeAsync(t, "c" + extension, seconds: "1", codec: plain))!;
        MergeSource[] all = [a, b, c];
        Assert.Null(VideoMerge.Problem(all));
        Assert.Null(VideoMerge.Notice(all));
        Assert.Equal(extension, VideoMerge.ExtensionFor(all));
        var output = Path.Combine(t.Directory, "out" + extension);

        await MergeAsync(t, output, all);

        var merged = await MediaTracks.ReadAsync(output, CancellationToken.None);
        Assert.Equal(["第1集 it's", "b", "c"], merged.Chapters.Select(x => x.Title));
        Assert.Equal(a.Duration, merged.Chapters[1].StartSeconds, 0.01);
        Assert.Equal(a.Duration + b.Duration, merged.Chapters[2].StartSeconds, 0.01);
        Assert.Equal("jpn", merged.Audio.Single().Language);
        var frames = new List<string>();
        foreach (var s in all)
            frames.AddRange(await FramesAsync(s.Path));
        Assert.Equal(frames, await FramesAsync(output));
        Assert.Single((await VideoMerge.ReadAsync(output, CancellationToken.None)).Of("subtitle"));
        Assert.Empty(Directory.GetFiles(t.Directory, "*.part"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(t.Directory, "work", "merge")));
    }

    private static async Task<double[]> TimesAsync(string path, string stream) =>
        [.. (await RunAsync("ffprobe", Path.GetDirectoryName(path)!, "-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time", "-of", "csv=p=0", path))!
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => double.Parse(l.Trim().Trim(','), System.Globalization.CultureInfo.InvariantCulture)).Order()];

    [Theory]
    [InlineData("a.mkv", "30", "b.mkv", "60")]
    [InlineData("a.mp4", "30", "b.mp4", "60")]
    [InlineData("a.mp4", "30", "b.mp4", "24")]
    [InlineData("a.mp4", "24", "b.mp4", "30000/1001")]
    [InlineData("a.mp4", "60000/1001", "b.mkv", "25")]
    public async Task Files_of_different_frame_rates_keep_their_times(string first, string firstRate, string second, string secondRate)
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, first, codec: ["-c:v", "libx264", "-r", firstRate]) is not { } a)
            return;
        var b = (await MakeAsync(t, second, seconds: "3", codec: ["-c:v", "libx264", "-r", secondRate]))!;
        Assert.Equal(Rate(firstRate), a.FrameRate, 0.01);
        Assert.Equal(Rate(secondRate), b.FrameRate, 0.01);
        var output = Path.Combine(t.Directory, "out" + VideoMerge.ExtensionFor([a, b]));
        await MergeAsync(t, output, a, b);
        foreach (var stream in new[] { "v:0", "a:0" })
        {
            var expected = (await TimesAsync(a.Path, stream)).Concat((await TimesAsync(b.Path, stream)).Select(x => x + a.Duration)).ToArray();
            var times = await TimesAsync(output, stream);
            Assert.Equal(expected.Length, times.Length);
            Assert.All(expected.Zip(times), p => Assert.Equal(p.First, p.Second, 0.05));  // one audio packet may move at the join
        }

        static double Rate(string text) => text.EndsWith("/1001") ? double.Parse(text[..^5]) / 1001 : double.Parse(text);
    }

    [Fact]
    public void The_common_timescale_holds_every_time()
    {
        Assert.Equal(61440, VideoMerge.CommonTimescale(["1/15360", "1/12288"]));
        Assert.Equal(30000, VideoMerge.CommonTimescale(["1/30000", "1/30000"]));
        Assert.Equal(90000, VideoMerge.CommonTimescale(["1/10000019", "1/30011"]));
    }

    [Fact]
    public async Task Other_resolutions_and_codecs_are_refused()
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, "a.mkv") is not { } a)
            return;
        var small = (await MakeAsync(t, "small.mkv", "160x90"))!;
        var hevc = (await MakeAsync(t, "hevc.mkv", codec: ["-c:v", "libx265", "-x265-params", "log-level=error"]))!;

        Assert.StartsWith("分辨率不同，暂时不能输出", VideoMerge.Problem([a, small]));
        Assert.StartsWith("视频编码不同", VideoMerge.Problem([a, hevc]));
        Assert.NotNull(VideoMerge.Problem([a]));
        var output = Path.Combine(t.Directory, "out.mkv");
        await Assert.ThrowsAsync<InvalidOperationException>(() => MergeAsync(t, output, a, small));
        Assert.False(File.Exists(output));
        // Never over one of the sources.
        var b = (await MakeAsync(t, "b.mkv"))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => MergeAsync(t, b.Path, a, b));
    }

    [Fact]
    public async Task Subtitles_that_do_not_match_are_left_out_with_a_notice()
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, "a.mkv") is not { } a)
            return;
        await RunAsync("ffmpeg", t.Directory, "-v", "error", "-i", "a.mkv", "-map", "0:v", "-map", "0:a", "-c", "copy", "bare.mkv");
        var bare = await VideoMerge.ReadAsync(Path.Combine(t.Directory, "bare.mkv"), CancellationToken.None);
        Assert.Null(VideoMerge.Problem([a, bare]));
        Assert.NotNull(VideoMerge.Notice([a, bare]));
        var output = Path.Combine(t.Directory, "out.mkv");
        await MergeAsync(t, output, a, bare);
        Assert.Empty((await VideoMerge.ReadAsync(output, CancellationToken.None)).Of("subtitle"));
    }

    [Fact]
    public async Task A_cancelled_merge_leaves_nothing()
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, "a.mkv") is not { } a)
            return;
        var b = (await MakeAsync(t, "b.mkv"))!;
        using var cts = new CancellationTokenSource();
        var output = Path.Combine(t.Directory, "out.mkv");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VideoMerge.MergeAsync([a, b], output, Path.Combine(t.Directory, "work"), _ => cts.Cancel(), cts.Token));
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(t.Directory, "*.part"));
    }
}
