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
    /// Queues metadata work per file. A File row with the same size and last-write time supplies the hash without
    /// rehashing; a file whose hash and streams are both known gets no task at all.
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
                if (cached != null && await Task.Run(() => _stores.MediaInfo.Has(cached)))
                {
                    Log.Debug("Files", $"Already recorded, skipped: {path}");
                    continue;
                }
                if (cached != null)
                    Log.Debug("Files", $"Hash taken from cache: {path}");
                tasks.Enqueue(new MetadataGroup(path, cached, _stores));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Log.Warning("Files", $"Could not check {path}: {e.Message}");
            }
        }
    }
}
