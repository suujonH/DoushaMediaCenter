using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DoushaMediaCenter.Sync;

/// <summary>Another MediaCenter holds an unexpired lease, or our lease is no longer valid (HTTP 409).</summary>
public sealed class SyncLeaseException(string holder) : Exception($"Sync lease held by {holder}")
{
    public string Holder { get; } = holder;
}

/// <summary>The remote appliedSeq differs from the pushed baseSeq (HTTP 412).</summary>
public sealed class SyncGapException(long appliedSeq) : Exception($"Sync gap; remote appliedSeq is {appliedSeq}")
{
    public long AppliedSeq { get; } = appliedSeq;
}

/// <summary>HTTP client for the remote sync protocol (plan section 6). The secret is only sent as a Bearer header.</summary>
public sealed class SyncClient(HttpClient http, Uri baseUrl, string secret)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LeaseResponse> LeaseAsync(LeaseRequest request, CancellationToken ct = default) =>
        PostAsync<LeaseResponse>("lease", request, ct);

    public Task<PushResponse> PushAsync(PushRequest request, CancellationToken ct = default) =>
        PostAsync<PushResponse>("push", request, ct);

    public Task SnapshotAsync(SnapshotRequest request, CancellationToken ct = default) =>
        PostAsync<JsonElement?>("snapshot", request, ct);

    public async Task<RemoteChangesResponse> GetRemoteChangesAsync(string token, long after, CancellationToken ct = default)
    {
        using var message = Build(HttpMethod.Get,
            $"remote-changes?after={after}&token={Uri.EscapeDataString(token)}");
        return await SendAsync<RemoteChangesResponse>(message, ct);
    }

    public Task AckAsync(AckRequest request, CancellationToken ct = default) =>
        PostAsync<JsonElement?>("ack", request, ct);

    public async Task PutConfigAsync(ConfigRequest request, CancellationToken ct = default)
    {
        try
        {
            await SendJsonAsync<JsonElement?>(HttpMethod.Put, "config", request, ct);
        }
        catch (HttpRequestException e) when (e.StatusCode is { } status)
        {
            // The body holds credentials and an error page may echo it: keep the status only.
            throw new HttpRequestException($"{(int)status} {status}", null, status);
        }
    }

    HttpRequestMessage Build(HttpMethod method, string path)
    {
        var root = baseUrl.AbsoluteUri.TrimEnd('/');
        var message = new HttpRequestMessage(method, $"{root}/sync/v1/{path}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return message;
    }

    Task<T> PostAsync<T>(string path, object body, CancellationToken ct) =>
        SendJsonAsync<T>(HttpMethod.Post, path, body, ct);

    async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var message = Build(method, path);
        message.Content = JsonContent.Create(body, body.GetType(), options: Json);
        return await SendAsync<T>(message, ct);
    }

    async Task<T> SendAsync<T>(HttpRequestMessage message, CancellationToken ct)
    {
        using var response = await http.SendAsync(message, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
            return JsonSerializer.Deserialize<T>(text, Json)!;

        switch (response.StatusCode)
        {
            case HttpStatusCode.Conflict:
                throw new SyncLeaseException(Field(text, "holder")?.GetString() ?? "unknown");
            case HttpStatusCode.PreconditionFailed:
                throw new SyncGapException(Field(text, "appliedSeq")?.GetInt64() ?? 0);
        }
        if (secret.Length > 0)
            text = text.Replace(secret, "***");
        var snippet = text.Length > 300 ? text[..300] : text;
        throw new HttpRequestException($"{(int)response.StatusCode} {response.StatusCode}: {snippet}", null, response.StatusCode);
    }

    // Best-effort read of one field from an error body; bodies may be empty or not JSON.
    static JsonElement? Field(string text, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty(name, out var value) ? value.Clone() : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
