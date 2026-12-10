using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Library;

/// <summary>Hashes local files and records them in the File table.</summary>
public sealed class FileRegistry(FileStore files)
{
    /// <summary>Hashes on a background thread; large videos never block the caller.</summary>
    public async Task<FileRecord> RegisterAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(path);
        string sha256;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                         bufferSize: 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }

        var record = new FileRecord(sha256, info.Length, new DateTimeOffset(info.LastWriteTimeUtc));
        await Task.Run(() => files.Upsert(record), cancellationToken);
        return record;
    }

    /// <summary>Registers files one by one; failures (locked, deleted, ...) are logged and skipped.</summary>
    public async Task RegisterAllAsync(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                await Task.Run(() => RegisterAsync(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Trace.TraceWarning($"Could not register {path}: {e.Message}");
            }
        }
    }
}
