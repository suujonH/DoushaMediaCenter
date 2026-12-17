using System.Diagnostics;
using System.Globalization;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>A whole-file encode goes on after a crash and ends up as if it had never stopped.</summary>
public sealed class EncodeResumeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dousha-resume").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static readonly TranscodePlan Plan = new(6, "ultrafast", [], [], [], false, false);

    private static VideoRung Rung(string codec) => new("360-" + codec, codec, 640, 360, 30, 0);

    private async Task<string?> ClipAsync(double videoStart)
    {
        var clip = Path.Combine(_dir, "clip.mkv");
        try
        {
            var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe", ["-v", "error", "-y", "-itsoffset", videoStart.ToString(CultureInfo.InvariantCulture),
                "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001:duration=50,noise=alls=12:allf=t",
                "-f", "lavfi", "-i", "sine=duration=50", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-c:a", "aac", clip],
                null, _ => { }, CancellationToken.None);
            Assert.True(exit == 0, error);
            return clip;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static async Task<List<string>> PacketsAsync(string file, string fields)
    {
        var lines = new List<string>();
        var (exit, error) = await QualityProbe.RunToolAsync("ffprobe.exe",
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=" + fields, "-of", "csv=p=0", file], null, lines.Add, CancellationToken.None);
        Assert.True(exit == 0, error);
        return lines;
    }

    private static async Task<List<(double Time, bool Key)>> TimesAsync(string file) =>
        (await PacketsAsync(file, "pts_time,flags")).Select(l => l.Split(','))
            .Select(w => (double.Parse(w[0], CultureInfo.InvariantCulture), w[1].StartsWith('K'))).OrderBy(p => p.Item1).ToList();

    /// <summary>Copies the work folder while ffmpeg writes to it: what a crash would have left.</summary>
    private static void Snapshot(string from, string to)
    {
        Directory.CreateDirectory(to);
        // The log first: the files it speaks of are there already.
        foreach (var file in Directory.EnumerateFiles(from).OrderByDescending(f => f.EndsWith(".txt", StringComparison.Ordinal)).ToList())
        {
            try
            {
                using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var target = File.Create(Path.Combine(to, Path.GetFileName(file)));
                source.CopyTo(target);
            }
            catch (FileNotFoundException) { }
        }
    }

    [Theory]
    [InlineData("h264", 0, ProbeEncoder.Cpu)]
    [InlineData("h265", 0.5, ProbeEncoder.Cpu)]
    [InlineData("h265", 0, ProbeEncoder.Gpu)]
    [InlineData("h264", 0.5, ProbeEncoder.Gpu)]
    [InlineData("h264", 0.5, ProbeEncoder.Cpu, 60.0)]
    [InlineData("h265", 0, ProbeEncoder.Gpu, 60.0)]
    public async Task It_goes_on_where_it_stopped(string codec, double videoStart, ProbeEncoder encoder, double? fps = null)
    {
        if (await ClipAsync(videoStart) is not { } clip)
            return;
        var duration = 50 + videoStart;
        Task<QualityRecord> Run(string kept, Action<double, string> progress, CancellationToken ct = default, LiveProbe? live = null) =>
            QualityProbe.RunAsync("sha", clip, Plan, Rung(codec) with { Fps = fps }, 30, encoder, ProbeScope.Full, duration, progress, ct, kept, live: live);

        var whole = Path.Combine(_dir, "whole.mp4");
        QualityRecord expected;
        try { expected = await Run(whole, (_, _) => { }); }
        catch (InvalidOperationException) when (encoder == ProbeEncoder.Gpu) { return; } // no NVENC here

        // Stopped twice, each time with at least three more segments.
        var kept = Path.Combine(_dir, "kept.mp4");
        var part = Path.Combine(_dir, "kept.part");
        var had = 0;
        for (var stop = 0; stop < 2; stop++)
        {
            using var cts = new CancellationTokenSource();
            var copy = Path.Combine(_dir, "copy" + stop);
            void Progress(double p, string text)
            {
                var log = Path.Combine(part, "progress.txt");
                if (cts.IsCancellationRequested || !File.Exists(log))
                    return;
                using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                var parts = reader.ReadToEnd().Split('\n').Count(l => l.StartsWith('S'));
                if (parts < had + 2)
                    return;
                Snapshot(part, copy);
                cts.Cancel();
            }
            try
            {
                await Run(kept, Progress, cts.Token);
                break; // too fast to be stopped again
            }
            catch (OperationCanceledException) { }
            Assert.False(Directory.Exists(part)); // canceled: nothing stays
            Directory.Move(copy, part);
            var left = Directory.EnumerateFiles(part, "run*.mp4").Count();
            Assert.Equal(stop + 1, left);
            using (var work = EncodeWork.Open(part, File.ReadLines(Path.Combine(part, "progress.txt")).First()))
                had = work.Parts.Count;
            Assert.True(had >= 1);
        }

        double? first = null;
        var result = File.Exists(kept) ? QualityRecordOf(kept) : await Run(kept, (p, _) => first ??= p);
        Assert.False(Directory.Exists(part));
        if (first != null)
            Assert.True(first > 0.02, $"started over at {first}");

        // Same frames at the same times, keyframes at the same places.
        // Matroska keeps milliseconds; ffmpeg smooths them anew in every run, so times may be off by that much.
        var (a, b) = (await TimesAsync(whole), await TimesAsync(kept));
        Assert.Equal(a.Count, b.Count);
        Assert.All(a.Zip(b), p => Assert.Equal(p.First.Time, p.Second.Time, 0.002));
        Assert.Equal(a.Count(p => p.Key), b.Count(p => p.Key));
        Assert.All(a.Where(p => p.Key).Zip(b.Where(p => p.Key)), p => Assert.Equal(p.First.Time, p.Second.Time, 0.05));
        Assert.Equal(videoStart, b[0].Time, 0.03);
        // Decoding order has no jump back where the runs meet.
        var dts = (await PacketsAsync(kept, "dts")).Select(l => long.Parse(l.Split(',')[0], CultureInfo.InvariantCulture)).ToList();
        Assert.All(dts.Zip(dts.Skip(1)), p => Assert.True(p.Second > p.First));
        var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe", ["-v", "error", "-i", kept, "-f", "null", "-"], null, _ => { }, CancellationToken.None);
        Assert.True(exit == 0 && error.Trim().Length == 0, error);
        if (result != null)
        {
            Assert.All(expected.Frames.Zip(result.Frames), p => Assert.Equal(p.First.Time, p.Second.Time, 0.002));
            if (expected.MeanVmaf is { } vmaf)
            {
                Assert.DoesNotContain(result.Frames, f => float.IsNaN(f.Vmaf));
                Assert.Equal(vmaf, result.MeanVmaf!.Value, 0.5);
            }
        }

        static QualityRecord? QualityRecordOf(string _) => null;
    }

    [Fact]
    public async Task Other_encoder_settings_start_over()
    {
        var folder = Path.Combine(_dir, "w.part");
        using (var work = EncodeWork.Open(folder, "p5"))
        {
            work.BeginRun();
            work.AddPart([new ProbeFrame(0, 10, float.NaN), new ProbeFrame(0.04, 5, float.NaN)]);
            work.End(1);
        }
        using (var same = EncodeWork.Open(folder, "p5"))
            Assert.Equal((2, 1, 1), (same.Frames.Count, same.Parts.Count, same.Total));
        using (var other = EncodeWork.Open(folder, "p7"))
            Assert.Empty(other.Frames);
        // The run's file is missing: nothing of it counts.
        using (var work = EncodeWork.Open(folder, "p7"))
        {
            work.BeginRun();
            work.AddPart([new ProbeFrame(0, 10, float.NaN), new ProbeFrame(0.04, 5, float.NaN)]);
        }
        using (var lost = EncodeWork.Open(folder, "p7"))
            Assert.Empty(lost.Frames);
        await Task.CompletedTask;
    }

    [Fact]
    public void The_queue_is_remembered_until_it_is_done()
    {
        var root = Path.Combine(_dir, "quality");
        var store = new QualityStore(root);
        PendingEncode Make(string sha, bool set, int minute) => new(new QualityKey(sha, "q|1", 22, ProbeEncoder.Gpu), "D:\\影片.mkv", 123, "影片.mkv",
            Plan, Rung("h265"), 100, set, new DateTimeOffset(2026, 12, 16, 1, minute, 0, TimeSpan.Zero));
        store.Pending.Put(Make("b", false, 2));
        store.Pending.Put(Make("a", true, 1));
        store.Pending.Put(Make("b", true, 5)); // keeps its place, is to be set now
        store.Pending.Put(Make("a", false, 6)); // stays to be set
        Directory.CreateDirectory(store.WorkPathOf(Make("a", true, 1).Key));
        var orphan = store.WorkPathOf(new QualityKey("a", "q|1", 30, ProbeEncoder.Gpu));
        Directory.CreateDirectory(orphan);

        var list = new QualityStore(root).Pending.LoadAll();
        Assert.Equal(["a", "b"], list.Select(p => p.Key.Sha256));
        Assert.All(list, p => Assert.True(p.Set));
        Assert.Equal(("影片.mkv", 6, "h265"), (list[0].Name, list[0].Plan.SegmentSeconds, list[0].Rung.Codec));
        Assert.True(Directory.Exists(store.WorkPathOf(list[0].Key)));
        Assert.False(Directory.Exists(orphan));

        store.Pending.Remove(list[0].Key);
        Assert.Null(store.Pending.Get(list[0].Key));
        Assert.Single(store.Pending.LoadAll());
    }
}
