using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Records local files: each new or changed file gets a "获取元数据" task group in the task center.</summary>
public sealed class FileRegistry(ResourceDatabase database, TaskCenter tasks)
{
    private readonly MetadataGroup.Stores _stores =
        new(new FileStore(database), new MediaInfoStore(database), PacketSizeStore.Default);
    /// <summary>Hash of a file at a path of the archive, which is trusted unread; null for any other path.</summary>
    internal Func<string, string?> ArchivedAs { get; set; } = _ => null;

    private readonly NfoImporter _nfo = new(new ScrapeStore(database));
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MetadataGroup> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The running metadata group of a file (full path, case-insensitive), or null.</summary>
    public MetadataGroup? Active(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return _active.TryGetValue(path, out var group) && group.IsActive ? group : null;
    }

    /// <summary>Hash of a recorded file with the same size and last-write time, or null (blocking DB read; call off the UI thread).</summary>
    public string? RecordedHash(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? _stores.Files.FindHash(info.Length, new DateTimeOffset(info.LastWriteTimeUtc)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    /// <summary>
    /// Queues metadata work per file. A recorded file with the same size and last-write time (wherever it was)
    /// supplies the hash without rehashing; if its info is recorded too, the file gets no task at all.
    /// </summary>
    public async Task RegisterAllAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (await StartAsync(path) is (_, { } group))
                _ = group.Completion.ContinueWith(_ => ImportNfo(group), TaskScheduler.Default);
        }
    }

    /// <summary>A hashed file has its record, whatever became of the rest of its metadata.</summary>
    private void ImportNfo(MetadataGroup group)
    {
        if (group.Sha256 is { } sha256)
            _nfo.Import(sha256, group.FilePath);
    }

    /// <summary>
    /// Records one file like <see cref="RegisterAllAsync"/> and waits until its info is saved. Returns the file's
    /// hash, or null if it is missing, unreadable or its metadata task failed (or, with <paramref name="requireVideo"/>,
    /// it has no video stream).
    /// </summary>
    public async Task<string?> EnsureRecordedAsync(string path, bool requireVideo = true)
    {
        var started = await StartAsync(path);
        if (started is not (var sha256, var group))
            return null;
        if (group == null)
            return sha256;
        var state = await group.Completion;
        await Task.Run(() => ImportNfo(group));
        return state == TaskState.Completed && (!requireVideo || group.Probe?.Video != null) ? group.Sha256 : null;
    }

    /// <summary>(hash, null) if already recorded; (null or cached hash, group) if a metadata task runs; null on errors.</summary>
    private async Task<(string? Sha256, MetadataGroup? Group)?> StartAsync(string path)
    {
        path = Path.GetFullPath(path);
        if (_active.TryGetValue(path, out var running) && running.IsActive)
            return (running.Sha256, running);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return null;
            var archived = await Task.Run(() => ArchivedAs(path));
            // The archive is not the user's own copy: it is not remembered as where the file was seen.
            if (archived != null && await Task.Run(() => _stores.MediaInfo.Has(archived)))
                return (archived, null);
            var cached = archived ?? await Task.Run(() => _stores.Files.FindHash(info.Length, new DateTimeOffset(info.LastWriteTimeUtc)));
            if (cached != null && archived == null)
            {
                LocalPaths.Seen(cached, path);
                // Same content wherever it is now (only size and last-write time are compared); dropped
                // again by the user, so it counts as added even if it was only a derived file before.
                await Task.Run(() => _stores.Files.MarkImported(cached));
                await Task.Run(() => _nfo.Import(cached, path));
                if (await Task.Run(() => _stores.MediaInfo.Has(cached)))
                {
                    Log.Debug("Files", $"Already recorded, skipped: {path}");
                    return (cached, null);
                }
                Log.Debug("Files", $"Hash taken from cache: {path}");
            }
            var group = tasks.Enqueue(new MetadataGroup(path, cached, _stores));
            _active[path] = group;
            _ = group.Completion.ContinueWith(_ => _active.TryRemove(new KeyValuePair<string, MetadataGroup>(path, group)), TaskScheduler.Default);
            return (cached, group);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Files", $"Could not check {path}: {e.Message}");
            return null;
        }
    }
}
