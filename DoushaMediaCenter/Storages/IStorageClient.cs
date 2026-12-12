namespace DoushaMediaCenter.Storages;

public interface IStorageClient : IDisposable
{
    /// <summary>Size of the object, or null when it does not exist.</summary>
    Task<long?> GetSizeAsync(string key, CancellationToken ct);

    /// <summary>Local: write .part, verify, rename. Object storage: multipart upload.</summary>
    Task PutFileAsync(string path, string key, string sha256, Action<long, long, string> progress, CancellationToken ct);

    /// <summary>Writes path.part, then renames.</summary>
    Task GetFileAsync(string key, string path, Action<long, long> progress, CancellationToken ct);

    /// <summary>Local: File.Move (creates directories). Object storage: copy, then delete.</summary>
    Task MoveAsync(string fromKey, string toKey, CancellationToken ct);

    /// <summary>Writes a small object from memory, overwriting any existing one.</summary>
    Task PutBytesAsync(string key, byte[] data, string contentType, string? cacheControl, CancellationToken ct);

    /// <summary>A missing key counts as success.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    /// <summary>The prefix ends with '/'.</summary>
    Task DeletePrefixAsync(string prefix, CancellationToken ct);

    /// <summary>Local: no files under the directory. Object storage: no keys in the bucket.</summary>
    Task<bool> IsEmptyAsync(CancellationToken ct);

    /// <summary>Null when readable and writable, otherwise the error text.</summary>
    Task<string?> TestAsync(CancellationToken ct);

    /// <summary>Local: full path. Object storage: null.</summary>
    string? LocalPathOf(string key);

    /// <summary>Local: throws NotSupportedException.</summary>
    string PresignGet(string key, TimeSpan lifetime);
}
