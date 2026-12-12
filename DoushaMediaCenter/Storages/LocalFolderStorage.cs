using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Storages;

/// <summary>Storage backed by a local directory; keys map to relative paths under the root.</summary>
public sealed class LocalFolderStorage(string root) : IStorageClient
{
    private string FullPath(string key) => Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));

    public Task<long?> GetSizeAsync(string key, CancellationToken ct) => Task.Run(() =>
    {
        var info = new FileInfo(FullPath(key));
        return info.Exists ? (long?)info.Length : null;
    }, ct);

    public Task PutFileAsync(string path, string key, string sha256, Action<long, long, string> progress, CancellationToken ct) =>
        Archive.CopyVerifiedAsync(path, FullPath(key), sha256, progress, ct);

    public async Task GetFileAsync(string key, string path, Action<long, long> progress, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var part = path + ".part";
        try
        {
            await using (var input = new FileStream(FullPath(key), FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
            {
                var total = input.Length;
                var buffer = new byte[1024 * 1024];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress(done, total);
                }
            }
            File.Move(part, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public Task MoveAsync(string fromKey, string toKey, CancellationToken ct) => Task.Run(() =>
    {
        var from = FullPath(fromKey);
        var to = FullPath(toKey);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: false);

        // Remove source directories that became empty, but never the root itself.
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dir = Path.GetDirectoryName(Path.GetFullPath(from));
        while (dir != null && dir.Length > rootFull.Length
               && dir.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
               && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            Directory.Delete(dir);
            dir = Path.GetDirectoryName(dir);
        }
    }, ct);

    public Task PutBytesAsync(string key, byte[] data, string contentType, string? cacheControl, CancellationToken ct) => Task.Run(() =>
    {
        var path = FullPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        File.WriteAllBytes(part, data);
        File.Move(part, path, overwrite: true);
    }, ct);

    public Task DeleteAsync(string key, CancellationToken ct) => Task.Run(() => File.Delete(FullPath(key)), ct);

    public Task DeletePrefixAsync(string prefix, CancellationToken ct) => Task.Run(() =>
    {
        var dir = FullPath(prefix.TrimEnd('/'));
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }, ct);

    public Task<bool> IsEmptyAsync(CancellationToken ct) => Task.Run(
        () => !Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(), ct);

    public Task<string?> TestAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (string.IsNullOrWhiteSpace(root))
            return "未设置";
        if (!Directory.Exists(root))
            return "无法访问该目录";
        try
        {
            var probe = Path.Combine(root, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "不可写入：" + e.Message;
        }
    }, ct);

    public string? LocalPathOf(string key) => FullPath(key);

    public string PresignGet(string key, TimeSpan lifetime) => throw new NotSupportedException("本地目录不支持预签名链接");

    public void Dispose()
    {
    }
}
