using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

// Catalog mode writes catalog.db next to the test binaries, so the classes that use it must not overlap.
[CollectionDefinition(CatalogCollection.Name)]
public sealed class CatalogCollection
{
    public const string Name = "catalog publisher";
}

/// <summary>Manual publishing (no debounce wait). Sync mode counts lease calls on the fake backend as publishes.</summary>
[Collection(CatalogCollection.Name)]
public sealed class PublishSchedulerTests : IDisposable
{
    readonly SyncHarness _h = new();
    readonly PublishScheduler _scheduler;

    public PublishSchedulerTests()
    {
        // 409 keeps the fake cheap: every publish is exactly one lease call.
        _h.Backend.ConflictHolder = "x";
        _scheduler = new PublishScheduler(new CatalogPublisher(_h.Db.Database, _h.Settings), _h.Sync, _h.Settings);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task Sync_mode_runs_a_sync_pass_and_reports_its_status()
    {
        var status = await _scheduler.PublishNowAsync();

        Assert.Single(_h.Backend.To("lease"));
        Assert.Equal("另一个 MediaCenter 正在连接（x）", status);
        Assert.Equal(status, _scheduler.Status);
    }

    [Fact]
    public async Task Sync_mode_never_builds_a_catalog()
    {
        _h.Backend.ConflictHolder = null;

        var status = await _scheduler.PublishNowAsync();

        Assert.StartsWith("已同步 ", status);
        Assert.DoesNotContain("catalog.db", status);
    }

    [Fact]
    public async Task Catalog_mode_publishes_the_catalog_and_does_not_sync()
    {
        _h.Settings.Value.Publish.Mode = PublishMode.Catalog;
        _h.Settings.Value.Publish.BackendUrl = null; // build only, never upload

        var status = await _scheduler.PublishNowAsync();

        Assert.StartsWith("已生成 catalog.db", status);
        Assert.Empty(_h.Backend.Calls);
    }

    [Fact]
    public async Task Failure_is_reported_in_the_status_not_thrown()
    {
        _h.Settings.Value.Publish.Mode = PublishMode.Catalog;
        _h.Settings.Value.Publish.BackendUrl = "http://127.0.0.1:1"; // nothing listens here

        var status = await _scheduler.PublishNowAsync();

        Assert.StartsWith("发布失败：", status);
        Assert.Equal(status, _scheduler.Status);
        Assert.DoesNotContain(SyncHarness.Token, status);
    }

    [Fact]
    public async Task StatusChanged_is_raised()
    {
        var raised = 0;
        _scheduler.StatusChanged += () => raised++;

        await _scheduler.PublishNowAsync();

        Assert.True(raised >= 1);
    }

    [Fact]
    public async Task Manual_publish_works_when_AutoPublish_is_off()
    {
        _h.Settings.Value.Publish.AutoPublish = false;

        await _scheduler.PublishNowAsync();

        Assert.Single(_h.Backend.To("lease"));
    }

    [Fact]
    public async Task Concurrent_publishes_never_overlap()
    {
        var release = new TaskCompletionSource();
        _h.Backend.Gate = () => release.Task;

        var first = _scheduler.PublishNowAsync();
        var second = _scheduler.PublishNowAsync();
        await Task.Delay(300);
        Assert.Single(_h.Backend.To("lease")); // the second one waits for the first
        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, _h.Backend.MaxInFlight);
        Assert.Equal(2, _h.Backend.To("lease").Count);
    }

    [Fact]
    public async Task Cancelling_while_waiting_returns_the_current_status()
    {
        var release = new TaskCompletionSource();
        _h.Backend.Gate = () => release.Task;
        var running = _scheduler.PublishNowAsync();
        await Task.Delay(200);

        using var cts = new CancellationTokenSource(200);
        var status = await _scheduler.PublishNowAsync(cts.Token);

        Assert.Equal(_scheduler.Status, status);
        release.SetResult();
        await running;
        Assert.Single(_h.Backend.To("lease"));
    }
}

/// <summary>Kick is debounced for 10 seconds, so these tests are slow; each has its own class so they run in parallel.</summary>
public sealed class PublishSchedulerKickDebounceTests : IDisposable
{
    readonly SyncHarness _h = new();
    readonly PublishScheduler _scheduler;

    public PublishSchedulerKickDebounceTests()
    {
        _h.Backend.ConflictHolder = "x";
        _scheduler = new PublishScheduler(new CatalogPublisher(_h.Db.Database, _h.Settings), _h.Sync, _h.Settings);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task Bursts_of_kicks_collapse_into_one_publish_after_the_last_kick()
    {
        _scheduler.Kick();
        await Task.Delay(1500);
        _scheduler.Kick();
        await Task.Delay(1500);
        _scheduler.Kick();

        await Task.Delay(5000);
        Assert.Empty(_h.Backend.To("lease")); // still debouncing

        await WaitFor(() => _h.Backend.To("lease").Count >= 1, TimeSpan.FromSeconds(15));
        await Task.Delay(2000);
        Assert.Single(_h.Backend.To("lease"));
    }

    internal static async Task WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(100);
        Assert.True(condition(), "condition not reached in time");
    }
}

public sealed class PublishSchedulerKickDisabledTests : IDisposable
{
    readonly SyncHarness _h = new();
    readonly PublishScheduler _scheduler;

    public PublishSchedulerKickDisabledTests()
    {
        _h.Backend.ConflictHolder = "x";
        _h.Settings.Value.Publish.AutoPublish = false;
        _scheduler = new PublishScheduler(new CatalogPublisher(_h.Db.Database, _h.Settings), _h.Sync, _h.Settings);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task Kick_does_nothing_when_AutoPublish_is_off()
    {
        _scheduler.Kick();
        _scheduler.Kick();

        await Task.Delay(TimeSpan.FromSeconds(11.5));

        Assert.Empty(_h.Backend.Calls);
        Assert.Equal("", _scheduler.Status);
    }

    [Fact]
    public async Task Turning_AutoPublish_off_after_a_kick_cancels_the_run()
    {
        _h.Settings.Value.Publish.AutoPublish = true;
        _scheduler.Kick();
        _h.Settings.Value.Publish.AutoPublish = false;

        await Task.Delay(TimeSpan.FromSeconds(11.5));

        Assert.Empty(_h.Backend.Calls);
    }
}

public sealed class PublishSchedulerRerunTests : IDisposable
{
    readonly SyncHarness _h = new();
    readonly PublishScheduler _scheduler;

    public PublishSchedulerRerunTests()
    {
        _h.Backend.ConflictHolder = "x";
        _scheduler = new PublishScheduler(new CatalogPublisher(_h.Db.Database, _h.Settings), _h.Sync, _h.Settings);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task A_kick_that_fires_while_publishing_does_not_overlap_and_reruns_afterwards()
    {
        var release = new TaskCompletionSource();
        _h.Backend.Gate = () => release.Task;

        var running = _scheduler.PublishNowAsync();
        await Task.Delay(300);
        _scheduler.Kick();

        // The debounce fires while the first publish is still held open: no second one may start.
        await Task.Delay(TimeSpan.FromSeconds(11.5));
        Assert.Single(_h.Backend.To("lease"));
        Assert.Equal(1, _h.Backend.MaxInFlight);

        _h.Backend.Gate = null;
        release.SetResult();
        await running;

        // The remembered request becomes one more (debounced) publish.
        await PublishSchedulerKickDebounceTests.WaitFor(() => _h.Backend.To("lease").Count >= 2, TimeSpan.FromSeconds(20));
        await Task.Delay(1000);
        Assert.Equal(2, _h.Backend.To("lease").Count);
        Assert.Equal(1, _h.Backend.MaxInFlight);
    }
}
