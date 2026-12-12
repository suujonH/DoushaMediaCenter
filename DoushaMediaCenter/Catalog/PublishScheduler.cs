using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Catalog;

/// <summary>
/// Decides when to publish: debounced automatic runs after data changes plus a manual "publish now".
/// Mode Catalog uploads catalog.db; mode Sync runs one pass of the sync service.
/// </summary>
public sealed class PublishScheduler : IDisposable
{
    readonly CatalogPublisher publisher;
    readonly SyncService sync;
    readonly JsonSettings<PipelineSettings> settings;

    public PublishScheduler(CatalogPublisher publisher, SyncService sync, JsonSettings<PipelineSettings> settings)
    {
        this.publisher = publisher;
        this.sync = sync;
        this.settings = settings;
        sync.StatusChanged += OnSyncStatusChanged;
    }

    static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly CancellationTokenSource _lifetime = new();
    CancellationTokenSource? _kick;
    volatile bool _busy;
    int _rerun;
    string _status = "";

    // Sync status changes outside a publish (60 s timer: offline, other MediaCenter, recovery) must reach the UI too.
    void OnSyncStatusChanged()
    {
        if (settings.Value.Publish.Mode == PublishMode.Sync && !_lifetime.IsCancellationRequested)
            Status = sync.Status;
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (_status == value)
                return;
            _status = value;
            StatusChanged?.Invoke();
        }
    }

    public event Action? StatusChanged;

    /// <summary>Requests an automatic publish; bursts collapse into one run 10 seconds after the last call.</summary>
    public void Kick()
    {
        if (!settings.Value.Publish.AutoPublish || _lifetime.IsCancellationRequested)
            return;
        var next = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Interlocked.Exchange(ref _kick, next)?.Cancel();
        _ = Task.Delay(Debounce, next.Token).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return Task.CompletedTask;
            if (!settings.Value.Publish.AutoPublish)
                return Task.CompletedTask;
            if (_busy)
            {
                // Do not stack runs: remember it and run once more when the current one ends.
                Interlocked.Exchange(ref _rerun, 1);
                return Task.CompletedTask;
            }
            return PublishNowAsync(_lifetime.Token);
        }, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Publishes now and returns the resulting status text; failures are reported, not thrown.</summary>
    public async Task<string> PublishNowAsync(CancellationToken ct = default)
    {
        try
        {
            await _gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return Status;
        }

        _busy = true;
        try
        {
            if (settings.Value.Publish.Mode == PublishMode.Sync)
            {
                await sync.RunOnceAsync(ct);
                Status = sync.Status;
            }
            else
            {
                Status = "发布中…";
                Status = await publisher.PublishAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Publish", e.Message);
            Status = $"发布失败：{e.Message}";
        }
        finally
        {
            _busy = false;
            _gate.Release();
        }

        // A kick arrived while we were running: schedule one more (debounced) run.
        if (Interlocked.Exchange(ref _rerun, 0) == 1)
            Kick();
        return Status;
    }

    public void Dispose()
    {
        sync.StatusChanged -= OnSyncStatusChanged;
        _lifetime.Cancel();
        _kick?.Dispose();
        _lifetime.Dispose();
    }
}
