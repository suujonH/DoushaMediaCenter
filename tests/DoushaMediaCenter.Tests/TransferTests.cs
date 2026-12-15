using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>上传 settings: the shared rate limiter, defaults / old-file compatibility, the Transfer pool size.</summary>
public sealed class TransferTests
{
    [Fact]
    public void Unlimited_never_waits()
    {
        var limiter = new RateLimiter();
        Assert.Equal(0, limiter.BytesPerSecond);
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1L << 40));
    }

    [Fact]
    public void Limit_spaces_out_bytes_on_a_fake_clock()
    {
        long now = 0;
        var limiter = new RateLimiter(() => now) { BytesPerSecond = 1000 };

        // First chunk goes at once; each further one waits for the bytes before it.
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(500));
        Assert.Equal(TimeSpan.FromSeconds(0.5), limiter.Reserve(500));
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.Reserve(1000));

        // Time passes: the debt is repaid and the next chunk is free again.
        now = TimeSpan.FromSeconds(10).Ticks;
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1000));
        Assert.Equal(TimeSpan.FromSeconds(1), limiter.Reserve(1));
    }

    [Fact]
    public void Concurrent_callers_share_one_budget()
    {
        long now = 0;
        var limiter = new RateLimiter(() => now) { BytesPerSecond = 100 };
        Parallel.For(0, 10, _ => limiter.Reserve(100));
        // 1000 bytes at 100 B/s: the next reservation waits for the other ten seconds' worth.
        Assert.Equal(TimeSpan.FromSeconds(10), limiter.Reserve(100));
    }

    [Fact]
    public void Setting_the_limit_applies_to_the_next_wait()
    {
        long now = 0;
        var limiter = new RateLimiter(() => now) { BytesPerSecond = 10 };
        limiter.Reserve(1000);
        limiter.BytesPerSecond = 0;
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1000));
        limiter.BytesPerSecond = 1000;
        Assert.Equal(TimeSpan.Zero, limiter.Reserve(1000));
    }

    [Fact]
    public async Task Real_clock_rate_is_respected()
    {
        var limiter = new RateLimiter { BytesPerSecond = 100_000 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
            await limiter.WaitAsync(10_000, CancellationToken.None);
        // 60 kB at 100 kB/s: the last chunk starts after ~0.5 s (the first is free).
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.4, 2.0);
    }

    [Fact]
    public void Throttle_Apply_converts_KBps_to_bytes()
    {
        var upload = Throttle.Upload.BytesPerSecond;
        var download = Throttle.Download.BytesPerSecond;
        try
        {
            Throttle.Apply(new TransferSettings { UploadLimitKBps = 2, DownloadLimitKBps = 0 });
            Assert.Equal(2048, Throttle.Upload.BytesPerSecond);
            Assert.Equal(0, Throttle.Download.BytesPerSecond);
        }
        finally
        {
            Throttle.Upload.BytesPerSecond = upload;
            Throttle.Download.BytesPerSecond = download;
        }
    }

    [Fact]
    public void Defaults_and_old_json_still_load()
    {
        var defaults = new PipelineSettings().Transfer;
        Assert.Equal(2, defaults.MaxConcurrentUploads);
        Assert.Equal(0, defaults.UploadLimitKBps);
        Assert.Equal(0, defaults.DownloadLimitKBps);

        var old = JsonSerializer.Deserialize<PipelineSettings>("""{"ConfirmOnAdd":false,"Storage":{"ArchiveRoot":"\\\\nas\\a"}}""")!;
        Assert.Equal(2, old.Transfer.MaxConcurrentUploads);
        Assert.Equal(@"\\nas\a", old.Storage.ArchiveRoot);  // a removed field (ConfirmOnAdd) does not stop it loading

        var parsed = JsonSerializer.Deserialize<PipelineSettings>("""{"Transfer":{"MaxConcurrentUploads":5,"UploadLimitKBps":300}}""")!;
        Assert.Equal(5, parsed.Transfer.MaxConcurrentUploads);
        Assert.Equal(300, parsed.Transfer.UploadLimitKBps);
    }

    [Fact]
    public void Concurrent_uploads_are_clamped()
    {
        Assert.Equal(1, new TransferSettings { MaxConcurrentUploads = 0 }.EffectiveMaxUploads);
        Assert.Equal(8, new TransferSettings { MaxConcurrentUploads = 99 }.EffectiveMaxUploads);
    }

    [Fact]
    public void Transfer_pool_follows_the_setting()
    {
        using var db = new TestDatabase();
        var settings = new JsonSettings<PipelineSettings>($"transfer-test-{Guid.NewGuid():N}.json");
        settings.Value.Transfer.MaxConcurrentUploads = 4;
        var tasks = new TaskCenter();
        var service = new TranscodeService(db.Database, settings, tasks, new DoushaMediaCenter.Library.FileRegistry(db.Database, tasks),
            new DoushaMediaCenter.Storages.StorageStore(db.App));
        Assert.Equal(4, tasks.Scheduler.GetCapacity(ResourcePools.Transfer));

        settings.Value.Transfer.MaxConcurrentUploads = 1;
        service.ApplyTransferSettings();
        Assert.Equal(1, tasks.Scheduler.GetCapacity(ResourcePools.Transfer));

        // Out-of-range values are clamped rather than starving or flooding the pool.
        settings.Value.Transfer.MaxConcurrentUploads = 50;
        service.ApplyTransferSettings();
        Assert.Equal(TransferSettings.MaxUploadsLimit, tasks.Scheduler.GetCapacity(ResourcePools.Transfer));

        Assert.Equal(1, tasks.Scheduler.GetCapacity(ResourcePools.Encoder));
        settings.Value.MaxConcurrentEncodes = 3;
        service.ApplyEncodeSettings();
        Assert.Equal(3, tasks.Scheduler.GetCapacity(ResourcePools.Encoder));
    }
}
