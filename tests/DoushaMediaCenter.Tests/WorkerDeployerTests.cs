using System.Net;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Tests;

/// <summary>WorkerDeployer against a stub handler (never the real Cloudflare API).</summary>
public sealed class WorkerDeployerTests : IDisposable
{
    private const string ApiToken = "cf-token-secret-value";
    private const string Account = "acct";

    private readonly TestDatabase _db = new();
    private readonly StubCloudflare _stub = new();
    private readonly JsonSettings<PipelineSettings> _settings;
    private readonly StorageStore _storages;
    private readonly WorkerDeployer _deployer;

    public WorkerDeployerTests()
    {
        _settings = new JsonSettings<PipelineSettings>(_db.App, "pipeline");
        var cf = _settings.Value.Cloudflare;
        cf.ApiToken = ApiToken;
        cf.TokenId = "token-id";
        cf.AccountId = Account;
        cf.Verified = true;

        _storages = new StorageStore(_db.App);
        var http = new HttpClient(_stub);
        var client = new CloudflareClient(http, () => _settings.Value.Cloudflare.ApiToken);
        _deployer = new WorkerDeployer(client, _settings, _storages, s => s, http)
        {
            HealthCheckInterval = TimeSpan.FromMilliseconds(10),
            HealthCheckTimeout = TimeSpan.FromMilliseconds(100),
        };
    }

    public void Dispose() => _db.Dispose();

    private sealed record Call(string Method, string Path, string Body);

    private sealed class StubCloudflare : HttpMessageHandler
    {
        private const string Prefix = "/client/v4/accounts/" + Account + "/";

        public List<Call> Calls { get; } = [];
        public bool ScriptExists { get; set; }
        public bool FailScriptUpload { get; set; }
        public bool FailDeleteKv { get; set; }
        public bool HealthOk { get; set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var method = request.Method.Method;
            lock (Calls) Calls.Add(new Call(method, path, body));

            if (request.RequestUri.Host != "api.cloudflare.com")
                return new HttpResponseMessage(HealthOk ? HttpStatusCode.OK : HttpStatusCode.BadGateway) { Content = new StringContent("{}") };

            if (!path.StartsWith(Prefix, StringComparison.Ordinal))
                return Error(HttpStatusCode.NotFound, "unknown path");
            var rest = path[Prefix.Length..];

            if (method == "GET" && rest.StartsWith("workers/scripts/") && rest.Count(c => c == '/') == 2)
                return ScriptExists ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("--multipart--") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            if (method == "PUT" && rest.StartsWith("workers/scripts/") && rest.Count(c => c == '/') == 2)
                return FailScriptUpload ? Error(HttpStatusCode.BadRequest, "script rejected") : Ok(null);
            if (method == "DELETE" && rest.StartsWith("storage/kv/namespaces/") && FailDeleteKv)
                return Error(HttpStatusCode.Forbidden, "kv denied");
            return (method, rest) switch
            {
                ("POST", "d1/database") => Ok("""{"uuid":"d1-id"}"""),
                ("GET", "workers/subdomain") => Ok("""{"subdomain":"acme"}"""),
                ("PUT", "workers/domains") => Ok("""{"id":"dom-id"}"""),
                _ => Ok(null),
            };
        }

        private static HttpResponseMessage Ok(string? result) =>
            new(HttpStatusCode.OK) { Content = new StringContent($$"""{"success":true,"errors":[],"result":{{result ?? "{}"}}}""", Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Error(HttpStatusCode status, string message) =>
            new(status) { Content = new StringContent($$"""{"success":false,"errors":[{"message":"{{message}}"}]}""", Encoding.UTF8, "application/json") };

        public string[] Signatures(string? contains = null) =>
            Calls.Where(c => c.Path.StartsWith("/client/v4/accounts/" + Account + "/") || c.Path.EndsWith("/health"))
                .Select(c => $"{c.Method} {c.Path.Replace("/client/v4/accounts/" + Account + "/", "")}")
                .Where(s => contains == null || s.Contains(contains)).ToArray();
    }

    private sealed class Messages : IProgress<string>
    {
        public List<string> Items { get; } = [];
        public void Report(string value) => Items.Add(value);
    }

    private StorageRecord AddWorkerStorage(AccessMode mode = AccessMode.Worker) =>
        _storages.Add(StorageRecord.New(StorageKind.S3) with
        {
            Bucket = "b", Endpoint = "s3.example", Region = "us-east-1", AccessKeyId = "AKID-visible", SecretAccessKey = "storage-secret-key",
            AccessMode = mode, IsDefaultStreaming = true,
        });

    private static string SecretName(StorageRecord s) => "STORAGE_" + s.Id.Replace("-", "").ToUpperInvariant();

    private static int IndexOf(string[] calls, string call, int from = 0) => Array.FindIndex(calls, from, c => c == call);

    [Fact]
    public async Task CreateRunsStepsInOrderAndLeavesTheBackendSettingsAlone()
    {
        var storage = AddWorkerStorage();
        var messages = new Messages();

        await _deployer.CreateAsync("doushamedia", messages, CancellationToken.None);

        var calls = _stub.Signatures();
        var order = new[]
        {
            "GET workers/scripts/doushamedia", "POST d1/database", "PUT workers/scripts/doushamedia",
            "PUT workers/scripts/doushamedia/secrets", "PUT workers/scripts/doushamedia/secrets",
            "GET workers/subdomain", "POST workers/scripts/doushamedia/subdomain",
        };
        var at = -1;
        foreach (var step in order)
        {
            at = IndexOf(calls, step, at + 1);
            Assert.True(at >= 0, "missing or out of order: " + step);
        }

        // Secrets: ADMIN_SECRET first, then the storage key.
        var secrets = _stub.Calls.Where(c => c.Method == "PUT" && c.Path.EndsWith("/secrets")).Select(c => JsonDocument.Parse(c.Body).RootElement).ToList();
        Assert.Equal("ADMIN_SECRET", secrets[0].GetProperty("name").GetString());
        Assert.Equal(SecretName(storage), secrets[1].GetProperty("name").GetString());
        var storageSecret = JsonDocument.Parse(secrets[1].GetProperty("text").GetString()!).RootElement;
        Assert.Equal("AKID-visible", storageSecret.GetProperty("accessKeyId").GetString());
        Assert.Equal("storage-secret-key", storageSecret.GetProperty("secretAccessKey").GetString());

        // The script carries the storages without their keys; the backend address is not set yet.
        var upload = _stub.Calls.Single(c => c.Method == "PUT" && c.Path.EndsWith("/workers/scripts/doushamedia")).Body;
        Assert.Contains("ORIGIN_URL", upload);
        Assert.Contains("STORAGES", upload);
        Assert.Contains(storage.Id, upload);
        Assert.DoesNotContain("storage-secret-key", upload);
        Assert.DoesNotContain("kv_namespace", upload);

        var worker = _settings.Value.Cloudflare.Worker!;
        Assert.True(worker.Complete);
        Assert.True(worker.ScriptUploaded);
        Assert.Equal("d1-id", worker.D1Id);
        Assert.Null(worker.KvId);
        Assert.Equal(WorkerBundle.Version, worker.ScriptVersion);
        Assert.True(worker.IsReady);
        Assert.Equal("https://doushamedia.acme.workers.dev", worker.WorkersDevUrl);
        Assert.Equal([SecretName(storage)], worker.SecretNames);
        Assert.Null(_settings.Value.Publish.BackendUrl);
        Assert.Null(_settings.Value.Publish.Token);
        Assert.False(string.IsNullOrEmpty(worker.AdminSecret));
        Assert.Contains(_stub.Calls, c => c.Path == "/health");
    }

    [Fact]
    public async Task SecretsNeverAppearInProgressOrErrors()
    {
        AddWorkerStorage();
        var messages = new Messages();
        _stub.HealthOk = false;
        await _deployer.CreateAsync("doushamedia", messages, CancellationToken.None);
        var admin = _settings.Value.Cloudflare.Worker!.AdminSecret!;

        _stub.FailScriptUpload = true;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.UpdateAsync(messages, CancellationToken.None));

        var text = string.Join("\n", messages.Items) + "\n" + ex.Message;
        foreach (var secret in new[] { ApiToken, admin, "storage-secret-key" })
            Assert.DoesNotContain(secret, text);
        Assert.Contains(messages.Items, m => m.StartsWith("Worker 已部署，但暂时无法访问"));
    }

    [Fact]
    public async Task FailedScriptUploadKeepsResourcesAndUpdateResumesWithoutRecreatingThem()
    {
        _stub.FailScriptUpload = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None));

        var worker = _settings.Value.Cloudflare.Worker!;
        Assert.Equal("d1-id", worker.D1Id);
        Assert.False(worker.ScriptUploaded);
        Assert.False(worker.Complete);
        Assert.Single(_stub.Signatures("POST d1/database"));

        _stub.FailScriptUpload = false;
        await _deployer.UpdateAsync(new Messages(), CancellationToken.None);

        Assert.Single(_stub.Signatures("POST d1/database"));
        Assert.True(worker.Complete);
        Assert.True(worker.ScriptUploaded);
        Assert.Equal(worker, _settings.Value.Cloudflare.Worker);
    }

    [Fact]
    public async Task CreateRejectsInvalidUsedAndSecondName()
    {
        Assert.Null(WorkerDeployer.ValidateName("doushamedia"));
        Assert.Null(WorkerDeployer.ValidateName("a"));
        foreach (var bad in new[] { "", "Upper", "-lead", "trail-", "a_b", "has space", new string('a', 54) })
            Assert.Equal("名称只能包含小写字母、数字和 -", WorkerDeployer.ValidateName(bad));

        Assert.Equal("名称只能包含小写字母、数字和 -", await _deployer.CheckNameAsync("Bad", CancellationToken.None));
        Assert.Null(await _deployer.CheckNameAsync("doushamedia", CancellationToken.None));
        _stub.ScriptExists = true;
        Assert.Equal("名称已被使用", await _deployer.CheckNameAsync("doushamedia", CancellationToken.None));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None));
        Assert.Equal("名称已被使用", ex.Message);
        Assert.Null(_settings.Value.Cloudflare.Worker);

        _stub.ScriptExists = false;
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.CreateAsync("other", new Messages(), CancellationToken.None));
        Assert.Contains("已经有 Worker", again.Message);
    }

    [Fact]
    public async Task UnverifiedCloudflareIsRejected()
    {
        _settings.Value.Cloudflare.Verified = false;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None));
        Assert.Equal("Cloudflare 未设置或缺少权限", ex.Message);
        Assert.Empty(_stub.Calls);
    }

    [Fact]
    public async Task SetDomainDetachesTheOldDomainFirst()
    {
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        var worker = _settings.Value.Cloudflare.Worker!;
        var zone = new CloudflareZone("zone-1", "example.com");

        await _deployer.SetDomainAsync(zone, " Media ", new Messages(), CancellationToken.None);
        Assert.Equal("dom-id", worker.DomainId);
        Assert.Equal("media.example.com", worker.Hostname);
        Assert.Null(_settings.Value.Publish.BackendUrl);
        var attach = _stub.Calls.Single(c => c.Method == "PUT" && c.Path.EndsWith("/workers/domains"));
        var json = JsonDocument.Parse(attach.Body).RootElement;
        Assert.Equal("media.example.com", json.GetProperty("hostname").GetString());
        Assert.Equal("doushamedia", json.GetProperty("service").GetString());
        Assert.Equal("zone-1", json.GetProperty("zone_id").GetString());

        _stub.Calls.Clear();
        await _deployer.SetDomainAsync(zone, "", new Messages(), CancellationToken.None);
        var calls = _stub.Signatures();
        Assert.Equal(["DELETE workers/domains/dom-id", "PUT workers/domains"], calls);
        Assert.Equal("example.com", worker.Hostname);

        await _deployer.SetDomainAsync(null, null, new Messages(), CancellationToken.None);
        Assert.Null(worker.DomainId);
        Assert.Null(worker.Hostname);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.SetDomainAsync(zone, "bad_name", new Messages(), CancellationToken.None));
        Assert.Equal("子域名格式不正确", ex.Message);
    }

    [Fact]
    public async Task DeleteClearsTheRecordWhenEverythingSucceeds()
    {
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        await _deployer.SetDomainAsync(new CloudflareZone("zone-1", "example.com"), "media", new Messages(), CancellationToken.None);
        var changed = 0;
        _deployer.Changed += () => changed++;
        _settings.Value.Cloudflare.Worker!.KvId = "kv-id"; // left by a former backend
        _settings.Value.Publish.BackendUrl = "https://jelly.example";
        _settings.Value.Publish.Token = "api-key";
        _stub.Calls.Clear();

        await _deployer.DeleteAsync(new Messages(), CancellationToken.None);

        Assert.Equal(["DELETE workers/domains/dom-id", "DELETE workers/scripts/doushamedia", "DELETE d1/database/d1-id",
            "DELETE storage/kv/namespaces/kv-id"], _stub.Signatures());
        Assert.Null(_settings.Value.Cloudflare.Worker);
        Assert.Equal("https://jelly.example", _settings.Value.Publish.BackendUrl);
        Assert.Equal("api-key", _settings.Value.Publish.Token);
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task DeleteKeepsWhatCouldNotBeRemoved()
    {
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        _stub.FailDeleteKv = true;
        _settings.Value.Cloudflare.Worker!.KvId = "kv-id";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _deployer.DeleteAsync(new Messages(), CancellationToken.None));

        Assert.StartsWith("部分资源未能删除：", ex.Message);
        Assert.DoesNotContain(ApiToken, ex.Message);
        var worker = _settings.Value.Cloudflare.Worker!;
        Assert.Null(worker.D1Id);
        Assert.False(worker.ScriptUploaded);
        Assert.False(worker.Complete);
        Assert.Equal("kv-id", worker.KvId);

        _stub.FailDeleteKv = false;
        await _deployer.DeleteAsync(new Messages(), CancellationToken.None);
        Assert.Null(_settings.Value.Cloudflare.Worker);
    }

    [Fact]
    public async Task SecretsFollowTheStorageAccessMode()
    {
        var storage = AddWorkerStorage();
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        var worker = _settings.Value.Cloudflare.Worker!;
        Assert.Equal([SecretName(storage)], worker.SecretNames);

        _storages.Update(storage with { AccessMode = AccessMode.Backend });
        _stub.Calls.Clear();
        await _deployer.SyncSecretsAsync(CancellationToken.None);

        Assert.Contains($"DELETE workers/scripts/doushamedia/secrets/{SecretName(storage)}", _stub.Signatures());
        Assert.DoesNotContain(_stub.Calls, c => c.Method == "PUT" && c.Path.EndsWith("/secrets"));
        Assert.Empty(worker.SecretNames);
    }

    [Fact]
    public async Task SyncSecretsDoesNothingBeforeTheScriptExists()
    {
        AddWorkerStorage();
        await _deployer.SyncSecretsAsync(CancellationToken.None);
        Assert.Empty(_stub.Calls);
    }

    [Fact]
    public async Task RequestSecretSyncRunsOnceInTheBackground()
    {
        var storage = AddWorkerStorage();
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        _deployer.SecretSyncDelay = TimeSpan.FromMilliseconds(30);
        _storages.Update(storage with { AccessMode = AccessMode.Backend });
        _stub.Calls.Clear();

        _deployer.RequestSecretSync();
        _deployer.RequestSecretSync();
        _deployer.RequestSecretSync();
        for (var i = 0; i < 100 && _stub.Signatures("DELETE").Length == 0; i++)
            await Task.Delay(50);
        await Task.Delay(150);

        Assert.Single(_stub.Signatures($"DELETE workers/scripts/doushamedia/secrets/{SecretName(storage)}"));
    }

    private string[] Uploads() => _stub.Calls.Where(c => c.Method == "PUT" && c.Path.EndsWith("/workers/scripts/doushamedia"))
        .Select(c => c.Body).ToArray();

    [Fact]
    public async Task VariablesAreUploadedAgainOnlyWhenTheyChange()
    {
        AddWorkerStorage();
        await _deployer.CreateAsync("doushamedia", new Messages(), CancellationToken.None);
        _stub.Calls.Clear();
        await _deployer.SyncSecretsAsync(CancellationToken.None);
        Assert.Empty(Uploads());

        _settings.Value.Publish.BackendUrl = "https://jelly.example/";
        await _deployer.SyncSecretsAsync(CancellationToken.None);
        Assert.Contains("https://jelly.example", Assert.Single(Uploads()));

        // The Worker's own address (left by the former backend) is not handed to it.
        _stub.Calls.Clear();
        _settings.Value.Publish.BackendUrl = _settings.Value.Cloudflare.Worker!.Url;
        await _deployer.SyncSecretsAsync(CancellationToken.None);
        Assert.DoesNotContain("workers.dev", Assert.Single(Uploads()));
    }

    [Fact]
    public async Task AFormerBackendIsReplacedOnlyByUpdate()
    {
        var cf = _settings.Value.Cloudflare;
        cf.Worker = new WorkerDeployment
        {
            Name = "doushamedia", D1Id = "d1-old", KvId = "kv-old", AdminSecret = "old-admin", ScriptUploaded = true, Complete = true,
            WorkersDevUrl = "https://doushamedia.acme.workers.dev",
        };
        AddWorkerStorage();
        await _deployer.SyncSecretsAsync(CancellationToken.None);
        Assert.Empty(Uploads());
        Assert.False(cf.Worker.IsReady);

        await _deployer.UpdateAsync(new Messages(), CancellationToken.None);
        Assert.Contains("d1-old", Assert.Single(Uploads()));
        Assert.Empty(_stub.Signatures("POST d1/database"));
        Assert.Equal(("kv-old", "old-admin", "https://doushamedia.acme.workers.dev"), (cf.Worker.KvId, cf.Worker.AdminSecret, cf.Worker.Url));
        Assert.True(cf.Worker.IsReady);
    }
}
