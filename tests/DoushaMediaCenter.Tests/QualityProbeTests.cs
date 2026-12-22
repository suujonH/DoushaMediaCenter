using System.Diagnostics;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class QualityProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dousha-test-" + Guid.NewGuid().ToString("N"));

    public QualityProbeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static TranscodePlan Plan(string preset = "medium", bool deinterlace = false, bool tonemap = false, int seg = 6) =>
        new(seg, preset, [], [], [], tonemap, deinterlace);

    private static VideoRung Rung(string codec = "h265", int width = 1920, int height = 1080, double crf = 26, int maxKbps = 4000) =>
        new($"{height}-{codec}", codec, width, height, crf, maxKbps);

    private static QualityRecord Record(ProbeScope scope = ProbeScope.Sample, string sha = "sha", string quality = "q", double crf = 24,
        ProbeEncoder encoder = ProbeEncoder.Cpu, int maxKbps = 0, double duration = 100, ProbeFrame[]? frames = null,
        (double, double)[]? spans = null) => new()
    {
        Key = new QualityKey(sha, quality, crf, encoder),
        Scope = scope,
        SourceDuration = duration,
        MaxKbps = maxKbps,
        Spans = spans ?? [(0, 10)],
        Frames = frames ?? [new ProbeFrame(0.5, 1000, 90f), new ProbeFrame(1.5, 2000, float.NaN)],
        Created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
    };

    // Worker arguments

    [Fact]
    public void Cpu_h265_args_match_the_worker()
    {
        var args = QualityProbe.CpuArgs(Plan(), Rung("h265", 1920, 1080, maxKbps: 4000), 22.5, 25);
        Assert.Equal(["-force_key_frames", "expr:gte(t,n_forced*6)", "-g", "99999", "-forced-idr", "1",
            "-c:v", "libx265", "-preset", "medium", "-crf", "22.5", "-flags", "+cgop",
            "-x265-params", "open-gop=0:log-level=error:vbv-maxrate=4000:vbv-bufsize=8000",
            "-profile:v", "main10", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1"], args);
    }

    [Fact]
    public void Cpu_h265_without_a_cap_has_no_vbv()
    {
        var args = QualityProbe.CpuArgs(Plan(), Rung("h265", 1920, 1080, maxKbps: 0), 20, 25);
        Assert.Contains("open-gop=0:log-level=error", args);
        Assert.Contains("20", args);
    }

    [Fact]
    public void Cpu_h264_args_pick_the_level_like_the_worker()
    {
        var args = QualityProbe.CpuArgs(Plan(), Rung("h264", 1920, 1080, maxKbps: 4000), 23, 29.97);
        Assert.Equal(["-force_key_frames", "expr:gte(t,n_forced*6)", "-g", "99999", "-forced-idr", "1",
            "-c:v", "libx264", "-preset", "medium", "-crf", "23", "-flags", "+cgop",
            "-x264-params", "level=4.1:ref=3:vbv-maxrate=4000:vbv-bufsize=8000",
            "-profile:v", "high", "-pix_fmt", "yuv420p", "-tag:v", "avc1"], args);
        // 1080p60 needs level 4.2; no cap takes the level's own limits.
        var fast = QualityProbe.CpuArgs(Plan("slow"), Rung("h264", 1920, 1080, maxKbps: 0), 23, 60);
        Assert.Contains("level=4.2:ref=4:vbv-maxrate=62500:vbv-bufsize=78125", fast);
    }

    [Fact]
    public void Avc_level_and_refs()
    {
        Assert.Equal(30, QualityProbe.AvcLevelFor(640, 360, 24, null).Idc);
        Assert.Equal(41, QualityProbe.AvcLevelFor(1920, 1080, 29.97, 4000).Idc);
        Assert.Equal(42, QualityProbe.AvcLevelFor(1920, 1080, 60, null).Idc);
        Assert.Equal(51, QualityProbe.AvcLevelFor(3840, 2160, 30, null).Idc);
        // A cap above a level's rate moves up.
        Assert.Equal(32, QualityProbe.AvcLevelFor(640, 360, 24, 20000).Idc);
        Assert.Throws<InvalidOperationException>(() => QualityProbe.AvcLevelFor(16384, 16384, 30, null));
        var level = QualityProbe.AvcLevelFor(1920, 1080, 29.97, null);
        Assert.Equal(1, QualityProbe.AvcRefs("ultrafast", level, 1920, 1080));
        Assert.Equal(3, QualityProbe.AvcRefs("medium", level, 1920, 1080));
        Assert.Equal(3, QualityProbe.AvcRefs("whatever", level, 1920, 1080));
        Assert.Equal(4, QualityProbe.AvcRefs("veryslow", level, 1920, 1080));  // limited by the DPB: 32768 / 8160
    }

    [Fact]
    public void Gpu_args_use_cq_and_the_cap()
    {
        var hevc = QualityProbe.GpuArgs(Plan(), Rung("h265", maxKbps: 6000), 24);
        Assert.Equal(["-force_key_frames", "expr:gte(t,n_forced*6)", "-g", "99999", "-forced-idr", "1",
            "-c:v", "hevc_nvenc", "-preset", "p7", "-tune", "uhq", "-multipass", "fullres", "-rc-lookahead", "32",
            "-spatial_aq", "1", "-temporal_aq", "1", "-rc", "vbr", "-cq", "24", "-b:v", "0", "-profile:v", "main10",
            "-maxrate", "6000k", "-bufsize", "12000k"], hevc);
        var avc = QualityProbe.GpuArgs(Plan(), Rung("h264", maxKbps: 0), 24.5);
        Assert.Contains("h264_nvenc", avc);
        Assert.DoesNotContain("uhq", avc);  // ffmpeg has it for HEVC only
        Assert.Contains("high", avc);
        Assert.DoesNotContain("-maxrate", avc);
    }

    [Fact]
    public void Filter_chain_follows_the_worker()
    {
        Assert.Equal("scale=w=1920:h=1080:flags=lanczos,setsar=1,format=yuv420p10le",
            QualityProbe.FilterChain(Plan(), Rung("h265"), ProbeEncoder.Cpu));
        Assert.Equal("scale=w=1920:h=1080:flags=lanczos,setsar=1,format=p010le",
            QualityProbe.FilterChain(Plan(), Rung("h265"), ProbeEncoder.Gpu));
        Assert.Equal("scale=w=-2:h=720:flags=lanczos,setsar=1,format=yuv420p",
            QualityProbe.FilterChain(Plan(), Rung("h264", 0, 720), ProbeEncoder.Gpu));
        var all = QualityProbe.FilterChain(Plan(deinterlace: true, tonemap: true), Rung("h264"), ProbeEncoder.Cpu);
        Assert.StartsWith("bwdif=mode=send_frame:deint=interlaced,zscale=t=linear:npl=100,", all);
        Assert.EndsWith(",scale=w=1920:h=1080:flags=lanczos,setsar=1,format=yuv420p", all);
    }

    // Quality id and name

    [Fact]
    public void Quality_id_is_stable_and_ignores_the_crf()
    {
        var id = QualityProbe.QualityId(Plan(), Rung());
        Assert.Equal(id, QualityProbe.QualityId(Plan(), Rung()));
        Assert.Equal(id, QualityProbe.QualityId(Plan(), Rung(crf: 18)));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(), Rung(maxKbps: 5000)));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(), Rung("h264")));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(), Rung(height: 720, width: 1280)));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan("slow"), Rung()));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(seg: 4), Rung()));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(deinterlace: true), Rung()));
        Assert.NotEqual(id, QualityProbe.QualityId(Plan(tonemap: true), Rung()));
    }

    [Fact]
    public void Quality_name_formats()
    {
        Assert.Equal("1080p · H.265 · 上限 6,000 kbps", QualityProbe.QualityName(Rung("h265", maxKbps: 6000)));
        Assert.Equal("720p · H.264 · 不限码率", QualityProbe.QualityName(Rung("h264", 1280, 720, maxKbps: 0)));
    }

    // Record math

    [Fact]
    public void Record_math_for_a_sample()
    {
        // 125000 bytes over 8 s = 125 kbps.
        var frames = new[] { new ProbeFrame(0, 100_000, 80f), new ProbeFrame(1, 25_000, float.NaN), new ProbeFrame(2, 0, 100f) };
        var r = Record(frames: frames, spans: [(0, 4), (10, 14)], duration: 100);
        Assert.Equal(8, r.CoveredSeconds);
        Assert.Equal(125_000, r.Bytes);
        Assert.Equal(125, r.Kbps, 6);
        Assert.False(r.Capped);
        Assert.Equal(125 * 125 * 100, r.EstBytes);
        Assert.Equal(90, r.MeanVmaf!.Value, 6);

        var capped = Record(frames: frames, spans: [(0, 4), (10, 14)], duration: 100, maxKbps: 100);
        Assert.True(capped.Capped);
        Assert.Equal(100 * 125 * 100, capped.EstBytes);
        var roomy = Record(frames: frames, spans: [(0, 4), (10, 14)], duration: 100, maxKbps: 500);
        Assert.False(roomy.Capped);
        Assert.Equal(125 * 125 * 100, roomy.EstBytes);
    }

    [Fact]
    public void Record_math_for_a_full_file()
    {
        var frames = new[] { new ProbeFrame(0, 100_000, 80f), new ProbeFrame(1, 25_000, 60f) };
        var r = Record(ProbeScope.Full, frames: frames, spans: [(0, 100)], duration: 100, maxKbps: 1);
        Assert.False(r.Capped);
        Assert.Equal(r.Bytes, r.EstBytes);
        Assert.Equal(70, r.MeanVmaf!.Value, 6);
    }

    [Fact]
    public void Mean_vmaf_is_null_without_scores()
    {
        Assert.Null(Record(frames: [new ProbeFrame(0, 1, float.NaN)]).MeanVmaf);
        Assert.Null(Record(frames: []).MeanVmaf);
        Assert.Equal(0, Record(frames: []).Kbps);
    }

    // Store

    [Fact]
    public void Store_round_trips()
    {
        var store = new QualityStore(Path.Combine(_dir, "q"));
        var record = Record(maxKbps: 4000, spans: [(1, 3.5), (10.25, 12)]);
        store.Save(record);
        var loaded = store.Load(record.Key);
        Assert.NotNull(loaded);
        Assert.Equal(record.Key, loaded.Key);
        Assert.Equal(record.Scope, loaded.Scope);
        Assert.Equal(record.SourceDuration, loaded.SourceDuration);
        Assert.Equal(record.MaxKbps, loaded.MaxKbps);
        Assert.Equal(record.Created, loaded.Created);
        Assert.Equal(record.Spans, loaded.Spans);
        Assert.Equal(record.Frames.Length, loaded.Frames.Length);
        Assert.Equal(record.Frames[0], loaded.Frames[0]);
        Assert.Equal(1.5, loaded.Frames[1].Time);
        Assert.Equal(2000, loaded.Frames[1].Size);
        Assert.True(float.IsNaN(loaded.Frames[1].Vmaf));
        Assert.Null(store.Load(record.Key with { Crf = 25 }));
        Assert.Null(store.Load(record.Key with { Encoder = ProbeEncoder.Gpu }));
        Assert.Null(store.Load(record.Key with { Sha256 = "other" }));
    }

    [Fact]
    public void A_sample_does_not_replace_a_full()
    {
        var store = new QualityStore(Path.Combine(_dir, "q"));
        var full = Record(ProbeScope.Full, spans: [(0, 100)]);
        store.Save(full);
        var kept = store.Save(Record(ProbeScope.Sample));
        Assert.Equal(ProbeScope.Full, kept.Scope);
        Assert.Equal(ProbeScope.Full, store.Load(full.Key)!.Scope);
        // A full replaces a sample and another full.
        var other = Record(sha: "b");
        store.Save(other);
        store.Save(Record(ProbeScope.Full, sha: "b", spans: [(0, 100)]));
        Assert.Equal(ProbeScope.Full, store.Load(other.Key)!.Scope);
        store.Save(Record(sha: "c", frames: [new ProbeFrame(0, 1, 1)]));
        store.Save(Record(sha: "c", frames: [new ProbeFrame(0, 2, 1)]));
        Assert.Equal(2, store.Load(new QualityKey("c", "q", 24, ProbeEncoder.Cpu))!.Frames[0].Size);
    }

    [Fact]
    public void List_filters_by_quality()
    {
        var store = new QualityStore(Path.Combine(_dir, "q"));
        store.Save(Record(quality: "a", crf: 20));
        store.Save(Record(quality: "a", crf: 22));
        store.Save(Record(quality: "a", crf: 22, encoder: ProbeEncoder.Gpu));
        store.Save(Record(quality: "b", crf: 20));
        store.Save(Record(sha: "other", quality: "a"));
        Assert.Equal(4, store.List("sha").Count);
        Assert.Equal(3, store.List("sha", "a").Count);
        Assert.Single(store.List("sha", "b"));
        Assert.Empty(store.List("sha", "c"));
        Assert.Empty(store.List("nobody"));
        Assert.All(store.List("sha"), r => Assert.Equal("sha", r.Key.Sha256));
    }

    [Fact]
    public void Corrupt_files_are_ignored()
    {
        var root = Path.Combine(_dir, "q");
        var store = new QualityStore(root);
        var record = Record();
        store.Save(record);
        store.Save(Record(crf: 30));
        var files = Directory.GetFiles(Path.Combine(root, "sha"), "*.dqp");
        Assert.Equal(2, files.Length);
        File.WriteAllBytes(files[0], [1, 2, 3, 4, 5]);
        Assert.Single(store.List("sha"));
        // Truncated frames.
        var bytes = File.ReadAllBytes(files[1]);
        File.WriteAllBytes(files[1], bytes[..^10]);
        Assert.Empty(store.List("sha"));
        Assert.Null(store.Load(record.Key));
        Assert.Null(store.Load(record.Key with { Crf = 30 }));
        // A corrupt record can be overwritten.
        store.Save(record);
        Assert.NotNull(store.Load(record.Key));
    }

    // GPU VMAF

    [Fact]
    public void Gpu_vmaf_keeps_the_cpu_scaling_unless_the_source_stays_on_the_gpu()
    {
        var scaled = string.Join(" ", QualityProbe.GpuVmafArgs("a.mkv", "s0.mp4", "scale=w=1280:h=720:flags=lanczos", "yuv420p10le", null, "v.json", QualityProbe.VmafSource.Filtered));
        Assert.Contains("[0:V:0]scale=w=1280:h=720:flags=lanczos,format=yuv420p10le,settb=1/25,setpts=N,setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709,hwupload_cuda[r]", scaled);
        Assert.Single(scaled.Split("-hwaccel_output_format").Skip(1));
        var direct = string.Join(" ", QualityProbe.GpuVmafArgs("a.mkv", "s0.mp4", "scale=w=1280:h=720:flags=lanczos", "yuv420p10le", (1.5, 5), "v.json", QualityProbe.VmafSource.Direct));
        Assert.DoesNotContain("lanczos", direct);
        Assert.Contains("-ss 1.5 -t 5 -i a.mkv", direct);
        Assert.Equal(2, direct.Split("-hwaccel_output_format").Length - 1);
    }

    [Theory]
    [InlineData("yuv420p10le", 1920, 1080, "yuv420p10le", false, false, true)]
    [InlineData("yuv420p10le", 1920, 1080, "yuv420p", false, false, true)]
    [InlineData("yuv420p", 1920, 1080, "yuv420p10le", false, false, false)]
    [InlineData("yuv420p10le", 1920, 1080, "yuv422p10le", false, false, false)]
    [InlineData("yuv420p10le", 3840, 2160, "yuv420p10le", false, false, false)]
    [InlineData("yuv420p10le", 1920, 1080, "yuv420p10le", true, false, false)]
    [InlineData("yuv420p10le", 1920, 1080, "yuv420p10le", false, true, false)]
    [InlineData("yuv420p10le", 0, 0, "", false, false, false)]
    public void The_source_stays_on_the_gpu_only_when_nothing_changes_it(string format, int width, int height, string source,
        bool deinterlace, bool tonemap, bool expected) =>
        Assert.Equal(expected, QualityProbe.SourceNeedsNoFilter(Plan(deinterlace: deinterlace, tonemap: tonemap), format,
            (width, height, source), (width == 0 ? 0 : 1920, height == 0 ? 0 : 1080, format)));

    // Integration (needs ffmpeg with libx264 and libvmaf; skipped without ffmpeg)

    /// <summary>Blank without ffmpeg-vmaf.exe or an NVIDIA GPU: VMAF never runs on the CPU.</summary>
    private static async Task AssertVmafAsync(QualityRecord r)
    {
        if (await HasGpuVmafAsync())
            Assert.All(r.Frames, f => Assert.InRange(f.Vmaf, 0f, 100f));
        else
            Assert.Null(r.MeanVmaf);
    }

    /// <summary>Whether VMAF can be measured here; where it can, a failure is a failure and not a skip.</summary>
    internal static async Task<bool> HasGpuVmafAsync()
    {
        try
        {
            Ffprobe.LocateTool("ffmpeg-vmaf.exe");
            return (await QualityProbe.RunToolAsync("ffmpeg.exe", ["-v", "error", "-init_hw_device", "cuda", "-f", "lavfi", "-i", "nullsrc",
                "-frames:v", "1", "-f", "null", "-"], null, _ => { }, CancellationToken.None)).Exit == 0;
        }
        catch (Exception e) when (e is FileNotFoundException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private async Task<string?> MakeClipAsync()
    {
        var clip = Path.Combine(_dir, "clip.mkv");
        return await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=20",
            "-c:v", "libx264", "-preset", "ultrafast", clip) ? clip : null;
    }

    [Fact]
    public async Task Cpu_h264_sample_measures_two_spans_with_vmaf()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        var progress = new List<double>();
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung("h264", 640, 360, 26, 0), 26,
            ProbeEncoder.Cpu, ProbeScope.Sample, 20, (p, _) => progress.Add(p), CancellationToken.None);
        Assert.Equal(2, r.Spans.Count);
        Assert.Equal(ProbeScope.Sample, r.Scope);
        Assert.Equal(QualityProbe.QualityId(Plan("ultrafast"), Rung("h264", 640, 360, 26, 0)), r.Key.Quality);
        Assert.InRange(r.Frames.Length, 2 * 5 * 24 - 8, 2 * 5 * 24 + 8);
        Assert.All(r.Frames, f =>
        {
            Assert.True(f.Size > 0);
            Assert.Contains(r.Spans, s => f.Time >= s.Start - 0.1 && f.Time <= s.End + 0.1);
        });
        Assert.Equal(r.Frames.OrderBy(f => f.Time).ToArray(), r.Frames);
        await AssertVmafAsync(r);
        Assert.True(r.MeanVmaf is null or > 30);
        Assert.True(r.Kbps > 0);
        Assert.Equal(1, progress[^1]);
    }

    [Fact]
    public async Task Sample_follows_the_test_settings()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung("h264", 640, 360, 26, 0), 26,
            ProbeEncoder.Cpu, ProbeScope.Sample, 20, (_, _) => { }, CancellationToken.None,
            sampling: new DoushaMediaCenter.Settings.QualityTestSettings { SpanSeconds = 2, Spans = 3, SkipStart = 50, SkipEnd = 10 });
        Assert.Equal(3, r.Spans.Count);
        Assert.Equal(6, r.CoveredSeconds, 3);
        Assert.True(r.Spans[0].Start >= 10 && r.Spans[^1].End <= 18);
    }

    [Fact]
    public void Intro_and_credits_do_not_count()
    {
        var skip = new EdgeSkip(10, 20);
        Assert.Equal((10, 80), skip.Window(100));
        Assert.Equal([(0, 10), (80, 100)], skip.Skipped(100));
        Assert.Empty(skip.Skipped(25));
        Assert.Empty(default(EdgeSkip).Skipped(100));
        Assert.Equal([false, true, true, false], new[] { 9.9, 10, 79.9, 80 }.Select(t => skip.Counts(t, 100)));
        // Longer than the file: ignored.
        Assert.True(skip.Counts(0, 25));
        Assert.True(default(EdgeSkip).Counts(100.04, 100));
        var record = Record(ProbeScope.Full, frames: [new ProbeFrame(5, 10, 20), new ProbeFrame(50, 10, 90), new ProbeFrame(90, 10, 30)], duration: 100);
        var applied = skip.Apply(record);
        Assert.Equal(90, applied.MeanVmaf!.Value, 3);
        Assert.Equal(record.Bytes, applied.Bytes);
        Assert.DoesNotContain(record.Frames, f => float.IsNaN(f.Vmaf));  // the record itself stays complete
        // The bit rate follows the filter, the size does not.
        var uneven = Record(ProbeScope.Full, duration: 100, spans: [(0, 100)],
            frames: [new ProbeFrame(5, 100_000, 20), new ProbeFrame(50, 70_000, 90), new ProbeFrame(90, 30_000, 30)]);
        Assert.Equal(8, skip.Kbps(uneven), 3);
        Assert.Equal(16, default(EdgeSkip).Kbps(uneven), 3);
        Assert.Equal(16, skip.Kbps(Record(frames: [new ProbeFrame(1, 10_000, 20)], duration: 100, spans: [(0, 5)])), 3);  // all of it skipped
        Assert.StartsWith("0 (8) kbps · " + DoushaMediaCenter.Library.Size.Format(200_000), DoushaMediaCenter.Views.RowSetting.Describe(uneven, skip));
        Assert.EndsWith("VMAF 46.7", QualityProbeTask.Describe(record, default));
        Assert.EndsWith("VMAF 90.0", QualityProbeTask.Describe(record, skip));
        Assert.EndsWith("VMAF 46.7", DoushaMediaCenter.Views.RowSetting.Describe(record, default));
        Assert.EndsWith("VMAF 90.0", DoushaMediaCenter.Views.RowSetting.Describe(record, skip));
    }

    [Theory]
    [InlineData("2", 120.0)]
    [InlineData("0.5", 30.0)]
    [InlineData("61", 3660.0)]
    [InlineData("１：３０", 90.0)]
    [InlineData("1:01:30", 3690.0)]
    [InlineData("90秒", 90.0)]
    [InlineData("1分30秒", 90.0)]
    [InlineData("0", 0.0)]
    [InlineData("", null)]
    [InlineData("-1", null)]
    [InlineData("abc", null)]
    public void Typed_length_is_in_minutes(string text, double? seconds) => Assert.Equal(seconds, EdgeSkip.ParseLength(text));

    [Fact]
    public void Median_bit_rate_is_per_second()
    {
        // 1, 9 and 2 kB in the three whole seconds; the half second at the end does not count.
        (double, long)[] frames = [(0.1, 500), (0.9, 500), (1.5, 9000), (2, 2000), (3.2, 50_000)];
        Assert.Equal(16, BitrateMath.MedianKbps(frames, 0, 3.5)!.Value, 6);
        Assert.Equal(44, BitrateMath.MedianKbps(frames, 1, 3)!.Value, 6);  // even count: the middle of the two
        Assert.Null(BitrateMath.MedianKbps(frames, 0, 0.5));
        Assert.Equal("4,800 (5,176) kbps", DoushaMediaCenter.Views.ImportWindow.RateText(4800, 5176));
        Assert.Equal("5,176 kbps", DoushaMediaCenter.Views.ImportWindow.RateText(null, 5176));
    }

    [Fact]
    public void Packets_can_be_cut_to_a_range()
    {
        var data = new PacketSizes(40, 4000, [new(0, 1000, true), new(1000, 2000, false), new(2000, 3000, true), new(3000, 4000, false)]);
        var cut = BitrateMath.Cut(data, 1, 3);
        Assert.Equal([new(0, 2000, false), new(1000, 3000, true)], cut.Samples);
        Assert.Equal(20, BitrateMath.Summarize(cut).AverageKbps, 6);
        Assert.Same(data, BitrateMath.Cut(data, 0, 10));
    }

    [Fact]
    public void Test_settings_are_kept_in_range()
    {
        var s = new DoushaMediaCenter.Settings.QualityTestSettings
        {
            SpanSeconds = double.NaN, Spans = 0, SkipStart = 70, SkipEnd = 50, Crfs = [24, 60, 20, -1, 24],
        }.Normalized();
        Assert.Equal((5, 1, 70, 20), (s.SpanSeconds, s.Spans, s.SkipStart, s.SkipEnd));
        Assert.Equal([20, 24], s.Crfs);
        var back = System.Text.Json.JsonSerializer.Deserialize<DoushaMediaCenter.Settings.QualityTestSettings>(System.Text.Json.JsonSerializer.Serialize(s))!;
        Assert.Equal(s.Crfs, back.Crfs);
        Assert.Equal(s.SkipEnd, back.SkipEnd);
    }

    [Fact]
    public async Task Cpu_h264_full_measures_every_frame()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung("h264", 640, 360, 26, 0), 26,
            ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) => { }, CancellationToken.None);
        Assert.Equal([(0.0, 20.0)], r.Spans);
        Assert.InRange(r.Frames.Length, 478, 482);
        Assert.Equal(r.Bytes, r.EstBytes);
        await AssertVmafAsync(r);
        Assert.InRange(r.Frames[^1].Time, 19.8, 20.1);
    }

    [Theory]
    [InlineData(640, 360)]
    [InlineData(480, 270)]
    public async Task Gpu_vmaf_matches_the_cpu(int width, int height)
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        var plan = Plan("ultrafast");
        var rung = Rung("h265", width, height, 30, 0);
        var chain = QualityProbe.FilterChain(plan, rung, ProbeEncoder.Cpu);
        var encoded = Path.Combine(_dir, "s0.mp4");
        await TryRunFfmpeg(["-v", "error", "-y", "-i", clip, "-vf", chain, .. QualityProbe.CpuArgs(plan, rung, 30, 24), encoded]);
        if (!await HasGpuVmafAsync())
            return;
        var gpu = await QualityProbe.GpuVmafAsync(clip, encoded, plan, chain, "yuv420p10le", null, "gpu.json", _dir, 480, _ => { }, CancellationToken.None);
        var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe",
            ["-v", "error", "-y", .. CpuVmafArgs(clip, encoded, chain, "yuv420p10le", "cpu.json")], _dir, _ => { }, CancellationToken.None);
        Assert.True(exit == 0, error);
        var cpu = QualityProbe.ReadFrameVmaf(Path.Combine(_dir, "cpu.json"))!;
        Assert.Equal(cpu.Length, gpu.Length);
        Assert.All(cpu.Zip(gpu), p => Assert.Equal(p.First, p.Second, 0.1f));
    }

    /// <summary>The CPU reference the GPU scores are compared with.</summary>
    private static List<string> CpuVmafArgs(string source, string encoded, string chain, string format, string log)
    {
        var compare = $"format={format},settb=1/25,setpts=N";
        return ["-i", source, "-i", encoded, "-filter_complex",
            $"[0:V:0]{chain},{compare}[r];[1:v]{compare}[d];[d][r]libvmaf=log_fmt=json:log_path={log}:n_threads=4", "-f", "null", "-"];
    }

    [Fact]
    public async Task A_tonemapped_source_is_piped_to_the_gpu()
    {
        var clip = Path.Combine(_dir, "hdr.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=4",
                "-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc:range=tv",
                "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "log-level=error:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc", clip))
            return;
        var plan = Plan("ultrafast", tonemap: true);
        var rung = Rung("h265", 480, 270, 24, 0);
        var chain = QualityProbe.FilterChain(plan, rung, ProbeEncoder.Cpu);
        var encoded = Path.Combine(_dir, "s0.mp4");
        Assert.True(await TryRunFfmpeg(["-v", "error", "-y", "-ss", "1", "-t", "2", "-i", clip, "-vf", chain,
            .. QualityProbe.CpuArgs(plan, rung, 24, 24), encoded]));
        if (!await HasGpuVmafAsync())
            return;
        var gpu = await QualityProbe.GpuVmafAsync(clip, encoded, plan, chain, "yuv420p10le", (1, 2), "gpu.json", _dir, 48, _ => { }, CancellationToken.None);
        var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe", ["-v", "error", "-y", "-ss", "1", "-t", "2",
            .. CpuVmafArgs(clip, encoded, chain, "yuv420p10le", "cpu.json")], _dir, _ => { }, CancellationToken.None);
        Assert.True(exit == 0, error);
        var cpu = QualityProbe.ReadFrameVmaf(Path.Combine(_dir, "cpu.json"))!;
        Assert.Equal(48, cpu.Length);
        Assert.All(cpu.Zip(gpu), p => Assert.Equal(p.First, p.Second, 0.1f));
    }

    [Fact]
    public async Task Full_keeps_the_encode_when_asked()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        var kept = Path.Combine(_dir, "kept", "full.mp4");
        await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung("h264", 640, 360, 26, 0), 26,
            ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) => { }, CancellationToken.None, kept);
        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(kept + ".tmp"));
        var streams = 0;
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffprobe.exe"))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-select_streams", "v", "-show_entries", "stream=index", "-of", "csv=p=0", kept })
            start.ArgumentList.Add(a);
        using (var process = Process.Start(start)!)
        {
            var err = process.StandardError.ReadToEndAsync();
            while (await process.StandardOutput.ReadLineAsync() is { Length: > 0 })
                streams++;
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await err);
        }
        Assert.Equal(1, streams);

        var skipped = Path.Combine(_dir, "kept", "sample.mp4");
        await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung("h264", 640, 360, 26, 0), 26,
            ProbeEncoder.Cpu, ProbeScope.Sample, 20, (_, _) => { }, CancellationToken.None, skipped);
        Assert.False(File.Exists(skipped));
    }

    /// <summary>A whole file is compared segment by segment while it is encoded; the result is that of comparing it as a whole.</summary>
    [Theory]
    [InlineData("h264", 0, ProbeEncoder.Cpu)]
    [InlineData("h265", 0, ProbeEncoder.Cpu)]
    [InlineData("h265", 0.5, ProbeEncoder.Cpu)]
    [InlineData("h265", 0, ProbeEncoder.Gpu)]
    [InlineData("h264", 0, ProbeEncoder.Gpu)]
    public async Task Full_is_measured_while_it_is_encoded(string codec, double videoStart, ProbeEncoder encoder)
    {
        // 23.976 fps: segments differ in length. A sound track from 0 and video from later shifts the clock.
        var clip = Path.Combine(_dir, "moving.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-itsoffset", videoStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001:duration=50,noise=alls=12:allf=t",
                "-f", "lavfi", "-i", "sine=duration=50", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-c:a", "aac", clip))
            return;
        if (encoder == ProbeEncoder.Gpu && !await HasGpuVmafAsync())
            return;
        var plan = Plan("ultrafast");
        var rung = Rung(codec, 640, 360, 30, 0);
        var kept = Path.Combine(_dir, "kept.mp4");
        var live = new LiveProbe();
        Assert.Null(live.Take());
        var r = await QualityProbe.RunAsync("sha", clip, plan, rung, 30, encoder, ProbeScope.Full, 50 + videoStart, (_, _) => { },
            CancellationToken.None, kept, live: live);
        var end = live.Take()!.Record!;
        Assert.Equal(r.Frames.Select(f => f.Size), end.Frames.Select(f => f.Size));
        Assert.All(r.Frames.Zip(end.Frames), p => Assert.Equal(p.First.Time, p.Second.Time, 0.002));
        Assert.Equal(videoStart, r.Frames[0].Time, 0.03);
        if (!await HasGpuVmafAsync())
            return;
        Assert.Equal(r.Frames.Select(f => f.Vmaf), end.Frames.Select(f => f.Vmaf));  // no fallback to the whole file
        var whole = await QualityProbe.GpuVmafAsync(clip, kept, plan, QualityProbe.FilterChain(plan, rung, ProbeEncoder.Cpu),
            codec == "h264" ? "yuv420p" : "yuv420p10le", null, "whole.json", _dir, r.Frames.Length, _ => { }, CancellationToken.None);
        // Only the frame at the edge of a batch may differ (VMAF looks at the neighboring frames): at most one per segment and side.
        var off = r.Frames.Select((f, i) => Math.Abs(f.Vmaf - whole[i])).ToList();
        Assert.True(off.Count(d => d > 0.1) <= 18, $"{off.Count(d => d > 0.1)} frames differ, max {off.Max()}");
        Assert.Equal(whole.Average(), r.MeanVmaf!.Value, 0.1);
    }

    /// <summary>Converted, the encode has the new rate and is compared with equally converted frames, segment by segment.</summary>
    [Theory]
    [InlineData("24000/1001", 60.0, 0.5, ProbeEncoder.Cpu)]
    [InlineData("60", 24.0, 0, ProbeEncoder.Cpu)]
    [InlineData("60", 30.0, 0.5, ProbeEncoder.Gpu)]
    [InlineData("variable", 30.0, 0, ProbeEncoder.Gpu)]
    [InlineData("variable", null, 0, ProbeEncoder.Gpu)]
    public async Task A_converted_frame_rate_is_measured_against_converted_frames(string rate, double? fps, double videoStart, ProbeEncoder encoder)
    {
        var clip = Path.Combine(_dir, "rate.mkv");
        var variable = rate == "variable";
        // 60 fps with every third to sixth frame of changing stretches left out.
        if (!await TryRunFfmpeg("-v", "error", "-y", "-itsoffset", videoStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-f", "lavfi", "-i", $"testsrc2=size=640x360:rate={(variable ? "60" : rate)}:duration=40"
                + (variable ? ",select='not(mod(n,3+mod(floor(n/200),4)))'" : ""),
                "-f", "lavfi", "-i", "sine=duration=40", "-fps_mode", "vfr", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-c:a", "aac", clip))
            return;
        if (!await HasGpuVmafAsync())
            return;
        var rung = Rung("h265", 640, 360, 24, 0) with { Fps = fps };
        var live = new LiveProbe();
        var kept = Path.Combine(_dir, "kept.mp4");
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), rung, 24, encoder, ProbeScope.Full, 40 + videoStart, (_, _) => { },
            CancellationToken.None, kept, live: live);
        Assert.Equal(r.Frames.Select(f => f.Vmaf), live.Take()!.Record!.Frames.Select(f => f.Vmaf));  // no fallback to the whole file
        Assert.True(r.MeanVmaf > 85, $"VMAF {r.MeanVmaf}");
        Assert.Equal(videoStart, r.Frames[0].Time, 0.03);
        if (fps is { } wanted)
        {
            Assert.InRange(r.Frames.Length, 40 * wanted - 3, 40 * wanted + 3);
            Assert.All(r.Frames.Zip(r.Frames.Skip(1)), p => Assert.Equal(1 / wanted, p.Second.Time - p.First.Time, 0.002));
            // Packaged at the new rate, cut every 6 seconds.
            var directory = Path.Combine(_dir, "package");
            var manifest = await DoushaMediaCenter.Transcode.Adopt.AdoptPackager.RunAsync(new("sha", "job", clip, kept, rung, 6, [], [], directory),
                (_, _) => { }, CancellationToken.None);
            Assert.Equal(wanted, Assert.Single(manifest.Video).FrameRate);
            var lengths = File.ReadLines(Directory.EnumerateFiles(directory, rung.Id + ".m3u8", SearchOption.AllDirectories).Single())
                .Where(l => l.StartsWith("#EXTINF:")).Select(l => double.Parse(l[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToList();
            Assert.Equal(7, lengths.Count);
            Assert.All(lengths.SkipLast(1), l => Assert.Equal(6, l, 0.001));
        }
        var test = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), rung, 24, encoder, ProbeScope.Sample, 40 + videoStart, (_, _) => { },
            CancellationToken.None);
        Assert.True(test.MeanVmaf > 85, $"VMAF {test.MeanVmaf}");
        if (fps is { } f2)
            Assert.InRange(test.Frames.Length, 10 * f2 - 4, 10 * f2 + 4);
        Assert.Equal(r.Key, test.Key);
        Assert.Equal(fps != null, r.Key.Quality.EndsWith("fps"));
    }

    /// <summary>An opening at 23.976 must not make the encoder count the 29.97 behind it in its frames.</summary>
    [Theory]
    [InlineData("h265", ProbeEncoder.Gpu)]
    [InlineData("h264", ProbeEncoder.Cpu)]
    public async Task No_frame_is_lost_when_the_rate_rises(string codec, ProbeEncoder encoder)
    {
        var clip = Path.Combine(_dir, "rises.mkv");
        if (!await HasGpuVmafAsync() || !await TryRunFfmpeg("-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001:duration=4", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30000/1001:duration=26",
                "-filter_complex", "[0]settb=1/90000[a];[1]settb=1/90000[b];[a][b]concat=n=2,noise=alls=12:allf=t", "-fps_mode", "vfr",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", clip))
            return;
        var source = new List<double>();
        await QualityProbe.RunToolAsync("ffprobe.exe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", clip], null,
            l => source.Add(double.Parse(l.TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None);
        source.Sort();
        var live = new LiveProbe();
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung(codec, 640, 360, 24, 0), 24, encoder, ProbeScope.Full, 30, (_, _) => { },
            CancellationToken.None, Path.Combine(_dir, "kept.mp4"), live: live);
        Assert.Equal(source.Count, r.Frames.Length);
        Assert.All(source.Zip(r.Frames), p => Assert.Equal(p.First, p.Second.Time, 0.002));
        Assert.Equal(r.Frames.Select(f => f.Vmaf), live.Take()!.Record!.Frames.Select(f => f.Vmaf));  // no fallback to the whole file
        Assert.True(r.MeanVmaf > 85, $"VMAF {r.MeanVmaf}");
        var test = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung(codec, 640, 360, 24, 0), 24, encoder, ProbeScope.Sample, 30, (_, _) => { },
            CancellationToken.None);
        Assert.True(test.MeanVmaf > 85, $"VMAF {test.MeanVmaf}");
    }

    /// <summary>The encoder is told the rate the file begins with; its cap must hold at the later, higher one.</summary>
    [Theory]
    [InlineData("h265", ProbeEncoder.Gpu)]
    [InlineData("h264", ProbeEncoder.Gpu)]
    [InlineData("h265", ProbeEncoder.Cpu)]
    [InlineData("h264", ProbeEncoder.Cpu)]
    public async Task The_cap_holds_when_the_rate_rises(string codec, ProbeEncoder encoder)
    {
        var clip = Path.Combine(_dir, "capped.mkv");
        if (!await HasGpuVmafAsync() || !await TryRunFfmpeg("-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001:duration=8", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30000/1001:duration=32",
                "-filter_complex", "[0]settb=1/90000[a];[1]settb=1/90000[b];[a][b]concat=n=2,noise=alls=40:allf=t", "-fps_mode", "vfr",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", clip))
            return;
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast"), Rung(codec, 640, 360, 18, 1500), 18, encoder, ProbeScope.Full, 40, (_, _) => { },
            CancellationToken.None, sourceFps: 30000 / 1001.0);
        Assert.Equal(1500, r.MaxKbps);
        var kbps = r.Frames.Where(f => f.Time is >= 14 and < 38).Sum(f => (long)f.Size) * 8 / 24_000.0;
        Assert.InRange(kbps, 1200, 1600);  // about 1300 also for a source of one rate, 1800 without the correction
    }

    [Fact]
    public void The_cap_follows_the_rate_the_encoder_is_told()
    {
        Assert.Equal(2000, QualityProbe.CapFor(2500, 24, 30));
        Assert.Equal(5000, QualityProbe.CapFor(2500, 60, 30));
        Assert.Equal(2500, QualityProbe.CapFor(2500, 29.97, 29.955));
        Assert.Equal(2500, QualityProbe.CapFor(2500, null, 30));
        const string input = "Input #0\n  Stream #0:0: Video: h264, 1280x720, 31520 kb/s, 28.42 fps, 23.98 tbr\n";
        Assert.Equal(23.98, QualityProbe.OutputFps(input + "Output #0, null\n  Stream #0:0: Video: wrapped_avframe, 200 kb/s, 23.98 fps, 90k tbn"));
        Assert.Null(QualityProbe.OutputFps(input));
    }

    /// <summary>VC-1 in WMV: packets without presentation times, first frame not at 0. A segment one frame off would score about 30.</summary>
    [Fact]
    public async Task A_source_without_presentation_times_is_compared_frame_by_frame()
    {
        if (!await HasGpuVmafAsync())
            return;
        var clip = Path.Combine(AppContext.BaseDirectory, "Fixtures", "no-pts.wmv");
        Assert.InRange(await QualityProbe.FirstFrameTimeAsync(clip, CancellationToken.None), 0.03, 0.2);
        var live = new LiveProbe();
        var r = await QualityProbe.RunAsync("sha", clip, Plan("ultrafast", seg: 1), Rung("h265", 320, 180, 18, 0), 18, ProbeEncoder.Cpu,
            ProbeScope.Full, 5, (_, _) => { }, CancellationToken.None, live: live);
        Assert.True(r.MeanVmaf > 85, $"VMAF {r.MeanVmaf}");
        Assert.Equal(r.Frames.Select(f => f.Vmaf), live.Take()!.Record!.Frames.Select(f => f.Vmaf));  // no fallback to the whole file
    }

    [Fact]
    public async Task A_running_full_encode_knows_the_rate_of_the_last_second()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        using var cts = new CancellationTokenSource();
        var live = new LiveProbe();
        Assert.Null(live.Rate);
        double? rate = null;
        var task = QualityProbe.RunAsync("sha", clip, Plan("veryslow"), Rung("h265", 640, 360, 20, 0), 20,
            ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) =>
            {
                if (live.Rate is not { } r || r <= 0)
                    return;
                rate = r;
                cts.Cancel();
            }, cts.Token, Path.Combine(_dir, "rate.mp4"), live: live);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.True(rate > 0);
    }

    [Fact]
    public async Task Cancelling_a_running_full_encode_leaves_nothing()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        using var cts = new CancellationTokenSource();
        var kept = Path.Combine(_dir, "never.mp4");
        var task = QualityProbe.RunAsync("sha", clip, Plan("veryslow"), Rung("h265", 640, 360, 20, 0), 20,
            ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) => cts.Cancel(), cts.Token, kept);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(File.Exists(kept));
    }

    [Fact]
    public void A_new_test_removes_those_made_with_other_settings()
    {
        var store = new QualityStore(Path.Combine(_dir, "store"));
        QualityRecord Make(string sha, string quality, double crf, ProbeScope scope, double start) => new()
        {
            Key = new QualityKey(sha, quality, crf, ProbeEncoder.Gpu), Scope = scope, SourceDuration = 100, MaxKbps = 0,
            Spans = [(start, start + 5)], Frames = [new ProbeFrame(start, 10, 90)], Created = DateTimeOffset.UtcNow,
        };
        store.Save(Make("a", "q", 20, ProbeScope.Sample, 10));  // other settings
        store.Save(Make("a", "q", 21, ProbeScope.Sample, 30));  // same settings
        store.Save(Make("a", "q", 22, ProbeScope.Full, 0));
        store.Save(Make("a", "other", 20, ProbeScope.Sample, 10));
        store.Save(Make("b", "q", 20, ProbeScope.Sample, 10));
        var latest = store.Save(Make("a", "q", 23, ProbeScope.Sample, 30));
        Assert.Equal(1, store.DeleteOtherSamples(latest));
        Assert.Equal([21.0, 22, 23], store.List("a", "q").Select(r => r.Key.Crf).Order());
        Assert.Single(store.List("a", "other"));
        Assert.Single(store.List("b"));
        Assert.Equal(0, store.DeleteOtherSamples(Make("a", "q", 22, ProbeScope.Full, 0)));
    }

    [Fact]
    public async Task Cancelling_stops_the_probe()
    {
        if (await MakeClipAsync() is not { } clip)
            return;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QualityProbe.RunAsync("sha", clip, Plan("ultrafast"),
            Rung("h264", 640, 360, 26, 0), 26, ProbeEncoder.Cpu, ProbeScope.Full, 20, (_, _) => { }, cts.Token));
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
}
