using System.Text.Json;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Tests;

public sealed class SyncConfigBuilderTests : IDisposable
{
    private const string Secret = "super-secret-key-value";

    public void Dispose() => StorageClients.Cloudflare = null;

    private static StorageRecord S3(string id, AccessMode mode, Delivery? delivery = null, bool isDefault = false) =>
        StorageRecord.New(StorageKind.S3) with
        {
            Id = id, Bucket = "b", Endpoint = "minio:9000", Region = "us-east-1", UseHttp = true, ForcePathStyle = true,
            AccessKeyId = "ak", SecretAccessKey = Secret, SessionToken = "st", AccessMode = mode, Delivery = delivery,
            HmacTtlSeconds = 600, CacheControl = "max-age=1", IsDefaultStreaming = isDefault,
        };

    [Fact]
    public void Build_lists_only_object_storages_with_access_and_never_credentials()
    {
        var local = StorageRecord.New(StorageKind.Local) with { Id = "local", Path = "C:/x", AccessMode = AccessMode.Worker };
        var config = SyncConfigBuilder.Build(
            [local, S3("none", AccessMode.None), S3("be", AccessMode.Backend), S3("wk", AccessMode.Worker, Delivery.Proxy, isDefault: true)],
            [("w1", "Worker 1", "abc")]);

        Assert.Equal(["be", "wk"], config.Storages.Select(s => s.Id));
        var be = config.Storages[0];
        Assert.Equal(new ConfigStorage("be", "S3", "b", "minio:9000", "us-east-1", true, true, "Backend", "Hmac", 600, "max-age=1", false), be);
        Assert.Equal("Proxy", config.Storages[1].Delivery);
        Assert.True(config.Storages[1].IsDefaultStreaming);
        Assert.Equal(new ConfigWorker("w1", "Worker 1", "abc"), Assert.Single(config.Workers));

        var json = JsonSerializer.Serialize(config);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("\"st\"", json);
    }

    [Fact]
    public void Build_fills_r2_endpoint_and_skips_unready_r2()
    {
        var r2 = StorageRecord.New(StorageKind.R2) with { Id = "r2", Bucket = "media", AccessMode = AccessMode.Worker };

        StorageClients.Cloudflare = null;
        Assert.Empty(SyncConfigBuilder.Build([r2], []).Storages);

        StorageClients.Cloudflare = () => new CloudflareSettings { ApiToken = "tok-secret", TokenId = "tok123", AccountId = "acc456", Verified = true };
        var config = SyncConfigBuilder.Build([r2], []);
        var storage = Assert.Single(config.Storages);
        Assert.Equal("R2", storage.Kind);
        Assert.Equal("acc456.r2.cloudflarestorage.com", storage.Endpoint);
        Assert.Equal("auto", storage.Region);
        Assert.False(storage.UseHttp);
        Assert.True(storage.ForcePathStyle);
        Assert.DoesNotContain("tok-secret", JsonSerializer.Serialize(config));
    }
}
