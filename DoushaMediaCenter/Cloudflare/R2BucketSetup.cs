namespace DoushaMediaCenter.Cloudflare;

/// <summary>Decides whether an R2 bucket may be added as a storage: a missing one is created, an existing one must be empty.</summary>
public static class R2BucketSetup
{
    /// <summary>Returns an error text, or null when the bucket exists and holds nothing.</summary>
    public static async Task<string?> PrepareAsync(CloudflareClient client, string accountId, string bucket,
        Func<CancellationToken, Task<bool>> isEmpty, CancellationToken ct)
    {
        if (!await client.BucketExistsAsync(accountId, bucket, ct))
        {
            await client.CreateBucketAsync(accountId, bucket, ct);
            return null;
        }
        return await isEmpty(ct) ? null : $"Bucket「{bucket}」里已有文件，只能添加空的 Bucket";
    }
}
