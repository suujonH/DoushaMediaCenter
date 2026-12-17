using System.Collections.Concurrent;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Where each file was last seen (File rows are path-independent, but File.LocalPath keeps the last path across
/// sessions), so later steps such as 确认编码 can read the local original without asking for it again.
/// </summary>
public static class LocalPaths
{
    private static readonly ConcurrentDictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase);
    private static volatile FileStore? _store;

    /// <summary>Starts persisting paths to File.LocalPath (called once the database is open).</summary>
    public static void Use(ResourceDatabase database) => _store = new FileStore(database);

    public static void Remember(string sha256, string path)
    {
        Paths[sha256] = path;
        try
        {
            _store?.SetLocalPath(sha256, path);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException)
        {
            Log.Warning("Files", $"Could not save the path of {path}: {e.Message}");
        }
    }

    /// <summary>
    /// The user showed this content at <paramref name="path"/>. A known path that still holds a file of the same size stays:
    /// another copy of the same file changes nothing.
    /// </summary>
    public static void Seen(string sha256, string path)
    {
        try
        {
            if (Find(sha256) is { } known && new FileInfo(known).Length == new FileInfo(path).Length)
                return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Cannot be compared: the path just seen counts.
        }
        Remember(sha256, path);
    }

    /// <summary>The last path seen for this content, if the file is still there.</summary>
    public static string? Find(string sha256)
    {
        if (Paths.TryGetValue(sha256, out var path) && File.Exists(path))
            return path;
        try
        {
            if (_store?.GetLocalPath(sha256) is { } saved && File.Exists(saved))
            {
                Paths[sha256] = saved;
                return saved;
            }
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException)
        {
            Log.Warning("Files", $"Could not read the saved path of {sha256[..12]}…: {e.Message}");
        }
        return null;
    }
}
