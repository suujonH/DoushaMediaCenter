using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>CloudflareClient against a stub handler (never the real API), R2 credentials, and the R2 storage factory.</summary>
public sealed class CloudflareClientTests : IDisposable
{
    private const string Token = "super-secret-api-token-value";

    public void Dispose() => StorageClients.Cloudflare = null;

    private sealed class StubHandler(Func<string, (HttpStatusCode Status, string Body)> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (status, body) = route(request.RequestUri!.AbsoluteUri.Replace("https://api.cloudflare.com/client/v4/", ""));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("connection refused");
    }

    private static string Ok(string result) => $$"""{"success":true,"result":{{result}}}""";

    private static readonly (HttpStatusCode, string) Denied = (HttpStatusCode.Forbidden, """{"success":false,"errors":[]}""");

    /// <summary>Everything succeeds unless overridden by path prefix.</summary>
    private static CloudflareClient Client(Dictionary<string, (HttpStatusCode, string)>? overrides = null)
    {
        overrides ??= [];
        var handler = new StubHandler(path =>
        {
            foreach (var (prefix, response) in overrides)
                if (path.StartsWith(prefix, StringComparison.Ordinal))
                    return response;
            return path switch
            {
                _ when path.StartsWith("user/tokens/verify") => (HttpStatusCode.OK, Ok("""{"id":"tok123","status":"active"}""")),
                _ when path.StartsWith("accounts?") => (HttpStatusCode.OK, Ok("""[{"id":"acc456","name":"My Account"}]""")),
                _ when path.StartsWith("accounts/acc456/r2/buckets") => (HttpStatusCode.OK, Ok("""{"buckets":[{"name":"b1"},{"name":"b2"}]}""")),
                _ when path.StartsWith("accounts/acc456/") => (HttpStatusCode.OK, Ok("[]")),
                _ when path.StartsWith("zones?") => (HttpStatusCode.OK, Ok("""[{"id":"zone1"}]""")),
                _ when path.StartsWith("zones/zone1/dns_records") => (HttpStatusCode.OK, Ok("[]")),
                _ => (HttpStatusCode.NotFound, "{}"),
            };
        });
        return new CloudflareClient(new HttpClient(handler), () => Token);
    }

    [Fact]
    public async Task Check_happy_path()
    {
        var check = await Client().CheckAsync(CancellationToken.None);
        Assert.Null(check.Error);
        Assert.Equal("tok123", check.TokenId);
        Assert.Equal("acc456", check.AccountId);
        Assert.Equal("My Account", check.AccountName);
        Assert.Empty(check.Missing);
    }

    [Fact]
    public async Task Check_invalid_token()
    {
        var check = await Client(new() { ["user/tokens/verify"] = (HttpStatusCode.Unauthorized, """{"success":false}""") })
            .CheckAsync(CancellationToken.None);
        Assert.Equal("API Key 无效", check.Error);
        Assert.Null(check.AccountId);
    }

    [Fact]
    public async Task Check_inactive_token()
    {
        var check = await Client(new() { ["user/tokens/verify"] = (HttpStatusCode.OK, Ok("""{"id":"t","status":"expired"}""")) })
            .CheckAsync(CancellationToken.None);
        Assert.Equal("API Key 无效", check.Error);
    }

    [Theory]
    [InlineData("accounts/acc456/r2/buckets", "R2")]
    [InlineData("accounts/acc456/d1/database", "D1")]
    [InlineData("accounts/acc456/storage/kv/namespaces", "KV")]
    [InlineData("zones?", "DNS")]
    [InlineData("zones/zone1/dns_records", "DNS")]
    public async Task Check_forbidden_probe_reports_missing(string prefix, string expected)
    {
        var check = await Client(new() { [prefix] = Denied }).CheckAsync(CancellationToken.None);
        Assert.Null(check.Error);
        Assert.Equal([expected], check.Missing);
    }

    [Fact]
    public async Task Check_workers_probe_reports_both_names()
    {
        var check = await Client(new() { ["accounts/acc456/workers/scripts"] = Denied }).CheckAsync(CancellationToken.None);
        Assert.Equal(["Worker 创建/删除", "写入秘密键"], check.Missing);
    }

    [Fact]
    public async Task Check_success_false_with_200_counts_as_missing()
    {
        var check = await Client(new() { ["accounts/acc456/d1/database"] = (HttpStatusCode.OK, """{"success":false}""") })
            .CheckAsync(CancellationToken.None);
        Assert.Equal(["D1"], check.Missing);
    }

    [Fact]
    public async Task Check_no_zones()
    {
        var check = await Client(new() { ["zones?"] = (HttpStatusCode.OK, Ok("[]")) }).CheckAsync(CancellationToken.None);
        Assert.Null(check.Error);
        Assert.Equal(["DNS（没有可用域名）"], check.Missing);
    }

    [Fact]
    public async Task Check_network_error_sets_Error_without_token()
    {
        var client = new CloudflareClient(new HttpClient(new ThrowingHandler()), () => Token);
        var check = await client.CheckAsync(CancellationToken.None);
        Assert.NotNull(check.Error);
        Assert.Contains("无法连接 Cloudflare", check.Error);
        Assert.DoesNotContain(Token, check.Error);
    }

    [Fact]
    public void R2Credentials_known_vector()
    {
        var (id, secret) = CloudflareClient.R2Credentials("tok123", "abc");
        Assert.Equal("tok123", id);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", secret);
    }

    [Fact]
    public void CreateTokenUrl_carries_expected_permissions()
    {
        var url = CloudflareClient.CreateTokenUrl();
        const string prefix = "https://dash.cloudflare.com/profile/api-tokens?permissionGroupKeys=";
        Assert.StartsWith(prefix, url);
        var rest = url[prefix.Length..];
        Assert.EndsWith("&accountId=*&zoneId=all&name=DoushaMedia", rest);
        var json = Uri.UnescapeDataString(rest[..rest.IndexOf('&')]);
        var groups = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(json)!;
        Assert.Equal(
            ["workers_r2:edit", "workers_scripts:edit", "d1:edit", "workers_kv_storage:edit", "dns:edit", "zone:read", "account_settings:read", "workers_routes:edit", "account_analytics:read"],
            groups.Select(g => $"{g["key"]}:{g["type"]}").ToArray());
    }

    [Fact]
    public void Create_R2_not_ready_throws_without_token()
    {
        var record = StorageRecord.New(StorageKind.R2) with { Bucket = "media" };
        StorageClients.Cloudflare = null;
        Assert.Equal("Cloudflare R2 未设置", Assert.Throws<InvalidOperationException>(() => StorageClients.Create(record)).Message);

        StorageClients.Cloudflare = () => new CloudflareSettings { ApiToken = Token, TokenId = "tok123", AccountId = "acc456", Verified = false };
        var e = Assert.Throws<InvalidOperationException>(() => StorageClients.Create(record));
        Assert.Equal("Cloudflare R2 未设置", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    private static Task<string?> Prepare(CloudflareClient client, string bucket, bool empty) =>
        R2BucketSetup.PrepareAsync(client, "acc456", bucket, _ => Task.FromResult(empty), CancellationToken.None);

    [Fact]
    public async Task R2_bucket_that_exists_must_be_empty()
    {
        var client = Client(new() { ["accounts/acc456/r2/buckets/media"] = (HttpStatusCode.OK, Ok("""{"name":"media"}""")) });
        Assert.Null(await Prepare(client, "media", empty: true));
        Assert.Contains("已有文件", await Prepare(client, "media", empty: false));
    }

    [Fact]
    public async Task R2_missing_bucket_is_created_without_an_emptiness_check()
    {
        var calls = new List<string>();
        var handler = new StubHandler(path =>
        {
            calls.Add(path);
            return path.EndsWith("/media") ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.OK, Ok("{}"));
        });
        var client = new CloudflareClient(new HttpClient(handler), () => Token);
        Assert.Null(await Prepare(client, "media", empty: false));
        Assert.Equal(["accounts/acc456/r2/buckets/media", "accounts/acc456/r2/buckets"], calls);
    }

    [Fact]
    public async Task R2_missing_bucket_without_permission_is_an_error()
    {
        var client = Client(new()
        {
            ["accounts/acc456/r2/buckets/media"] = (HttpStatusCode.NotFound, "{}"),
            ["accounts/acc456/r2/buckets"] = Denied,
        });
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare(client, "media", empty: true));
        Assert.Equal("API Key 没有新建 Bucket 的权限", e.Message);
    }

    [Fact]
    public async Task R2_failed_lookup_neither_creates_nor_passes()
    {
        var client = Client(new() { ["accounts/acc456/r2/buckets/media"] = Denied });
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare(client, "media", empty: true));
        Assert.Contains("查询 R2 存储桶失败", e.Message);
    }

    [Fact]
    public void Create_R2_ready_uses_account_endpoint()
    {
        StorageClients.Cloudflare = () => new CloudflareSettings { ApiToken = Token, TokenId = "tok123", AccountId = "acc456", Verified = true };
        var record = StorageRecord.New(StorageKind.R2) with { Bucket = "media" };
        Assert.Equal("media", record.Location);

        var client = Assert.IsType<S3Storage>(StorageClients.Create(record));
        var s3 = (AmazonS3Client)typeof(S3Storage).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Assert.Equal("https://acc456.r2.cloudflarestorage.com/", s3.Config.ServiceURL);
        Assert.True(((AmazonS3Config)s3.Config).ForcePathStyle);
        Assert.Equal("auto", s3.Config.AuthenticationRegion);
    }
}
