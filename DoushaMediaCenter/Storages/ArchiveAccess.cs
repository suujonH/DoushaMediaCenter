using System.Runtime.Versioning;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Storages;

/// <summary>
/// Resolves where a file's archived copy lives, using only the local DB (no existence probes of the archive).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ArchiveAccess(ResourceDatabase database, StorageStore storages,
    Func<StorageRecord, IStorageClient> factory, Func<string> workingDirectory)
{
    public const string UnsortedFolder = "未分类";

    private readonly FileStore _files = new(database);

    /// <summary>Key for a file that has not been archived yet: <c>未分类/&lt;Uid&gt;&lt;ext&gt;</c>.</summary>
    public string InitialKey(StorageRecord archive, string sha256, string fileName)
    {
        var uid = _files.GetUid(sha256) ?? throw new InvalidOperationException("数据库中没有这个文件的记录");
        return FullKey(archive, $"{UnsortedFolder}/{uid}{Path.GetExtension(fileName).ToLowerInvariant()}");
    }

    /// <summary>Object storages keep the archive under their prefix; local folders use the relative path as is.</summary>
    public static string FullKey(StorageRecord storage, string relative) =>
        storage.IsObject ? storage.ArchivePrefix + "/" + relative : relative;

    public FileArchive? Find(string sha256) => _files.GetArchive(sha256);

    /// <summary>Full path of the archived copy when it sits in a local folder; existence is not checked.</summary>
    public string? LocalPath(string sha256)
    {
        if (Find(sha256) is not { } archive || storages.Get(archive.StorageId) is not { Kind: StorageKind.Local } record)
            return null;
        using var client = factory(record);
        return client.LocalPathOf(archive.Key);
    }

    /// <summary>
    /// Hash of the file archived at a path of a local folder; null for any other path. Nobody but the program changes the
    /// archive, so the record is enough: nothing is read.
    /// </summary>
    public string? ShaOf(string path)
    {
        foreach (var record in storages.List())
        {
            if (record is { Kind: StorageKind.Local, Path: { Length: > 0 } root } && Transcode.Archive.IsInside(path, root)
                && _files.FindArchived(record.Id, Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/')) is { } sha256)
                return sha256;
        }
        return null;
    }

    /// <summary>Downloads the archived copy into the working directory (reused when the size matches the DB).</summary>
    public async Task<string> FetchAsync(string sha256, IProgress<double>? progress, CancellationToken ct)
    {
        var archive = Find(sha256) ?? throw new InvalidOperationException("文件没有归档");
        var record = storages.Get(archive.StorageId) ?? throw new InvalidOperationException("归档存储已删除");
        using var client = factory(record);

        // Local folder: use it in place, nothing to download.
        if (client.LocalPathOf(archive.Key) is { } local)
            return local;

        var path = Path.Combine(workingDirectory(), "archive", sha256 + Path.GetExtension(archive.Key));
        var size = ReadSize(sha256);
        if (size != null && File.Exists(path) && new FileInfo(path).Length == size)
            return path;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await client.GetFileAsync(archive.Key, path,
            (done, total) => progress?.Report(total > 0 ? (double)done / total : 0), ct);
        return path;
    }

    public string? Describe(string sha256)
    {
        if (Find(sha256) is not { } archive)
            return null;
        var record = storages.Get(archive.StorageId);
        if (record == null)
            return null;
        if (record.Kind == StorageKind.Local)
        {
            using var client = factory(record);
            return client.LocalPathOf(archive.Key);
        }
        return $"{record.Bucket}/{archive.Key}";
    }

    private long? ReadSize(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Size FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() is long size ? size : null;
    }
}
