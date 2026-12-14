using System.Diagnostics;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class SizeEstimatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dousha-test-" + Guid.NewGuid().ToString("N"));

    public SizeEstimatorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static TranscodePlan Plan(bool deinterlace = false, bool tonemap = false) =>
        new(6, "default", [], [], [], tonemap, deinterlace);

    private static VideoRung Rung(string codec = "h265", int width = 1920, int height = 1080, double crf = 26, int maxKbps = 4000) =>
        new($"{height}-{codec}", codec, width, height, crf, maxKbps);

    // Extrapolate

    [Fact]
    public void Extrapolate_scales_sample_bytes_to_the_full_duration()
    {
        var point = SizeEstimator.Extrapolate(26, 1_250_000, 10, 0, 100);
        Assert.Equal(1000, point.Kbps, 6);
        Assert.False(point.Capped);
        Assert.Equal((long)(1000 * 125 * 100), point.EstBytes);
    }

    [Fact]
    public void Extrapolate_clamps_to_the_rung_cap()
    {
        var point = SizeEstimator.Extrapolate(26, 1_250_000, 10, 800, 100);
        Assert.Equal(800, point.Kbps);
        Assert.True(point.Capped);
        Assert.Equal(800L * 125 * 100, point.EstBytes);
    }

    [Fact]
    public void Extrapolate_without_sample_time_is_zero()
    {
        var point = SizeEstimator.Extrapolate(26, 1000, 0, 800, 100);
        Assert.Equal(0, point.EstBytes);
        Assert.False(point.Capped);
    }

    // EncoderArgs

    [Fact]
    public void Nvenc_args_use_cq_and_k_suffixed_caps()
    {
        var hevc = SizeEstimator.EncoderArgs(EstimateEncoder.HevcNvenc, Rung(maxKbps: 4000), 24.5).ToList();
        Assert.Equal("hevc_nvenc", hevc[hevc.IndexOf("-c:v") + 1]);
        Assert.Equal("24.5", hevc[hevc.IndexOf("-cq") + 1]);
        Assert.Equal("main10", hevc[hevc.IndexOf("-profile:v") + 1]);
        Assert.Equal("4000k", hevc[hevc.IndexOf("-maxrate") + 1]);
        Assert.Equal("8000k", hevc[hevc.IndexOf("-bufsize") + 1]);
        Assert.Equal(["-f", "hevc"], hevc.TakeLast(2));

        var h264 = SizeEstimator.EncoderArgs(EstimateEncoder.H264Nvenc, Rung("h264"), 20).ToList();
        Assert.Equal("h264_nvenc", h264[h264.IndexOf("-c:v") + 1]);
        Assert.Equal("high", h264[h264.IndexOf("-profile:v") + 1]);
        Assert.Equal(["-f", "h264"], h264.TakeLast(2));
    }

    [Fact]
    public void X265_args_put_the_cap_in_x265_params()
    {
        var args = SizeEstimator.EncoderArgs(EstimateEncoder.X265, Rung(maxKbps: 3000), 26).ToList();
        Assert.Equal("libx265", args[args.IndexOf("-c:v") + 1]);
        Assert.Equal("26", args[args.IndexOf("-crf") + 1]);
        Assert.Equal("log-level=error:vbv-maxrate=3000:vbv-bufsize=6000", args[args.IndexOf("-x265-params") + 1]);
        Assert.DoesNotContain("-maxrate", args);
        Assert.Equal(["-f", "hevc"], args.TakeLast(2));
    }

    [Fact]
    public void X264_args_use_crf_and_k_suffixed_caps()
    {
        var args = SizeEstimator.EncoderArgs(EstimateEncoder.X264, Rung("h264", maxKbps: 2500), 23).ToList();
        Assert.Equal("libx264", args[args.IndexOf("-c:v") + 1]);
        Assert.Equal("23", args[args.IndexOf("-crf") + 1]);
        Assert.Equal("2500k", args[args.IndexOf("-maxrate") + 1]);
        Assert.Equal("5000k", args[args.IndexOf("-bufsize") + 1]);
        Assert.Equal(["-f", "h264"], args.TakeLast(2));
    }

    [Theory]
    [InlineData(EstimateEncoder.HevcNvenc)]
    [InlineData(EstimateEncoder.H264Nvenc)]
    [InlineData(EstimateEncoder.X265)]
    [InlineData(EstimateEncoder.X264)]
    public void Zero_cap_adds_no_rate_limit(EstimateEncoder encoder)
    {
        var args = SizeEstimator.EncoderArgs(encoder, Rung(maxKbps: 0), 26).ToList();
        Assert.DoesNotContain("-maxrate", args);
        Assert.DoesNotContain("-bufsize", args);
        Assert.DoesNotContain(args, a => a.Contains("vbv-"));
    }

    // FilterChain

    [Fact]
    public void Filter_chain_orders_deinterlace_tonemap_scale()
    {
        var chain = SizeEstimator.FilterChain(Plan(deinterlace: true, tonemap: true), Rung(), EstimateEncoder.X265);
        var bwdif = chain.IndexOf("bwdif=mode=send_frame:deint=interlaced", StringComparison.Ordinal);
        var tonemap = chain.IndexOf("tonemap=tonemap=hable", StringComparison.Ordinal);
        var scale = chain.IndexOf("scale=w=1920:h=1080:flags=lanczos,setsar=1,format=yuv420p10le", StringComparison.Ordinal);
        Assert.True(bwdif == 0 && bwdif < tonemap && tonemap < scale);
        Assert.True(chain.EndsWith("format=yuv420p10le", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(EstimateEncoder.HevcNvenc, "p010le")]
    [InlineData(EstimateEncoder.H264Nvenc, "yuv420p")]
    [InlineData(EstimateEncoder.X265, "yuv420p10le")]
    [InlineData(EstimateEncoder.X264, "yuv420p")]
    public void Filter_chain_pixel_format_follows_the_encoder(EstimateEncoder encoder, string pix)
    {
        var chain = SizeEstimator.FilterChain(Plan(), Rung(), encoder);
        Assert.Equal($"scale=w=1920:h=1080:flags=lanczos,setsar=1,format={pix}", chain);
    }

    [Fact]
    public void Filter_chain_uses_auto_size_for_zero_dimensions()
    {
        var chain = SizeEstimator.FilterChain(Plan(), Rung(width: 0, height: 0), EstimateEncoder.X264);
        Assert.StartsWith("scale=w=-2:h=-2:", chain);
    }

    // Crfs / CacheKey / cache

    [Fact]
    public void Crfs_surround_the_preset_and_clamp()
    {
        Assert.Equal([24.0, 25.0, 26.0, 27.0, 28.0], SizeEstimator.Crfs(Rung(crf: 26)));
        Assert.Equal([0.0, 1.0, 2.0, 3.0], SizeEstimator.Crfs(Rung(crf: 1)));
    }

    [Fact]
    public void Cache_key_changes_with_rung_and_duration()
    {
        var plan = Plan();
        var key = SizeEstimator.CacheKey(plan, Rung(), 100);
        Assert.Equal(16, key.Length);
        Assert.Equal(key, SizeEstimator.CacheKey(plan, Rung(), 100));
        Assert.NotEqual(key, SizeEstimator.CacheKey(plan, Rung(maxKbps: 5000), 100));
        Assert.NotEqual(key, SizeEstimator.CacheKey(plan, Rung(crf: 28), 100));
        Assert.NotEqual(key, SizeEstimator.CacheKey(plan, Rung(), 101));
        Assert.NotEqual(key, SizeEstimator.CacheKey(Plan(deinterlace: true), Rung(), 100));
        Assert.NotEqual(key, SizeEstimator.CacheKey(Plan(tonemap: true), Rung(), 100));
    }

    [Fact]
    public void Bad_cache_file_is_ignored()
    {
        var estimator = new SizeEstimator(_dir);
        var plan = Plan();
        var rung = Rung();
        Assert.Null(estimator.LoadCached("abc", plan, rung, 100));
        File.WriteAllText(Path.Combine(_dir, $"abc-{SizeEstimator.CacheKey(plan, rung, 100)}.json"), "{ not json");
        Assert.Null(estimator.LoadCached("abc", plan, rung, 100));
    }

    // Integration (needs ffmpeg; skipped when missing)

    [Fact]
    public async Task X264_estimate_decreases_with_crf_and_is_cached()
    {
        var clip = Path.Combine(_dir, "clip.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=20",
                "-c:v", "libx264", "-preset", "ultrafast", clip))
            return;
        var estimator = new SizeEstimator(Path.Combine(_dir, "estimates"));
        var plan = Plan();
        var rung = Rung("h264", 640, 360, 26, 0);
        var estimate = await estimator.EstimateAsync("sha", clip, plan, rung, 20, _ => { }, CancellationToken.None, EstimateEncoder.X264);
        Assert.Equal(5, estimate.Points.Count);
        Assert.Equal("CPU 估算", estimate.Label);
        for (var i = 1; i < estimate.Points.Count; i++)
            Assert.True(estimate.Points[i - 1].EstBytes > estimate.Points[i].EstBytes);
        // Every CRF is measured on the same frames: VMAF is set, in range, and does not rise with the CRF.
        Assert.All(estimate.Points, p => Assert.InRange(p.Vmaf ?? -1, 0, 100));
        Assert.True(estimate.Points[0].Vmaf >= estimate.Points[^1].Vmaf);
        var cached = estimator.LoadCached("sha", plan, rung, 20);
        Assert.NotNull(cached);
        Assert.Equal(estimate.Points, cached.Points);
        Assert.Equal(estimate.Label, cached.Label);
    }

    [Fact]
    public async Task Default_encoder_estimate_yields_five_points_with_vmaf_with_or_without_nvenc()
    {
        var clip = Path.Combine(_dir, "clip.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=20",
                "-c:v", "libx264", "-preset", "ultrafast", clip))
            return;
        var estimator = new SizeEstimator(Path.Combine(_dir, "estimates"));
        var estimate = await estimator.EstimateAsync("sha", clip, Plan(), Rung("h265", 640, 360, 26, 0), 20, _ => { }, CancellationToken.None);
        Assert.Equal(5, estimate.Points.Count);
        Assert.All(estimate.Points, p => Assert.NotNull(p.Vmaf));
        Assert.Contains(estimate.Label, new[] { "GPU 估算", "CPU 估算" });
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
