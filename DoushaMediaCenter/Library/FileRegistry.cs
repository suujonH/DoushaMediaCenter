using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Records local files in the File table: new files are hashed, then probed for their streams, as tasks in the
/// task center.
/// </summary>
public sealed class FileRegistry(FileStore files, MediaInfoStore mediaInfo, TaskCenter tasks)
{
    /// <summary>
    /// Queues a hash task per file. Files already recorded (same size and last-write time) and files already
    /// being hashed are skipped, so they never show up as tasks.
    /// </summary>
    public async Task RegisterAllAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (tasks.Tasks.OfType<HashFileTask>().Any(t => t.IsActive && string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                var info = new FileInfo(path);
                var known = await Task.Run(() => files.Exists(info.Length, new DateTimeOffset(info.LastWriteTimeUtc)));
                if (known)
                    Log.Debug("Files", $"Already recorded, skipped: {path}");
                else
                    _ = HashThenProbeAsync(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Log.Warning("Files", $"Could not check {path}: {e.Message}");
            }
        }
    }

    private async Task HashThenProbeAsync(string path)
    {
        var hash = tasks.Enqueue(new HashFileTask(path, files));
        if (await hash.Completion == TaskState.Completed && hash.Sha256 is { } sha256)
            tasks.Enqueue(new ProbeMediaTask(path, sha256, mediaInfo));
    }
}
