using System.ComponentModel;
using System.Diagnostics;

namespace DoushaMediaEditor.Tests;

/// <summary>On generated clips; they pass without doing anything where ffmpeg is missing.</summary>
public sealed class MediaTracksTests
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

    /// <summary>Two audio tracks, a subtitle, three chapters, a cover, and in Matroska a font.</summary>
    private static async Task<string?> MakeAsync(TempDirectory t, string extension)
    {
        var dir = t.Directory;
        File.WriteAllText(Path.Combine(dir, "c.txt"), ";FFMETADATA1\ntitle=Film\n" + string.Concat(Enumerable.Range(0, 3).Select(i =>
            $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={i * 1000}\nEND={(i + 1) * 1000}\ntitle=第{i + 1}章\\=\\;x\n")));
        File.WriteAllText(Path.Combine(dir, "s.srt"), "1\n00:00:01,000 --> 00:00:02,000\nhi\n");
        File.WriteAllText(Path.Combine(dir, "f.ttf"), "font");
        if (await RunAsync("ffmpeg", dir, "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x240:d=0.1", "-frames:v", "1", "cover.jpg") == null)
            return null;
        string[] common = ["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24:d=3", "-f", "lavfi", "-i", "sine=d=3",
            "-f", "lavfi", "-i", "sine=600:d=3", "-i", "s.srt", "-i", "c.txt"];
        string[] streams = ["-map", "0", "-map", "1", "-map", "2", "-map", "3", "-map_metadata", "4", "-map_chapters", "4",
            "-c:v:0", "libx264", "-c:a", "aac", "-metadata:s:a:0", "language=jpn", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=Com"];
        string[] extra = extension == ".mkv"
            ? ["-c:s", "srt", "-attach", "f.ttf", "-metadata:s:t:0", "mimetype=font/ttf", "-metadata:s:t:0", "filename=f.ttf",
                "-attach", "cover.jpg", "-metadata:s:t:1", "mimetype=image/jpeg", "-metadata:s:t:1", "filename=cover.jpg"]
            : ["-map", "5", "-c:s", "mov_text", "-c:v:1", "copy", "-disposition:v:1", "attached_pic"];
        string[] cover = extension == ".mkv" ? [] : ["-i", "cover.jpg"];
        await RunAsync("ffmpeg", dir, [.. common, .. cover, .. streams, .. extra, "a" + extension]);
        return Path.Combine(dir, "a" + extension);
    }

    private static async Task<string> PacketsAsync(string path, string stream) =>
        (await RunAsync("ffprobe", Path.GetDirectoryName(path)!, "-v", "error", "-select_streams", stream, "-show_entries",
            "packet=pts_time,size,flags", "-of", "csv=p=0", path))!;

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task Unticked_tracks_are_dropped_and_the_rest_is_unchanged(string extension)
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, extension) is not { } file)
            return;
        var tracks = await MediaTracks.ReadAsync(file, CancellationToken.None);
        Assert.Single(tracks.Covers);
        Assert.Equal(["第1章=;x", "第2章=;x", "第3章=;x"], tracks.Chapters.Select(c => c.Title));
        Assert.Equal(2, tracks.Audio.Count);
        var (video, second, subtitle) = (await PacketsAsync(file, "v:0"), await PacketsAsync(file, "a:1"), await PacketsAsync(file, "s:0"));
        var replacing = 0;

        // Cover kept; the second chapter and the first audio track go.
        await tracks.SaveAsync(file, tracks.Covers.Select(c => c.StreamIndex).ToHashSet(), new HashSet<int> { 0, 2 },
            new HashSet<int> { tracks.Audio[1].StreamIndex }, Path.Combine(t.Directory, "work"), null, () => replacing++, CancellationToken.None);
        var after = await MediaTracks.ReadAsync(file, CancellationToken.None);
        Assert.Equal(1, replacing);
        Assert.Equal((320, 240), (after.Covers.Single().Width, after.Covers.Single().Height));
        Assert.Equal([("第1章=;x", 0.0), ("第3章=;x", 2.0)], after.Chapters.Select(c => (c.Title!, c.StartSeconds)));
        Assert.Equal("eng", after.Audio.Single().Language);
        Assert.Equal(video, await PacketsAsync(file, "v:0"));
        Assert.Equal(second, await PacketsAsync(file, "a:0"));
        if (extension == ".mkv")
        {
            Assert.Equal(subtitle, await PacketsAsync(file, "s:0"));
            Assert.Equal("cover.jpg", after.Covers[0].FileName);
            Assert.Contains("f.ttf", await RunAsync("ffprobe", t.Directory, "-v", "error", "-select_streams", "t", "-show_entries", "stream_tags=filename", file));
        }
        Assert.Empty(Directory.GetFiles(t.Directory, "*.part"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(t.Directory, "work", "tracks")));

        // Then everything that can be dropped.
        var none = new HashSet<int>();
        await after.SaveAsync(file, none, none, none, Path.Combine(t.Directory, "work"), null, null, CancellationToken.None);
        var last = await MediaTracks.ReadAsync(file, CancellationToken.None);
        Assert.Equal((0, 0, 0), (last.Covers.Count, last.Chapters.Count, last.Audio.Count));
        Assert.Equal(video, await PacketsAsync(file, "v:0"));
    }

    [Fact]
    public async Task A_cancelled_or_failed_save_leaves_the_original()
    {
        using var t = new TempDirectory();
        if (await MakeAsync(t, ".mkv") is not { } file)
            return;
        var tracks = await MediaTracks.ReadAsync(file, CancellationToken.None);
        var original = File.ReadAllBytes(file);
        var none = new HashSet<int>();
        var work = Path.Combine(t.Directory, "work");
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tracks.SaveAsync(file, none, none, none, work, _ => cts.Cancel(), null, cts.Token));
        Assert.Equal(original, File.ReadAllBytes(file));
        // Held by another program: it cannot be replaced.
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<Exception>(() => tracks.SaveAsync(file, none, none, none, work, null, null, CancellationToken.None));
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.Empty(Directory.GetFiles(t.Directory, "*.part"));
    }

    [Fact]
    public void Chapter_text_is_escaped()
    {
        Assert.Equal(";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=5\nEND=9\ntitle=a\\=b\\;c\\#d\\\\e\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=9\nEND=10\n",
            MediaTracks.ChapterText([new(0, "1/1000", 5, 9, 0.005, @"a=b;c#d\e"), new(1, "1/1000", 9, 10, 0.009, null)]));
    }
}
