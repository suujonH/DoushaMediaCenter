using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Scraping;

/// <summary>
/// HTTP access to a MetaTube server: the one in the settings, else the app's own (<paramref name="local"/>), started on
/// the first request. Settings are read on every call.
/// </summary>
public sealed partial class MetaTubeClient(HttpClient http, Func<ScrapeSettings> settings, MetaTubeServer? local = null)
{
    [GeneratedRegex(@"^[A-Za-z0-9_\-]+$")]
    private static partial Regex ProviderName();

    /// <summary>No server is set and the app's own can be used.</summary>
    public bool UsesLocal => Configured == null && local is { IsAvailable: true };

    /// <summary>Whether there is a server to ask at all.</summary>
    public bool HasServer => Configured != null || UsesLocal;

    private string? Configured => settings().MetaTubeUrl?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    /// <summary>The set server, else the app's own once it was started by a request.</summary>
    private string ServerUrl => Configured ?? local?.Url ?? throw NoServer();

    private static InvalidOperationException NoServer() => new("没有可用的 MetaTube：缺少 metatube-server.exe，也没有设置其他服务器");

    public async Task<IReadOnlyList<string>> ListMovieProvidersAsync(CancellationToken cancellationToken = default)
    {
        var data = await GetAsync("/v1/providers", cancellationToken).ConfigureAwait(false);
        var names = new List<string>();
        var movies = data.Obj("movie_providers");
        if (movies.ValueKind == JsonValueKind.Object)
            names.AddRange(movies.EnumerateObject().Select(p => p.Name));
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    public Task<JsonElement> SearchAsync(string provider, string query, CancellationToken ct) =>
        GetAsync($"/v1/movies/search?q={Uri.EscapeDataString(query)}&provider={Uri.EscapeDataString(provider)}&fallback=true", ct);

    public Task<JsonElement> GetInfoAsync(string provider, string id, CancellationToken ct) =>
        GetAsync($"/v1/movies/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(id)}?lazy=true", ct);

    /// <summary>kind: primary, thumb or backdrop.</summary>
    public string ImageUrl(string kind, string provider, string id) =>
        $"{ServerUrl}/v1/images/{kind}/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(id)}";

    /// <summary>Splits "provider:id" or a plain id.</summary>
    public static (string Provider, string Id) SplitId(string provider, string id)
    {
        var i = id.IndexOf(':');
        return i > 0 && ProviderName().IsMatch(id[..i]) ? (id[..i], id[(i + 1)..]) : (provider, id);
    }

    private async Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        var own = UsesLocal;
        var server = own ? await local!.EnsureStartedAsync(ct).ConfigureAwait(false) : Configured ?? throw NoServer();
        using var req = new HttpRequestMessage(HttpMethod.Get, server + pathAndQuery);
        var token = own ? local!.Token : settings().MetaTubeToken?.Trim();
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement root = default;
        try
        {
            using var doc = JsonDocument.Parse(body);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // handled below
        }

        var error = root.Obj("error");
        if (error.ValueKind == JsonValueKind.Object || !resp.IsSuccessStatusCode)
            throw new InvalidOperationException(error.Str("message") ?? $"MetaTube 请求失败（HTTP {(int)resp.StatusCode}）");
        if (root.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("MetaTube 返回了无法解析的内容");
        return root.Obj("data");
    }
}

/// <summary>One MetaTube movie provider (FANZA, JavBus...).</summary>
public sealed class MetaTubeProvider(MetaTubeClient client, string provider) : IMetadataProvider
{
    public MetaTubeProvider(HttpClient http, Func<ScrapeSettings> settings, string provider)
        : this(new MetaTubeClient(http, settings), provider)
    {
    }

    public string Key => "MetaTube:" + provider;
    public string Name => "MetaTube " + provider;
    public ScrapeKind Kind => ScrapeKind.Movie;

    public async Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default)
    {
        var data = await client.SearchAsync(provider, query, cancellationToken).ConfigureAwait(false);
        var list = new List<ScrapeSearchResult>();
        if (data.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var r in data.EnumerateArray())
        {
            var id = r.Str("id");
            if (id is null)
                continue;
            var actual = r.Str("provider") ?? provider;
            var date = ScrapeJson.ParseDate(r.Str("release_date"));
            var title = r.Str("title");
            var resultId = actual.Equals(provider, StringComparison.OrdinalIgnoreCase) ? id : $"{actual}:{id}";
            list.Add(new ScrapeSearchResult(resultId, FormatTitle(r.Str("number"), title) ?? id, date?.Year,
                client.ImageUrl("primary", actual, id), title));
        }

        return list;
    }

    public async Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (ScrapeAddress.Parse(id) is { } address)
        {
            // The server's search takes an address too and answers with the one work behind it.
            id = ScrapeAddress.FanzaId(address)
                ?? (await SearchAsync(ScrapeAddress.ForServer(address), null, cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Id
                ?? throw new InvalidOperationException("网址里没有找到作品");
        }
        var (prov, mid) = MetaTubeClient.SplitId(provider, id);
        var m = await client.GetInfoAsync(prov, mid, cancellationToken).ConfigureAwait(false);
        var actual = m.Str("provider") ?? prov;
        var realId = m.Str("id") ?? mid;
        var date = ScrapeJson.ParseDate(m.Str("release_date"));
        var title = m.Str("title");
        var score = m.Dbl("score");

        var studios = new List<string>();
        var maker = m.Str("maker");
        var label = m.Str("label");
        if (maker is not null)
            studios.Add(maker);
        if (label is not null && !label.Equals(maker, StringComparison.OrdinalIgnoreCase))
            studios.Add(label);

        var people = m.Items("actors").Where(a => a.ValueKind == JsonValueKind.String)
            .Select(a => a.GetString()!.Trim()).Where(a => a.Length > 0).Select(a => new PersonInfo(a, null, "Actor")).ToList();
        if (m.Str("director") is { } director)
            people.Add(new PersonInfo(director, null, "Director"));

        var providerId = $"{actual}:{realId}";
        return new ScrapedMetadata(
            providerId,
            FormatTitle(m.Str("number"), title) ?? realId,
            title,
            m.Str("summary"),
            date?.Year,
            date,
            null,
            score is > 0 ? score * 2 : null,
            m.Items("genres").Where(g => g.ValueKind == JsonValueKind.String).Select(g => g.GetString()!).ToList(),
            studios,
            people,
            new Dictionary<string, string> { ["MetaTube"] = providerId },
            [
                new ScrapedImage(ImageType.Primary, client.ImageUrl("primary", actual, realId)),
                new ScrapedImage(ImageType.Backdrop, client.ImageUrl("backdrop", actual, realId)),
                new ScrapedImage(ImageType.Thumb, client.ImageUrl("thumb", actual, realId)),
            ]);
    }

    private static string? FormatTitle(string? number, string? title)
    {
        if (number is null)
            return title;
        if (title is null || title.Contains(number, StringComparison.OrdinalIgnoreCase))
            return title ?? number;
        return $"{number} {title}";
    }
}
