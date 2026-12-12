using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Storages;

public static class StorageClients
{
    /// <summary>Supplies the current Cloudflare settings; set by the app at startup.</summary>
    public static Func<CloudflareSettings>? Cloudflare { get; set; }

    public static IStorageClient Create(StorageRecord record) => record.Kind switch
    {
        StorageKind.Local => new LocalFolderStorage(record.Path ?? throw new InvalidOperationException("未设置目录")),
        StorageKind.R2 => new S3Storage(ResolveR2(record)),
        _ => new S3Storage(record),
    };

    /// <summary>The record with R2 endpoint, region and derived credentials filled in; throws when R2 is not set up.</summary>
    public static StorageRecord Effective(StorageRecord record) => record.Kind == StorageKind.R2 ? ResolveR2(record) : record;

    private static StorageRecord ResolveR2(StorageRecord record)
    {
        var settings = Cloudflare?.Invoke();
        if (settings is not { R2Ready: true })
            throw new InvalidOperationException("Cloudflare R2 未设置");
        var (keyId, secret) = CloudflareClient.R2Credentials(settings.TokenId!, settings.ApiToken!);
        return record with
        {
            Endpoint = $"{settings.AccountId}.r2.cloudflarestorage.com",
            Region = "auto",
            UseHttp = false,
            SkipTlsVerify = false,
            ForcePathStyle = true,
            AccessKeyId = keyId,
            SecretAccessKey = secret,
            SessionToken = null,
        };
    }
}
