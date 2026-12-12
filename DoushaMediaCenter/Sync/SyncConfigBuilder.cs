using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Sync;

/// <summary>Builds the public backend configuration; credentials are never part of it.</summary>
public static class SyncConfigBuilder
{
    public static SyncConfig Build(IEnumerable<StorageRecord> storages, IEnumerable<(string Id, string Name, string TokenHash)> workers)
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

            list.Add(new ConfigStorage(record.Id, record.Kind == StorageKind.R2 ? "R2" : "S3", record.Bucket, record.Endpoint, record.Region,
                record.UseHttp, record.ForcePathStyle, record.AccessMode.ToString(), (record.Delivery ?? Delivery.Hmac).ToString(),
                record.HmacTtlSeconds, record.CacheControl, record.IsDefaultStreaming));
        }

        return new SyncConfig(list, workers.Select(w => new ConfigWorker(w.Id, w.Name, w.TokenHash)).ToList());
    }
}
