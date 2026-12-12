using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>What a token test found. Error is set when the token is unusable or Cloudflare could not be reached.</summary>
public sealed record CloudflareCheck(string? TokenId, string? AccountId, string? AccountName, IReadOnlyList<string> Missing, string? Error);

/// <summary>Minimal Cloudflare API client. The token is read per request and never logged.</summary>
public sealed class CloudflareClient(HttpClient http, Func<string?> token)
{
    private const string ApiBase = "https://api.cloudflare.com/client/v4/";

    private const string TokenTemplate =
        """[{"key":"workers_r2","type":"edit"},{"key":"workers_scripts","type":"edit"},{"key":"d1","type":"edit"},{"key":"workers_kv_storage","type":"edit"},{"key":"dns","type":"edit"},{"key":"zone","type":"read"},{"key":"account_settings","type":"read"}]""";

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

    public async Task CreateBucketAsync(string accountId, string name, CancellationToken ct)
    {
        using var request = NewRequest(HttpMethod.Post, $"accounts/{accountId}/r2/buckets");
        request.Content = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode || !ParseSuccess(body, out _))
            throw new InvalidOperationException($"创建 R2 存储桶失败（HTTP {(int)response.StatusCode}）");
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
