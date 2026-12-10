using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Records local files: each new or changed file gets a "获取元数据" task group in the task center.</summary>
public sealed class FileRegistry(ResourceDatabase database, TaskCenter tasks)
{
    private readonly MetadataGroup.Stores _stores =
        new(new FileStore(database), new MediaInfoStore(database));

    /// <summary>
    /// Queues metadata work per file. A recorded file with the same size and last-write time (wherever it was)
    /// supplies the hash without rehashing; if its info is recorded too, the file gets no task at all.
    /// </summary>
    public async Task RegisterAllAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (tasks.Tasks.OfType<MetadataGroup>().Any(t => t.IsActive && string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;
                var cached = await Task.Run(() => _stores.Files.FindHash(info.Length, new DateTimeOffset(info.LastWriteTimeUtc)));
                if (cached != null)
                {
                    // Same content wherever it is now (only size and last-write time are compared); dropped
                    // again by the user, so it counts as added even if it was only a derived file before.
                    await Task.Run(() => _stores.Files.MarkImported(cached));
                    if (await Task.Run(() => _stores.MediaInfo.Has(cached)))
                    {
                        Log.Debug("Files", $"Already recorded, skipped: {path}");
                        continue;
                    }
                    Log.Debug("Files", $"Hash taken from cache: {path}");
                }
                tasks.Enqueue(new MetadataGroup(path, cached, _stores));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Log.Warning("Files", $"Could not check {path}: {e.Message}");
            }
        }
    }
}
