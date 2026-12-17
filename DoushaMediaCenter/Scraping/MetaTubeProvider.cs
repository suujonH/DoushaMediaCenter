using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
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

    /// <summary>Asks all sites of the server at once; a site that fails is left out. Nothing found gives an empty list.</summary>
    public async Task<IReadOnlyList<MetaTubeHit>> SearchAllAsync(string query, CancellationToken cancellationToken = default) =>
        Hits(await GetAsync($"/v1/movies/search?q={Uri.EscapeDataString(query)}", cancellationToken, missingOk: true).ConfigureAwait(false), null);

    /// <summary>The works of a search answer; <paramref name="provider"/> for those that do not name their site.</summary>
    internal IReadOnlyList<MetaTubeHit> Hits(JsonElement data, string? provider)
    {
        var list = new List<MetaTubeHit>();
        foreach (var r in Array(data))
        {
            if (r.Str("id") is not { } id || (r.Str("provider") ?? provider) is not { } site)
                continue;
            if (Seen.Count > 5000)
                Seen.Clear();
            Seen[(Configured, site, id)] = r;
            var title = r.Str("title");
            list.Add(new MetaTubeHit(site, new ScrapeSearchResult(id, FormatTitle(r, site) ?? id,
                ScrapeJson.ParseDate(r.Str("release_date"))?.Year, ImageUrl("primary", site, id), title, Url: r.Str("homepage"), Number: r.Str("number"))));
        }
        return list;
    }

    /// <summary>The title as the user's template has it. A search result does not say who made the work.</summary>
    internal string? FormatTitle(JsonElement work, string site)
    {
        var date = ScrapeJson.ParseDate(work.Str("release_date"));
        return TitleTemplate.Format(settings().MetaTubeTitle, new Dictionary<string, string?>
        {
            [TitleTemplate.NumberName] = work.Str("number"), [TitleTemplate.TitleName] = work.Str("title"),
            ["制作公司"] = work.Str("maker"), ["厂牌"] = work.Str("label"), ["系列"] = work.Str("series"), ["导演"] = work.Str("director"),
            ["演员"] = string.Join(" ", work.Strings("actors").Distinct()), ["年份"] = date?.Year.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["日期"] = MetaFields.OfDate(date), ["网站"] = site,
        });
    }

    private static IEnumerable<JsonElement> Array(JsonElement data) => data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : [];

    // Search results as the server sent them, of every client: searching and fetching have one each.
    private static readonly ConcurrentDictionary<(string? Server, string Site, string Id), JsonElement> Seen = new();

    /// <summary>
    /// The work. The server refuses one without a cover ("incomplete metadata") though it found the rest: then what its search
    /// says of the work.
    /// </summary>
    /// <param name="Partial">From the search.</param>
    public async Task<(JsonElement Work, bool Partial)> GetInfoAsync(string provider, string id, CancellationToken ct)
    {
        try
        {
            return (await GetAsync($"/v1/movies/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(id)}?lazy=true", ct).ConfigureAwait(false), false);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("incomplete metadata", StringComparison.OrdinalIgnoreCase))
        {
            if (!Seen.TryGetValue((Configured, provider, id), out var found))
            {
                Hits(await SearchAsync(provider, id, ct).ConfigureAwait(false), provider);
                if (!Seen.TryGetValue((Configured, provider, id), out found))
                    throw;
            }
            Log.Info("Scrape", $"MetaTube {provider} has no cover for {id}: taken from its search result");
            return (found, true);
        }
    }

    /// <summary>kind: primary, thumb or backdrop.</summary>
    public string ImageUrl(string kind, string provider, string id) =>
        $"{ServerUrl}/v1/images/{kind}/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(id)}";

    /// <summary>A picture of the site, uncropped, fetched by the server the way the site wants it.</summary>
    public string ImageUrl(string provider, string id, Uri picture) =>
        ImageUrl("backdrop", provider, id) + "?url=" + Uri.EscapeDataString(picture.AbsoluteUri);

    /// <summary>Undefined when the server does not know the actor.</summary>
    public Task<JsonElement> GetActorAsync(string provider, string id, CancellationToken ct) =>
        GetAsync($"/v1/actors/{Uri.EscapeDataString(provider)}/{Uri.EscapeDataString(id)}", ct, missingOk: true);

    // The same work on several sites has the same actors.
    private readonly ConcurrentDictionary<(string? Server, string Name), (string? Id, string? ImageUrl)> _actors = new();

    /// <summary>The "provider:id" and picture of the actor with exactly this name; nulls when no site has one.</summary>
    public async Task<(string? Id, string? ImageUrl)> FindActorAsync(string name, CancellationToken ct)
    {
        if (_actors.TryGetValue((Configured, name), out var known))
            return known;
        var data = await GetAsync($"/v1/actors/search?q={Uri.EscapeDataString(name)}", ct, missingOk: true).ConfigureAwait(false);
        // "名字(别名)" is one actor with two names.
        var names = name.Split(['(', ')', '（', '）', '、'], StringSplitOptions.RemoveEmptyEntries).Append(name).Select(Bare).ToHashSet();
        var sites = Array(data)
            .Where(a => a.Str("id") != null && a.Str("provider") != null && a.Strings("aliases").Append(a.Str("name") ?? "").Any(n => names.Contains(Bare(n))))
            .GroupBy(a => a.Str("provider"))
            // Two actors of one name on a site: which of them it is cannot be told.
            .Where(g => g.Select(a => a.Str("id")).Distinct().Count() == 1).Select(g => g.First())
            // Gfriends has the best pictures but nothing else.
            .OrderBy(a => a.Str("provider") == "Gfriends" ? 1 : 0).ToList();
        var id = sites.Select(a => $"{a.Str("provider")}:{a.Str("id")}").FirstOrDefault();
        var image = Enumerable.Reverse(sites).SelectMany(a => a.Strings("images")).FirstOrDefault();
        return _actors[(Configured, name)] = (id, image);

        static string Bare(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
    }

    /// <summary>Splits "provider:id" or a plain id.</summary>
    public static (string Provider, string Id) SplitId(string provider, string id)
    {
        var i = id.IndexOf(':');
        return i > 0 && ProviderName().IsMatch(id[..i]) ? (id[..i], id[(i + 1)..]) : (provider, id);
    }

    private async Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken ct, bool missingOk = false)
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
        if (missingOk && error.Int("code") == 404)
            return default;
        if (error.ValueKind == JsonValueKind.Object || !resp.IsSuccessStatusCode)
            throw new InvalidOperationException(error.Str("message") ?? $"MetaTube 请求失败（HTTP {(int)resp.StatusCode}）");
        if (root.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("MetaTube 返回了无法解析的内容");
        return root.Obj("data");
    }
}

/// <param name="Provider">The site ("FANZA"); the result's id is the one on that site.</param>
public sealed record MetaTubeHit(string Provider, ScrapeSearchResult Result)
{
    /// <summary>As <see cref="IMetadataProvider.Key"/>.</summary>
    public string Key => "MetaTube:" + Provider;
}

/// <summary>One MetaTube movie provider (FANZA, JavBus...).</summary>
public sealed class MetaTubeProvider(MetaTubeClient client, string provider) : IMetadataProvider
{
    public MetaTubeProvider(HttpClient http, Func<ScrapeSettings> settings, string provider)
        : this(new MetaTubeClient(http, settings), provider)
    {
    }

    public string Key => "MetaTube:" + provider;
    /// <summary>The site: MetaTube is only how it is asked.</summary>
    public string Name => provider;
    public ScrapeKind Kind => ScrapeKind.Movie;

    public async Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default)
    {
        var data = await client.SearchAsync(provider, query, cancellationToken).ConfigureAwait(false);
        return client.Hits(data, provider).Select(h => h.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
            ? h.Result : h.Result with { Id = $"{h.Provider}:{h.Result.Id}" }).ToList();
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
        var (m, partial) = await client.GetInfoAsync(prov, mid, cancellationToken).ConfigureAwait(false);
        var actual = m.Str("provider") ?? prov;
        var realId = m.Str("id") ?? mid;
        var date = ScrapeJson.ParseDate(m.Str("release_date"));
        var title = m.Str("title");
        var score = m.Dbl("score");

        var people = await ActorsAsync(m.Strings("actors").Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        if (m.Str("director") is { } director)
            people.Add(new PersonInfo(director, null, "Director"));

        var providerId = $"{actual}:{realId}";
        return new ScrapedMetadata(
            providerId,
            client.FormatTitle(m, actual) ?? realId,
            title,
            m.Str("summary"),
            date?.Year,
            date,
            null,
            score is > 0 ? score * 2 : null,
            m.Strings("genres").ToList(),
            m.Str("maker") is { } maker ? [maker] : [],
            people,
            null,
            Images(m, actual, realId, partial),
            Extra: ScrapeJson.Extra(
                (MetaFields.Number, m.Str("number")),
                (MetaFields.Runtime, m.Int("runtime") is > 0 and var runtime ? MetaFields.OfNumber(runtime) : null),
                (MetaFields.Collection, m.Str("series")),
                (MetaFields.Labels, MetaFields.OfList(m.Str("label") is { } label ? [label] : [])),
                (MetaFields.Trailers, MetaFields.OfList(new[] { m.Str("preview_video_url"), m.Str("preview_video_hls_url") }.OfType<string>()))),
            Url: m.Str("homepage"),
            Raw: ScrapeJson.Raw(m));
    }

    /// <summary>Works only name their actors; picture and id come from the actor sites, as far as they answer.</summary>
    private async Task<List<PersonInfo>> ActorsAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var people = new PersonInfo[names.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                (string? Id, string? ImageUrl) actor = default;
                try
                {
                    actor = await client.FindActorAsync(names[i], ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException
                                              || e is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    Log.Warning("Scrape", $"MetaTube actor {names[i]}: {e.Message}");
                }
                people[i] = new PersonInfo(names[i], null, "Actor", actor.ImageUrl,
                    actor.Id == null ? null : new Dictionary<string, string> { ["MetaTube"] = actor.Id });
            }).ConfigureAwait(false);
        return people.ToList();
    }

    /// <summary>The server's three versions of the cover, then the site's own small cover and the previews as they are.</summary>
    /// <param name="partial">The server has no cover to make versions of.</param>
    private List<ScrapedImage> Images(JsonElement m, string site, string id, bool partial)
    {
        var images = partial ? [] : new List<ScrapedImage>
        {
            new(ImageType.Primary, client.ImageUrl("primary", site, id)),
            new(ImageType.Backdrop, client.ImageUrl("backdrop", site, id)),
            new(ImageType.Thumb, client.ImageUrl("thumb", site, id)),
        };
        Add(ImageType.Primary, m.Str("big_thumb_url") ?? m.Str("thumb_url"));
        foreach (var preview in m.Strings("preview_images").Distinct())
            Add(ImageType.Backdrop, preview);
        if (partial)
            Add(ImageType.Thumb, m.Str("cover_url"));
        return images;

        void Add(ImageType type, string? url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var picture) && picture.Scheme is "http" or "https")
                images.Add(new ScrapedImage(type, client.ImageUrl(site, id, picture)));
        }
    }
}
