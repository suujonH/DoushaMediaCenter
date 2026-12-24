using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Sync;

/// <summary>
/// Builds the backend configuration. Storage keys are included only where the backend signs the URLs itself
/// (<see cref="AccessMode.Backend"/>); Worker storages get the Worker's address and admin secret instead.
/// </summary>
public static class SyncConfigBuilder
{
    public static SyncConfig Build(IEnumerable<StorageRecord> storages, WorkerDeployment? worker,
        IEnumerable<(string Id, string? ImageStorageId)> libraries)
    {
        var list = new List<ConfigStorage>();
        foreach (var storage in storages)
        {
            if (!storage.IsObject || storage.AccessMode == AccessMode.None)
                continue;
            var record = storage;
            try
            {
                record = StorageClients.Effective(storage);
            }
            catch (Exception e)
            {
                Log.Warning("Sync", $"Skipped storage {storage.Id} in the backend config: {e.Message}");
                continue;
            }

            // The access mode alone decides the delivery; older records may say otherwise.
            var direct = record.AccessMode == AccessMode.Backend;
            list.Add(new ConfigStorage(record.Id, record.Kind == StorageKind.R2 ? "R2" : "S3", record.Bucket, record.Endpoint, record.Region,
                record.UseHttp, record.ForcePathStyle, record.AccessMode.ToString(), (direct ? Delivery.Hmac : Delivery.Proxy).ToString(),
                record.HmacTtlSeconds, record.CacheControl, record.IsDefaultStreaming,
                direct ? record.AccessKeyId : null, direct ? record.SecretAccessKey : null, direct ? record.SessionToken : null));
        }

        ConfigWorker? deployed = null;
        if (worker is { IsReady: true, Url: { } url, AdminSecret: { Length: > 0 } secret }
            && list.Any(s => s.AccessMode == nameof(AccessMode.Worker)))
            deployed = new ConfigWorker(url, secret);

        return new SyncConfig(list, deployed, libraries.Select(l => new ConfigLibrary(l.Id, l.ImageStorageId)).ToList());
    }
}
