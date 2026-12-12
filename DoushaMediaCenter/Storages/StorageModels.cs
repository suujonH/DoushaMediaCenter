namespace DoushaMediaCenter.Storages;

public enum StorageKind { R2, Local, S3 }

/// <summary>Who may reach the storage with its credentials.</summary>
public enum AccessMode { None, Backend, Worker }

public enum Delivery { Hmac, Proxy }

public sealed record StorageRecord(string Id, StorageKind Kind, string Name, string? Path, string? Bucket, string? Endpoint,
    string? Region, bool UseHttp, bool SkipTlsVerify, bool ForcePathStyle, string? AccessKeyId, string? SecretAccessKey,
    string? SessionToken, bool IsArchive, bool IsDefaultStreaming, AccessMode AccessMode, Delivery? Delivery,
    int? HmacTtlSeconds, string? CacheControl, int SortOrder, DateTimeOffset CreatedAt)
{
    public bool IsObject => Kind is StorageKind.R2 or StorageKind.S3;
    public bool CanStream => IsObject && AccessMode != AccessMode.None;

    /// <summary>Key prefix for archive objects; local storages archive at the directory root.</summary>
    public string ArchivePrefix => IsObject ? (string.IsNullOrWhiteSpace(Path) ? "archive" : Path.Trim().Trim('/')) : "";

    public string ServiceUrl => (UseHttp ? "http://" : "https://") + Endpoint;
    public string EffectiveRegion => string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region.Trim();
    public string KindText => Kind switch { StorageKind.R2 => "Cloudflare R2", StorageKind.Local => "本地目录", _ => "S3" };
    public string Location => Kind == StorageKind.Local ? Path ?? "" : Kind == StorageKind.R2 ? $"{Bucket} · R2" : $"{Bucket} · {Endpoint}";

    public static StorageRecord New(StorageKind kind) => new(Guid.CreateVersion7().ToString(), kind, "", null, null, null, null,
        false, false, true, null, null, null, false, false, AccessMode.None, null, null, null, 0, DateTimeOffset.UtcNow);
}

public static class StorageKeys
{
    public static string Source(string sha256) => "source/" + sha256;
    public static string LegacyMediaPrefix(string sha256) => $"media/{sha256}/";
    public static string OutputPrefix(string jobId, int attempt) => $"media/{jobId}-{attempt}/";
}
