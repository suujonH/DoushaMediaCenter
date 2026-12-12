using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Storages;

/// <summary>Deletes storage objects queued in PendingPurge once they are due: at start, then every 5 minutes.</summary>
public sealed class PurgeService(PurgeStore store, StorageStore storages, Func<StorageRecord, IStorageClient> factory) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;

    public void Start() =>
        _timer ??= new Timer(_ => _ = RunOnceAsync(_cts.Token), null, TimeSpan.Zero, TimeSpan.FromMinutes(5));

    public async Task RunOnceAsync(CancellationToken ct)
    {
        // One pass at a time; a pass that overlaps the timer is skipped.
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return;
        try
        {
            foreach (var row in store.Due(DateTimeOffset.UtcNow))
            {
                if (ct.IsCancellationRequested)
                    return;
                try
                {
                    var storage = storages.Get(row.StorageId);
                    if (storage is null)
                    {
                        store.Done(row.Id);
                        continue;
                    }
                    using var client = factory(storage);
                    if (row.IsPrefix)
                        await client.DeletePrefixAsync(row.Target, ct).ConfigureAwait(false);
                    else
                        await client.DeleteAsync(row.Target, ct).ConfigureAwait(false);
                    store.Done(row.Id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Warning("Purge", $"Delete {row.Target} ({row.Reason}) failed: {ex.Message}");
                    store.Failed(row.Id, ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning("Purge", $"Purge pass failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _cts.Cancel();
    }
}
