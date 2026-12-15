using System.Diagnostics;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Tests;

/// <summary>Frame-size collection: ffprobe line parsing, collector, store file, bit-rate math, and real clips.</summary>
public sealed class PacketSizesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dousha-test-" + Guid.NewGuid().ToString("N"));

    public PacketSizesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- A. parsing ----

    [Fact]
    public void ParsePacketLine_reads_all_fields()
    {
        var f = Ffprobe.ParsePacketLine("stream_index=0|pts=1001|pts_time=1.001000|dts_time=0.967633|duration_time=0.033367|size=12345|flags=K__");
        Assert.Equal(0, f.StreamIndex);
        Assert.Equal(12345L, f.Size);
        Assert.Equal(1001L, f.Pts);
        Assert.Equal(1.001, f.PtsTime!.Value, 6);
        Assert.Equal(0.967633, f.DtsTime!.Value, 6);
        Assert.Equal(0.033367, f.DurationTime!.Value, 6);
        Assert.True(f.IsKey);
    }

    [Fact]
    public void ParsePacketLine_handles_non_key_na_and_junk()
    {
        Assert.False(Ffprobe.ParsePacketLine("stream_index=1|size=10|flags=__").IsKey);
        var f = Ffprobe.ParsePacketLine("stream_index=0|pts=N/A|pts_time=N/A|dts_time=2.5|size=7|flags=K_");
        Assert.Null(f.PtsTime);
        Assert.Null(f.Pts);
        Assert.Equal(2.5, f.DtsTime);
        var empty = Ffprobe.ParsePacketLine("");
        Assert.Null(empty.StreamIndex);
        Assert.Null(Ffprobe.ParsePacketLine("garbage|more garbage").Size);
    }

    // ---- B. collector ----

    [Fact]
    public void Collector_sorts_out_of_order_packets_and_uses_dts_fallback()
    {
        var c = new PacketSizeCollector();
        c.Add(0.2, null, 0.1, 300, false);
        c.Add(0.0, null, 0.1, 100, true);
        c.Add(null, 0.1, 0.1, 200, false);   // pts missing: dts used
        c.Add(null, null, 0.1, 999, false);  // no time: dropped
        c.Add(0.3, null, 0.1, 0, false);     // size 0: dropped
        c.Add(0.4, null, 0.1, null, false);  // no size: dropped
        c.Add(double.NaN, null, 0.1, 5, false);
        Assert.Equal(3, c.Count);
        var data = c.Build()!;
        Assert.Equal([0, 100, 200], data.Samples.Select(s => s.PtsMs));
        Assert.Equal([100u, 200u, 300u], data.Samples.Select(s => s.Size));
        Assert.True(data.Samples[0].IsKey);
        Assert.Equal(0, data.StartMs);
        Assert.Equal(300, data.DurationMs);
        Assert.Equal(1, data.KeyFrames);
        Assert.Equal(600, data.TotalBytes);
    }

    [Fact]
    public void Collector_start_ms_is_the_first_pts_and_last_packet_without_duration_gets_one_ms()
    {
        var c = new PacketSizeCollector();
        c.Add(10.0, null, null, 1, true);
        c.Add(10.5, null, null, 1, false);
        var data = c.Build()!;
        Assert.Equal(10000, data.StartMs);
        Assert.Equal(500, data.Samples[^1].PtsMs);
        Assert.Equal(501, data.DurationMs);
    }

    [Fact]
    public void Collector_empty_builds_null_and_snapshots_are_independent()
    {
        var c = new PacketSizeCollector();
        Assert.Null(c.Build());
        c.Add(0, null, 0.04, 10, true);
        var a = c.Build()!;
        c.Add(0.04, null, 0.04, 10, false);
        var b = c.Build()!;
        Assert.Single(a.Samples);
        Assert.Equal(2, b.Samples.Length);
    }

    [Fact]
    public async Task Collector_is_thread_safe()
    {
        var c = new PacketSizeCollector();
        var done = false;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
                c.Build();
        });
        await Task.Run(() =>
        {
            for (var i = 0; i < 100_000; i++)
                c.Add(i / 25.0, null, 0.04, 100, i % 25 == 0);
        });
        Volatile.Write(ref done, true);
        await reader;
        Assert.Equal(100_000, c.Count);
        Assert.Equal(100_000, c.Build()!.Samples.Length);
    }

    // ---- C. store ----

    private static PacketSizes Sample(int n, long startMs = 0)
    {
        var samples = new PacketSample[n];
        for (var i = 0; i < n; i++)
            samples[i] = new PacketSample(i * 40, (uint)(1000 + i % 7), i % 25 == 0);
        return new PacketSizes(startMs, n * 40, samples);
    }

    [Fact]
    public void Store_round_trips_every_field()
    {
        var store = new PacketSizeStore(Path.Combine(_dir, "packets"));
        var data = Sample(100, 95_000_000_000);
        store.Save("abc", data);
        Assert.True(store.Exists("abc"));
        Assert.Equal(24 + 9 * 100, new FileInfo(store.PathFor("abc")).Length);
        var back = store.Load("abc")!;
        Assert.Equal(data.StartMs, back.StartMs);
        Assert.Equal(data.DurationMs, back.DurationMs);
        Assert.Equal(data.Samples, back.Samples);
        Assert.Equal(data.TotalBytes, back.TotalBytes);
        Assert.Equal(data.KeyFrames, back.KeyFrames);
    }

    [Fact]
    public void Store_rejects_bad_files_without_throwing()
    {
        var store = new PacketSizeStore(Path.Combine(_dir, "packets"));
        Assert.Null(store.Load("missing"));
        var good = new MemoryStream();
        PacketSizeStore.Write(good, Sample(10));
        var bytes = good.ToArray();

        Assert.NotNull(PacketSizeStore.Read(bytes));
        Assert.Null(PacketSizeStore.Read(bytes[..^3]));                 // truncated
        Assert.Null(PacketSizeStore.Read(bytes[..10]));
        var magic = (byte[])bytes.Clone();
        magic[0] = (byte)'X';
        Assert.Null(PacketSizeStore.Read(magic));
        var version = (byte[])bytes.Clone();
        version[4] = 2;
        Assert.Null(PacketSizeStore.Read(version));
        var decreasing = (byte[])bytes.Clone();
        BitConverter.GetBytes(5).CopyTo(decreasing, 24 + 9 * 3);        // sample 3 earlier than sample 2
        Assert.Null(PacketSizeStore.Read(decreasing));

        Directory.CreateDirectory(store.Directory);
        File.WriteAllBytes(store.PathFor("bad"), magic);
        Assert.Null(store.Load("bad"));
    }

    [Fact]
    public void Store_copy()
    {
        var store = new PacketSizeStore(Path.Combine(_dir, "packets"));
        Assert.False(store.TryCopy("nope", "dest"));
        store.Save("src", Sample(5));
        Assert.True(store.TryCopy("src", "dest"));
        Assert.Equal(5, store.Load("dest")!.Samples.Length);
    }

    [Fact]
    public void Store_handles_two_hours_at_60_fps()
    {
        var store = new PacketSizeStore(Path.Combine(_dir, "packets"));
        var data = Sample(432_000);
        store.Save("big", data);
        var watch = Stopwatch.StartNew();
        var back = store.Load("big")!;
        watch.Stop();
        Assert.Equal(432_000, back.Samples.Length);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        Assert.InRange(new FileInfo(store.PathFor("big")).Length, 3_800_000, 4_000_000);
    }

    // ---- D. math ----

    /// <summary>25 fps, <paramref name="seconds"/> long, 5000 bytes a frame, key frame (50000 bytes) every 25 frames when <paramref name="keys"/>.</summary>
    private static PacketSizes Constant(int seconds, bool keys, Func<int, uint, uint>? size = null)
    {
        var samples = new PacketSample[seconds * 25];
        for (var i = 0; i < samples.Length; i++)
        {
            var key = keys && i % 25 == 0;
            var bytes = key ? 50000u : 5000u;
            samples[i] = new PacketSample(i * 40, size?.Invoke(i, bytes) ?? bytes, key);
        }
        return new PacketSizes(0, seconds * 1000, samples);
    }

    [Fact]
    public void Summarize_constant_rate()
    {
        var data = Constant(10, keys: false, size: (_, _) => 5000);
        var s = BitrateMath.Summarize(data);
        Assert.Equal(1000, s.AverageKbps, 6);
        Assert.Equal(1000, s.Peak1sKbps, 6);
        Assert.Equal(250, s.Frames);
        Assert.Equal(10, s.DurationSeconds);
        Assert.All(BitrateMath.PerSecondKbps(data), v => Assert.Equal(1000, v, 6));
        Assert.Equal(10, BitrateMath.PerSecondKbps(data).Length);
        // No key frames: the whole stream is one GOP.
        Assert.Equal(1000, s.PeakGopKbps, 6);
        Assert.Equal(0, s.PeakGopAtSeconds);
    }

    [Fact]
    public void Summarize_gop_peak_is_exact()
    {
        var data = Constant(10, keys: true);
        var s = BitrateMath.Summarize(data);
        // One GOP = 50000 + 24 × 5000 bytes over 1000 ms.
        Assert.Equal((50000 + 24 * 5000) * 8 / 1000.0, s.PeakGopKbps, 6);
        Assert.Equal(10, s.KeyFrames);
    }

    [Fact]
    public void Summarize_finds_the_burst_second()
    {
        var data = Constant(10, keys: false, size: (i, b) => i is >= 125 and < 150 ? 20000u : b);
        var s = BitrateMath.Summarize(data);
        Assert.Equal(5, s.Peak1sAtSeconds, 1);
        Assert.Equal(4000, s.Peak1sKbps, 6);
    }

    [Fact]
    public void Summarize_short_clip_peak_equals_average()
    {
        var samples = new[] { new PacketSample(0, 1000, true), new PacketSample(40, 500, false) };
        var data = new PacketSizes(0, 400, samples);
        var s = BitrateMath.Summarize(data);
        Assert.Equal(s.AverageKbps, s.Peak1sKbps);
        Assert.Equal(1500 * 8.0 / 400, s.AverageKbps, 6);
        Assert.Equal(0, BitrateMath.Summarize(new PacketSizes(0, 0, [])).Frames);
    }

    [Fact]
    public void Bucket_matches_per_second_and_handles_ranges()
    {
        var data = Constant(10, keys: false, size: (i, b) => i / 25 == 3 ? 10000u : b);
        var per = BitrateMath.PerSecondKbps(data);
        var buckets = BitrateMath.Bucket(data, per, 0, 10, 10);
        Assert.Equal(10, buckets.Length);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(per[i], buckets[i].AverageKbps, 6);
            Assert.Equal(per[i], buckets[i].MaxKbps, 6);
        }
        // Half-second buckets: max is the average (shorter than 1 s).
        var half = BitrateMath.Bucket(data, per, 0, 5, 10);
        Assert.All(half, b => Assert.Equal(b.AverageKbps, b.MaxKbps));
        // Coarse buckets: max is the highest second inside.
        var coarse = BitrateMath.Bucket(data, per, 0, 10, 2);
        Assert.Equal(per[3], coarse[0].MaxKbps, 6);
        Assert.True(coarse[0].MaxKbps > coarse[0].AverageKbps);
        // A range in the middle only counts samples inside.
        var mid = BitrateMath.Bucket(data, per, 2, 4, 2);
        Assert.Equal(per[2], mid[0].AverageKbps, 6);
        Assert.Equal(per[3], mid[1].AverageKbps, 6);
        Assert.Empty(BitrateMath.Bucket(data, per, 0, 10, 0));
        Assert.Empty(BitrateMath.Bucket(data, per, 5, 5, 4));
    }

    [Fact]
    public void LowerBound_edges()
    {
        Assert.Equal(0, BitrateMath.LowerBound([], 5));
        PacketSample[] s = [new(10, 1, false), new(20, 1, false), new(20, 1, false), new(30, 1, false)];
        Assert.Equal(0, BitrateMath.LowerBound(s, 0));
        Assert.Equal(0, BitrateMath.LowerBound(s, 10));
        Assert.Equal(1, BitrateMath.LowerBound(s, 20));
        Assert.Equal(3, BitrateMath.LowerBound(s, 21));
        Assert.Equal(4, BitrateMath.LowerBound(s, 31));
    }

    [Fact]
    public void Nice_steps_and_formatting()
    {
        Assert.Equal(250, BitrateMath.NiceStep(1234, 5));
        Assert.Equal(1, BitrateMath.NiceStep(0, 5));
        Assert.Equal(600, BitrateMath.NiceTimeStep(3600, 10));
        Assert.Equal(14400, BitrateMath.NiceTimeStep(1e9, 5));
        Assert.Equal("1:02:05", BitrateMath.FormatTime(3725));
        Assert.Equal("1:05.2", BitrateMath.FormatTime(65.25, true));
        Assert.Equal("0:00", BitrateMath.FormatTime(-3));
        Assert.Equal("12.35 Mbps", BitrateMath.FormatKbps(12345));
        Assert.Equal("800 kbps", BitrateMath.FormatKbps(800));
    }

    // ---- E. integration (needs ffmpeg and ffprobe; skipped when missing) ----

    private async Task<string?> Clip(string name, params string[] extra)
    {
        var path = Path.Combine(_dir, name);
        var args = new List<string>
        {
            "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=3",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "24",
        };
        args.AddRange(extra);
        args.Add(path);
        return await TryRunFfmpeg(args.ToArray()) ? path : null;
    }

    private static async Task<long> ProbeTotal(string path)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffprobe.exe"))
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=size", "-of", "csv=p=0", path })
            start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(l => long.Parse(l.Trim().TrimEnd(',')));
    }

    [Fact]
    public async Task Analyze_collects_video_packets_of_a_mkv()
    {
        if (await Clip("clip.mkv") is not { } clip)
            return;
        var probe = (await Ffprobe.ProbeAsync(clip, CancellationToken.None))!;
        var index = probe.Video!.StreamIndex;
        var external = new PacketSizeCollector();
        var result = await Ffprobe.AnalyzePacketsAsync(clip, [index], index, probe.Duration, _ => { }, CancellationToken.None, external);
        var packets = result.VideoPackets!;
        Assert.Equal(72, packets.Samples.Length);
        Assert.True(packets.KeyFrames >= 3);
        Assert.Equal(await ProbeTotal(clip), packets.TotalBytes);
        Assert.Equal(72, external.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadVideoPackets_matches_the_analysis_for_mp4(bool faststart)
    {
        if (await (faststart ? Clip("fast.mp4", "-movflags", "+faststart") : Clip("slow.mp4")) is not { } clip)
            return;
        var probe = (await Ffprobe.ProbeAsync(clip, CancellationToken.None))!;
        var index = probe.Video!.StreamIndex;
        var read = await Ffprobe.ReadVideoPacketsAsync(clip, index, probe.Duration, _ => { }, CancellationToken.None);
        var analysis = await Ffprobe.AnalyzePacketsAsync(clip, [index], index, probe.Duration, _ => { }, CancellationToken.None);
        Assert.Equal(72, read!.Samples.Length);
        Assert.Equal(analysis.VideoPackets!.Samples, read.Samples);
        Assert.Equal(analysis.VideoPackets.DurationMs, read.DurationMs);
    }

    internal static async Task<bool> TryRunFfmpeg(params string[] args)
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
}

/// <summary>Counts ffprobe processes machine-wide, so it runs alone: other tests start ffprobe too.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessCountCollection
{
    public const string Name = "Process count";
}

[Collection(ProcessCountCollection.Name)]
public sealed class PacketReadCancelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dousha-test-" + Guid.NewGuid().ToString("N"));

    public PacketReadCancelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Cancelling_stops_the_read_and_leaves_no_ffprobe()
    {
        var path = Path.Combine(_dir, "long.mkv");
        if (!await PacketSizesTests.TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=60",
                "-c:v", "libx264", "-preset", "ultrafast", path))
            return;
        var before = Process.GetProcessesByName("ffprobe").Length;
        using var cts = new CancellationTokenSource();
        var task = Ffprobe.ReadVideoPacketsAsync(path, 0, 60, p => cts.Cancel(), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        await Task.Delay(300);
        Assert.True(Process.GetProcessesByName("ffprobe").Length <= before);
    }

    [Fact]
    public void Smoothing_flattens_spikes_and_keeps_gaps()
    {
        double[] values = [.. Enumerable.Repeat(10.0, 20), 100, .. Enumerable.Repeat(10.0, 20), double.NaN, .. Enumerable.Repeat(50.0, 10)];
        var smooth = BitrateMath.Smooth(values, 3);
        Assert.Equal(values.Length, smooth.Length);
        Assert.InRange(smooth[20], 12, 40);
        Assert.Equal(10, smooth[0], 6);
        Assert.True(double.IsNaN(smooth[41]));
        Assert.All(smooth[42..], v => Assert.Equal(50, v, 6));
        Assert.Same(values, BitrateMath.Smooth(values, 0));
    }
}
