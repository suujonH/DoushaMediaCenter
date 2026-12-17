using System.Runtime.InteropServices;
using System.Text.Json;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode.Adopt;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Transcode;

/// <summary>A whole-file encode that is queued or running.</summary>
/// <param name="SourceSize">To notice that the file at <paramref name="Source"/> is another one by now.</param>
/// <param name="Set">Set the encode as the file's transcode once it is done.</param>
public sealed record PendingEncode(QualityKey Key, string Source, long SourceSize, string Name, TranscodePlan Plan, VideoRung Rung,
    double Duration, bool Set, DateTimeOffset Created);

/// <summary>
/// The queued and running whole-file encodes, one small file each next to their records, so that they go on after a crash or
/// restart. The file goes when the encode is done (and set), was canceled or failed.
/// </summary>
public sealed class PendingEncodes(QualityStore store, string directory)
{
    private const string Extension = ".job";
    private const int SmShuttingDown = 0x2000;
    private readonly Lock _lock = new();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>Windows is shutting down and may have ended ffmpeg before this process: that is no failure of the encode.</summary>
    internal static bool SystemStopping => OperatingSystem.IsWindows() && GetSystemMetrics(SmShuttingDown) != 0;

    private string PathOf(QualityKey key) => Path.ChangeExtension(store.EncodePathOf(key), Extension);

    /// <summary>Remembers the encode; one remembered before only gains <see cref="PendingEncode.Set"/>.</summary>
    public void Put(PendingEncode encode)
    {
        lock (_lock)
        {
            try
            {
                var path = PathOf(encode.Key);
                if (Read(path) is { } old)
                    encode = encode with { Set = old.Set || encode.Set, Created = old.Created };
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(encode, ProtocolJson.Options));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning("Quality", $"Could not remember the encode of {encode.Name}: {e.Message}");
            }
        }
    }

    public PendingEncode? Get(QualityKey key)
    {
        lock (_lock)
            return Read(PathOf(key));
    }

    /// <summary>Whether the encode at this path is about to be set.</summary>
    internal bool IsWanted(string encodePath)
    {
        lock (_lock)
            return Read(Path.ChangeExtension(encodePath, Extension)) is { Set: true };
    }

    /// <summary>The remembered encode of the file that is to be set, if any.</summary>
    public PendingEncode? WantedOf(string sha256)
    {
        var folder = Path.Combine(directory, sha256);
        lock (_lock)
        {
            return !Directory.Exists(folder) ? null : Directory.EnumerateFiles(folder, "*" + Extension).ToList()
                .Select(Read).OfType<PendingEncode>().OrderBy(p => p.Created).FirstOrDefault(p => p.Set);
        }
    }

    public void Remove(QualityKey key)
    {
        if (SystemStopping)
            return;
        lock (_lock)
        {
            try { File.Delete(PathOf(key)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>All remembered encodes, oldest first. Work folders none of them needs are deleted.</summary>
    internal IReadOnlyList<PendingEncode> LoadAll()
    {
        lock (_lock)
        {
            if (!Directory.Exists(directory))
                return [];
            var list = Directory.EnumerateFiles(directory, "*" + Extension, SearchOption.AllDirectories).ToList()
                .Select(Read).OfType<PendingEncode>().OrderBy(p => p.Created).ToList();
            var used = list.Select(p => Path.GetFullPath(store.WorkPathOf(p.Key))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Directory.EnumerateDirectories(directory, "*" + QualityStore.WorkExtension, SearchOption.AllDirectories).ToList())
            {
                if (!used.Contains(Path.GetFullPath(folder)))
                    DeleteFolder(folder);
            }
            return list;
        }
    }

    private static void DeleteFolder(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static PendingEncode? Read(string path)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<PendingEncode>(File.ReadAllText(path), ProtocolJson.Options)
                is { Key: not null, Plan: not null, Rung: not null, Source: not null } encode ? encode : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Queues again what the last session left. Once, when the app starts (not in an MCP process beside it).</summary>
    public void Resume(TaskCenter tasks, AdoptionService adoptions, Func<string, string?> findSource)
    {
        var list = LoadAll();
        if (list.Count > 0)
            Log.Info("Quality", $"继续 {list.Count} 个没转完的整片转码");
        foreach (var encode in list)
        {
            var source = new[] { encode.Source, findSource(encode.Key.Sha256) }.FirstOrDefault(p => IsSource(p, encode.SourceSize));
            if (source == null)
            {
                Log.Warning("Quality", $"找不到 {encode.Name}，不再继续整片转码");
                Remove(encode.Key);
                DeleteFolder(store.WorkPathOf(encode.Key));
                continue;
            }
            // Done already when the app stopped between encoding and setting.
            var task = store.HasFull(encode.Key) && store.HasEncode(encode.Key) ? null
                : QualityProbeTask.Start(tasks, encode.Key, source, encode.Name, encode.Plan, encode.Rung, ProbeScope.Full,
                    encode.Duration, set: encode.Set);
            _ = FinishAsync(encode with { Source = source }, task, adoptions);
        }
    }

    private static bool IsSource(string? path, long size)
    {
        try { return path != null && new FileInfo(path) is { Exists: true } file && file.Length == size; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private async Task FinishAsync(PendingEncode encode, QualityProbeTask? task, AdoptionService adoptions)
    {
        if (task != null && await task.Completion != TaskState.Completed)
            return;
        try
        {
            // Asked again: the import window may have wanted it set meanwhile, or set it itself.
            if (Get(encode.Key) is { Set: true })
            {
                await adoptions.SetOnceAsync(new AdoptRequest(encode.Key.Sha256, encode.Source, encode.Name, encode.Plan, encode.Rung, encode.Key));
                await Task.Run(() => adoptions.DropOtherEncodes([encode.Key.Sha256]));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or SqliteException)
        {
            Log.Warning("Quality", $"设置失败 {encode.Name}：{e.Message}");
        }
        finally
        {
            Remove(encode.Key);
        }
        if (!encode.Set)
            await Task.Run(() => adoptions.DropUnused(encode.Key.Sha256));
    }
}
