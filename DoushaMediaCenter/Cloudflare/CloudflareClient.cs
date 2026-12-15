using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>What a token test found. Error is set when the token is unusable or Cloudflare could not be reached.</summary>
public sealed record CloudflareCheck(string? TokenId, string? AccountId, string? AccountName, IReadOnlyList<string> Missing, string? Error);

/// <summary>A Worker binding. Type: "d1" (Id), "kv" (NamespaceId) or "plain" (Text).</summary>
public sealed record WorkerBinding(string Type, string Name, string? Id = null, string? NamespaceId = null, string? Text = null);

public sealed record KvEntry(string Key, string Base64Value);

public sealed record CloudflareZone(string Id, string Name);

/// <summary>Minimal Cloudflare API client. The token is read per request and never logged.</summary>
public sealed class CloudflareClient(HttpClient http, Func<string?> token)
{
    private const string ApiBase = "https://api.cloudflare.com/client/v4/";

    private const string TokenTemplate =
        """[{"key":"workers_r2","type":"edit"},{"key":"workers_scripts","type":"edit"},{"key":"d1","type":"edit"},{"key":"workers_kv_storage","type":"edit"},{"key":"dns","type":"edit"},{"key":"zone","type":"read"},{"key":"account_settings","type":"read"},{"key":"workers_routes","type":"edit"},{"key":"account_analytics","type":"read"}]""";

    public static string CreateTokenUrl() =>
        "https://dash.cloudflare.com/profile/api-tokens?permissionGroupKeys=" + Uri.EscapeDataString(TokenTemplate)
        + "&accountId=*&zoneId=all&name=DoushaMedia";

    /// <summary>R2 S3 credentials derived from an API token: key id = token id, secret = lowercase hex SHA-256 of the token.</summary>
    public static (string AccessKeyId, string SecretAccessKey) R2Credentials(string tokenId, string token) =>
        (tokenId, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))));

    public async Task<CloudflareCheck> CheckAsync(CancellationToken ct)
    {
        const string invalid = "API Key 无效";
        List<string> missing = [];
        try
        {
            var verify = await GetAsync("user/tokens/verify", ct);
            if (!verify.Ok || verify.Result is not { ValueKind: JsonValueKind.Object } v
                || !v.TryGetProperty("status", out var status) || status.GetString() != "active")
                return new(null, null, null, missing, invalid);
            var tokenId = v.TryGetProperty("id", out var id) ? id.GetString() : null;

            var accounts = await GetAsync("accounts?per_page=5", ct);
            if (!accounts.Ok || accounts.Result is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() == 0)
                return new(tokenId, null, null, missing, accounts.Status == HttpStatusCode.Forbidden
                    ? "API Key 没有读取账户的权限" : "找不到 Cloudflare 账户");
            var account = list[0];
            var accountId = account.GetProperty("id").GetString()!;
            var accountName = account.TryGetProperty("name", out var n) ? n.GetString() : null;

            // Listing endpoints only: they cannot tell read from edit access, just whether the group is present at all.
            async Task Probe(string path, params string[] names)
            {
                if (!(await GetAsync(path, ct)).Ok)
                    missing.AddRange(names);
            }
            await Probe($"accounts/{accountId}/r2/buckets", "R2");
            await Probe($"accounts/{accountId}/workers/scripts", "Worker 创建/删除", "写入秘密键");
            await Probe($"accounts/{accountId}/d1/database", "D1");
            await Probe($"accounts/{accountId}/storage/kv/namespaces", "KV");

            var zones = await GetAsync("zones?per_page=1", ct);
            if (!zones.Ok)
                missing.Add("DNS");
            else if (zones.Result is not { ValueKind: JsonValueKind.Array } z || z.GetArrayLength() == 0)
                missing.Add("DNS（没有可用域名）");
            else if (!(await GetAsync($"zones/{z[0].GetProperty("id").GetString()}/dns_records?per_page=1", ct)).Ok)
                missing.Add("DNS");

            return new(tokenId, accountId, accountName, missing, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return new(null, null, null, missing, "无法连接 Cloudflare：" + e.Message);
        }
    }

    public async Task<IReadOnlyList<string>> ListBucketsAsync(string accountId, CancellationToken ct)
    {
        var r = await GetAsync($"accounts/{accountId}/r2/buckets", ct);
        if (!r.Ok)
            throw new InvalidOperationException($"列出 R2 存储桶失败（HTTP {(int)r.Status}）");
        var names = new List<string>();
        if (r.Result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("buckets", out var buckets)
            && buckets.ValueKind == JsonValueKind.Array)
            foreach (var b in buckets.EnumerateArray())
                if (b.TryGetProperty("name", out var name) && name.GetString() is { } s)
                    names.Add(s);
        return names;
    }

    /// <summary>Asks for the bucket itself: the list is paged and may not show every bucket.</summary>
    public async Task<bool> BucketExistsAsync(string accountId, string name, CancellationToken ct)
    {
        var r = await GetAsync($"accounts/{accountId}/r2/buckets/{Uri.EscapeDataString(name)}", ct);
        if (r.Status == HttpStatusCode.NotFound)
            return false;
        return r.Ok ? true : throw new InvalidOperationException($"查询 R2 存储桶失败（HTTP {(int)r.Status}）");
    }

    public async Task CreateBucketAsync(string accountId, string name, CancellationToken ct)
    {
        using var request = NewRequest(HttpMethod.Post, $"accounts/{accountId}/r2/buckets");
        request.Content = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("API Key 没有新建 Bucket 的权限");
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode || !ParseSuccess(body, out _))
            throw new InvalidOperationException($"创建 R2 存储桶失败（HTTP {(int)response.StatusCode}）");
    }

    // Cloudflare limits (docs: KV bulk write allows 10,000 pairs / 100 MB, bulk delete 10,000 keys); the smaller figures are kept on purpose.
    private const int KvBulkMaxEntries = 1000;
    private const long KvBulkMaxBytes = 50L * 1024 * 1024;

    public async Task<bool> ScriptExistsAsync(string accountId, string name, CancellationToken ct)
    {
        // The script body is returned as multipart, not the JSON envelope, so only the status matters here.
        using var request = NewRequest(HttpMethod.Get, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(name)}");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Cloudflare 请求失败（workers/scripts，HTTP {(int)response.StatusCode}）");
        return true;
    }

    public async Task UploadScriptAsync(string accountId, string name, byte[] module, string compatibilityDate,
        IReadOnlyList<WorkerBinding> bindings, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object?>
        {
            ["main_module"] = "worker.js",
            ["compatibility_date"] = compatibilityDate,
            ["bindings"] = bindings.Select(b => b.Type switch
            {
                "d1" => (object)new { type = "d1", name = b.Name, id = b.Id },
                "kv" => new { type = "kv_namespace", name = b.Name, namespace_id = b.NamespaceId },
                "plain" => new { type = "plain_text", name = b.Name, text = b.Text },
                _ => throw new ArgumentException("未知的绑定类型：" + b.Type),
            }).ToList(),
            // Secrets are written separately; keep them across re-uploads.
            ["keep_bindings"] = new[] { "secret_text" },
        };
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json"), "metadata");
        var file = new ByteArrayContent(module);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/javascript+module");
        form.Add(file, "worker.js", "worker.js");
        await SendAsync(HttpMethod.Put, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(name)}", form, ct);
    }

    public Task DeleteScriptAsync(string accountId, string name, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(name)}?force=true", null, ct, notFoundOk: true);

    public Task PutSecretAsync(string accountId, string script, string name, string value, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(script)}/secrets",
            Json(new { name, text = value, type = "secret_text" }), ct);

    public Task DeleteSecretAsync(string accountId, string script, string name, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(script)}/secrets/{Uri.EscapeDataString(name)}",
            null, ct, notFoundOk: true);

    public async Task<string> CreateD1Async(string accountId, string name, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, $"accounts/{accountId}/d1/database", Json(new { name }), ct);
        return result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("uuid", out var id) && id.GetString() is { } s
            ? s : throw new InvalidOperationException("Cloudflare 没有返回 D1 数据库 Id");
    }

    public Task DeleteD1Async(string accountId, string id, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"accounts/{accountId}/d1/database/{Uri.EscapeDataString(id)}", null, ct, notFoundOk: true);

    public async Task<string> CreateKvAsync(string accountId, string title, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, $"accounts/{accountId}/storage/kv/namespaces", Json(new { title }), ct);
        return result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("id", out var id) && id.GetString() is { } s
            ? s : throw new InvalidOperationException("Cloudflare 没有返回 KV 命名空间 Id");
    }

    public Task DeleteKvAsync(string accountId, string id, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"accounts/{accountId}/storage/kv/namespaces/{Uri.EscapeDataString(id)}", null, ct, notFoundOk: true);

    public async Task KvPutBulkAsync(string accountId, string ns, IReadOnlyList<KvEntry> entries, CancellationToken ct)
    {
        var path = $"accounts/{accountId}/storage/kv/namespaces/{Uri.EscapeDataString(ns)}/bulk";
        var batch = new List<object>();
        long bytes = 0;
        async Task Flush()
        {
            if (batch.Count == 0)
                return;
            await SendAsync(HttpMethod.Put, path, Json(batch), ct);
            batch.Clear();
            bytes = 0;
        }
        foreach (var e in entries)
        {
            var size = e.Base64Value.Length + e.Key.Length + 64;
            if (batch.Count >= KvBulkMaxEntries || (batch.Count > 0 && bytes + size > KvBulkMaxBytes))
                await Flush();
            batch.Add(new { key = e.Key, value = e.Base64Value, base64 = true });
            bytes += size;
        }
        await Flush();
    }

    public async Task KvDeleteBulkAsync(string accountId, string ns, IReadOnlyList<string> keys, CancellationToken ct)
    {
        var path = $"accounts/{accountId}/storage/kv/namespaces/{Uri.EscapeDataString(ns)}/bulk/delete";
        for (var i = 0; i < keys.Count; i += KvBulkMaxEntries)
            await SendAsync(HttpMethod.Post, path, Json(keys.Skip(i).Take(KvBulkMaxEntries).ToList()), ct);
    }

    public async Task<IReadOnlyList<string>> KvListKeysAsync(string accountId, string ns, string prefix, CancellationToken ct)
    {
        var keys = new List<string>();
        string? cursor = null;
        do
        {
            var path = $"accounts/{accountId}/storage/kv/namespaces/{Uri.EscapeDataString(ns)}/keys?limit=1000&prefix={Uri.EscapeDataString(prefix)}"
                + (cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : "");
            var root = await SendRootAsync(HttpMethod.Get, path, null, ct, false);
            if (root is not { } r)
                break;
            if (r.TryGetProperty("result", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var k in list.EnumerateArray())
                    if (k.TryGetProperty("name", out var name) && name.GetString() is { } s)
                        keys.Add(s);
            cursor = r.TryGetProperty("result_info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } cs
                ? cs : null;
        } while (cursor != null);
        return keys;
    }

    public async Task<IReadOnlyList<CloudflareZone>> ListZonesAsync(string accountId, CancellationToken ct)
    {
        var zones = new List<CloudflareZone>();
        for (var page = 1; ; page++)
        {
            var root = await SendRootAsync(HttpMethod.Get,
                $"zones?account.id={Uri.EscapeDataString(accountId)}&per_page=50&page={page}", null, ct, false);
            if (root is not { } r)
                break;
            if (r.TryGetProperty("result", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var z in list.EnumerateArray())
                    if (z.TryGetProperty("id", out var id) && z.TryGetProperty("name", out var name)
                        && id.GetString() is { } i && name.GetString() is { } n)
                        zones.Add(new(i, n));
            var totalPages = r.TryGetProperty("result_info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("total_pages", out var tp) && tp.TryGetInt32(out var t) ? t : 1;
            if (page >= totalPages)
                break;
        }
        return zones;
    }

    public async Task<string?> GetWorkersSubdomainAsync(string accountId, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, $"accounts/{accountId}/workers/subdomain", null, ct, notFoundOk: true);
        return result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("subdomain", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString() : null;
    }

    public Task EnableWorkersDevAsync(string accountId, string script, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"accounts/{accountId}/workers/scripts/{Uri.EscapeDataString(script)}/subdomain",
            Json(new { enabled = true }), ct);

    public async Task<string> AttachDomainAsync(string accountId, string script, string zoneId, string hostname, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Put, $"accounts/{accountId}/workers/domains",
            Json(new { environment = "production", hostname, service = script, zone_id = zoneId }), ct);
        return result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("id", out var id) && id.GetString() is { } s
            ? s : throw new InvalidOperationException("Cloudflare 没有返回自定义域名 Id");
    }

    public Task DetachDomainAsync(string accountId, string domainId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"accounts/{accountId}/workers/domains/{Uri.EscapeDataString(domainId)}", null, ct, notFoundOk: true);

    /// <summary>Runs datasets of the GraphQL Analytics API for one account and returns its account node (cloned).</summary>
    public async Task<JsonElement> QueryAccountAsync(string accountId, string datasets, CancellationToken ct)
    {
        const string denied = "API Key 缺少权限：账户分析 · 读取（Account Analytics: Read）";
        using var request = NewRequest(HttpMethod.Post, "graphql");
        request.Content = Json(new
        {
            query = $"query($account: string!) {{ viewer {{ accounts(filter: {{accountTag: $account}}) {{ {datasets} }} }} }}",
            variables = new { account = accountId },
        });
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new InvalidOperationException(denied);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Cloudflare 请求失败（graphql，HTTP {(int)response.StatusCode}）");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        // GraphQL reports failures with HTTP 200.
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            var first = errors[0];
            var message = first.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            var code = first.TryGetProperty("extensions", out var x) && x.ValueKind == JsonValueKind.Object && x.TryGetProperty("code", out var c)
                && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            throw new InvalidOperationException(code == "authz" || message.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                ? denied : $"Cloudflare 请求失败（graphql）：{message}");
        }
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("viewer", out var viewer) && viewer.ValueKind == JsonValueKind.Object
            && viewer.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array && accounts.GetArrayLength() > 0)
            return accounts[0].Clone();
        throw new InvalidOperationException("Cloudflare 没有返回账户用量");
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    /// <summary>Result of a successful call, or null for a tolerated 404. Error text never contains the token or request body.</summary>
    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct, bool notFoundOk = false)
    {
        var root = await SendRootAsync(method, path, content, ct, notFoundOk);
        return root is { } r && r.TryGetProperty("result", out var result) ? result : null;
    }

    /// <summary>The whole response envelope (cloned), or null for a tolerated 404.</summary>
    private async Task<JsonElement?> SendRootAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct, bool notFoundOk)
    {
        using var request = NewRequest(method, path);
        request.Content = content;
        using var response = await http.SendAsync(request, ct);
        if (notFoundOk && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        var body = await response.Content.ReadAsStringAsync(ct);
        JsonElement? root = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
        }
        var success = root is { } r && r.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
        if (response.IsSuccessStatusCode && success)
            return root;
        var detail = "";
        if (root is { } e && e.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && errors[0].TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } text)
            detail = "：" + text;
        throw new InvalidOperationException($"Cloudflare 请求失败（{path.Split('?')[0]}，HTTP {(int)response.StatusCode}）{detail}");
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, ApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        return request;
    }

    /// <summary>GET; Ok = HTTP success and success=true. A 403 is a normal (not thrown) result.</summary>
    private async Task<(bool Ok, HttpStatusCode Status, JsonElement? Result)> GetAsync(string path, CancellationToken ct)
    {
        using var request = NewRequest(HttpMethod.Get, path);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            return (false, response.StatusCode, null);
        var body = await response.Content.ReadAsStringAsync(ct);
        var ok = ParseSuccess(body, out var result);
        return (ok, response.StatusCode, ok ? result : null);
    }

    private static bool ParseSuccess(string body, out JsonElement? result)
    {
        result = null;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var s) || s.ValueKind != JsonValueKind.True)
            return false;
        if (root.TryGetProperty("result", out var r))
            result = r.Clone();
        return true;
    }
}
