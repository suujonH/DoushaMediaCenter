using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DoushaMediaCenter.Sync;

/// <summary>One Jellyfin/Web user as listed by the backend. LastLoginAt is Unix milliseconds.</summary>
public sealed record AdminUser(string Id, string Name, bool IsAdmin, bool HasPassword, long? LastLoginAt);

/// <summary>The backend rejected an admin call; Message is the backend's own {error} text when present.</summary>
public sealed class AdminUsersException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>HTTP client for /admin/v1/users. The secret is only sent as a Bearer header.</summary>
public sealed class AdminUsersClient(HttpClient http, Uri baseUrl, string secret)
{
    // Null fields are omitted on write so "unchanged" is not sent as null.
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    sealed record ListResponse(List<AdminUser>? Users);

    sealed record IdResponse(string? Id);

    public async Task<IReadOnlyList<AdminUser>> ListAsync(CancellationToken ct = default)
    {
        using var message = Build(HttpMethod.Get, "");
        var response = await SendAsync<ListResponse>(message, ct);
        return response.Users ?? [];
    }

    public async Task<string> CreateAsync(string name, string? password, bool isAdmin, CancellationToken ct = default)
    {
        using var message = Build(HttpMethod.Post, "");
        message.Content = JsonContent.Create(new { name, password, isAdmin }, options: Json);
        var response = await SendAsync<IdResponse>(message, ct);
        return response.Id ?? "";
    }

    /// <summary>Null arguments are left unchanged; password "" clears it.</summary>
    public async Task UpdateAsync(string id, string? name = null, string? password = null, bool? isAdmin = null,
        CancellationToken ct = default)
    {
        using var message = Build(HttpMethod.Put, "/" + Uri.EscapeDataString(id));
        message.Content = JsonContent.Create(new { name, password, isAdmin }, options: Json);
        await SendAsync<JsonElement?>(message, ct);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        using var message = Build(HttpMethod.Delete, "/" + Uri.EscapeDataString(id));
        await SendAsync<JsonElement?>(message, ct);
    }

    HttpRequestMessage Build(HttpMethod method, string suffix)
    {
        var root = baseUrl.AbsoluteUri.TrimEnd('/');
        var message = new HttpRequestMessage(method, $"{root}/admin/v1/users{suffix}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return message;
    }

    async Task<T> SendAsync<T>(HttpRequestMessage message, CancellationToken ct)
    {
        using var response = await http.SendAsync(message, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
            return JsonSerializer.Deserialize<T>(text, Json)!;

        string? error = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                error = e.GetString();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // Body may be empty or not JSON.
        }
        error ??= $"{(int)response.StatusCode} {response.StatusCode}";
        if (secret.Length > 0)
            error = error.Replace(secret, "***");
        throw new AdminUsersException(error, (int)response.StatusCode);
    }
}
