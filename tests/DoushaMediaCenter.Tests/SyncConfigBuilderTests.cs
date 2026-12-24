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

    private static readonly WorkerDeployment Deployed = new()
    {
        Name = "w", Complete = true, ScriptVersion = "v", WorkersDevUrl = "https://w.acme.workers.dev", AdminSecret = "admin-secret",
    };

    [Fact]
    public void Build_gives_keys_only_to_direct_storages_and_the_worker_only_when_used()
    {
        var local = StorageRecord.New(StorageKind.Local) with { Id = "local", Path = "C:/x", AccessMode = AccessMode.Worker };
        var config = SyncConfigBuilder.Build(
            [local, S3("none", AccessMode.None), S3("be", AccessMode.Backend, Delivery.Proxy), S3("wk", AccessMode.Worker, Delivery.Hmac, isDefault: true)],
            Deployed, [("lib", "be"), ("other", null)]);

        Assert.Equal(["be", "wk"], config.Storages.Select(s => s.Id));
        var be = config.Storages[0];
        Assert.Equal(new ConfigStorage("be", "S3", "b", "minio:9000", "us-east-1", true, true, "Backend", "Hmac", 600, "max-age=1", false,
            "ak", Secret, "st"), be);
        var wk = config.Storages[1];
        Assert.Equal(("Proxy", true, (string?)null, (string?)null), (wk.Delivery, wk.IsDefaultStreaming, wk.AccessKeyId, wk.SecretAccessKey));
        Assert.DoesNotContain("accessKeyId", JsonSerializer.Serialize(wk, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(new ConfigWorker("https://w.acme.workers.dev", "admin-secret"), config.Worker);
        Assert.Equal([new ConfigLibrary("lib", "be"), new ConfigLibrary("other", null)], config.Libraries);
        Assert.DoesNotContain(Secret, be.ToString());

        Assert.Null(SyncConfigBuilder.Build([S3("be", AccessMode.Backend)], Deployed, []).Worker);
        var old = new WorkerDeployment { Name = "w", Complete = true, WorkersDevUrl = "https://w.acme.workers.dev", AdminSecret = "a" };
        Assert.Null(SyncConfigBuilder.Build([S3("wk", AccessMode.Worker)], old, []).Worker);
    }

    [Fact]
    public void Build_fills_r2_endpoint_and_skips_unready_r2()
    {
        var r2 = StorageRecord.New(StorageKind.R2) with { Id = "r2", Bucket = "media", AccessMode = AccessMode.Worker };

        StorageClients.Cloudflare = null;
        Assert.Empty(SyncConfigBuilder.Build([r2], null, []).Storages);

        StorageClients.Cloudflare = () => new CloudflareSettings { ApiToken = "tok-secret", TokenId = "tok123", AccountId = "acc456", Verified = true };
        var config = SyncConfigBuilder.Build([r2], null, []);
        var storage = Assert.Single(config.Storages);
        Assert.Equal("R2", storage.Kind);
        Assert.Equal("acc456.r2.cloudflarestorage.com", storage.Endpoint);
        Assert.Equal("auto", storage.Region);
        Assert.False(storage.UseHttp);
        Assert.True(storage.ForcePathStyle);
        Assert.DoesNotContain("tok-secret", JsonSerializer.Serialize(config));
    }
}
