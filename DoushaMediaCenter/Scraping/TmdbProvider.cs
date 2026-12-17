using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Scraping;

/// <summary>Small helpers to read loosely-typed JSON from scraper responses.</summary>
internal static class ScrapeJson
{
    public static string? Str(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static int? Int(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
            return n;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out n) ? n : null;
    }

    public static double? Dbl(this JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;
    }

    public static JsonElement Obj(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    public static IEnumerable<JsonElement> Items(this JsonElement e, string name)
    {
        var a = e.Obj(name);
        return a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
    }

    /// <summary>Lenient date: "2021-03-05", "2021-03-05T00:00:00Z"; empty and year 1 mean unknown.</summary>
    public static DateOnly? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length < 10)
            return null;
        if (!DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return null;
        return d.Year <= 1 ? null : d;
    }

    public static List<string> Names(this IEnumerable<JsonElement> items, string name = "name") =>
        items.Select(i => i.Str(name)).OfType<string>().ToList();

    /// <summary>The strings of an array.</summary>
    public static IEnumerable<string> Strings(this JsonElement e, string name) =>
        e.Items(name).Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!.Trim()).Where(s => s.Length > 0);

    /// <summary>The object as JSON text, without one property and with others added or replaced.</summary>
    public static string Raw(JsonElement e, string? without = null, params (string Name, JsonElement Value)[] with)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var p in e.EnumerateObject().Where(p => p.Name != without && with.All(w => w.Name != p.Name)))
                p.WriteTo(writer);
            foreach (var (name, value) in with.Where(w => w.Value.ValueKind != JsonValueKind.Undefined))
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The values there are, by <see cref="MetaField.Key"/>.</summary>
    public static Dictionary<string, string> Extra(params (string Key, string? Value)[] values) =>
        values.Where(v => v.Value != null).ToDictionary(v => v.Key, v => v.Value!);
}

/// <summary>Shared TMDb v3 HTTP access. Settings are read on every call.</summary>
public sealed class TmdbClient(HttpClient http, Func<ScrapeSettings> settings)
{
    public const string DefaultApiUrl = "https://api.themoviedb.org/3";
    public const string DefaultImageUrl = "https://image.tmdb.org/t/p/original";
    public const string SiteUrl = "https://www.themoviedb.org";

    public string Language => settings().EffectiveLanguage;

    /// <summary>Two-letter language code, e.g. "zh".</summary>
    public string Language2 => Language.Split('-')[0];

    /// <summary>Country used for certifications: zh-CN gives CN.</summary>
    public string Region
    {
        get
        {
            var parts = Language.Split('-');
            return parts.Length > 1 ? parts[^1].ToUpperInvariant() : "US";
        }
    }

    public string? ImageUrl(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        var s = settings();
        var b = string.IsNullOrWhiteSpace(s.TmdbImageUrl) ? DefaultImageUrl : s.TmdbImageUrl.Trim().TrimEnd('/');
        return b + (path.StartsWith('/') ? path : "/" + path);
    }

    /// <param name="missingOk">Nothing at that address gives an undefined element instead of an error.</param>
    public async Task<JsonElement> GetAsync(string path, IEnumerable<(string Key, string? Value)> query, CancellationToken ct, bool missingOk = false)
    {
        var s = settings();
        var key = s.TmdbApiKey?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("未设置 TMDb API Key（设置 › 刮削）");

        var bearer = key.StartsWith("eyJ", StringComparison.Ordinal);
        var pairs = query.Where(q => !string.IsNullOrEmpty(q.Value)).ToList();
        if (!bearer)
            pairs.Add(("api_key", key));
        var baseUrl = string.IsNullOrWhiteSpace(s.TmdbApiUrl) ? DefaultApiUrl : s.TmdbApiUrl.Trim().TrimEnd('/');
        var url = baseUrl + path + "?" + string.Join('&', pairs.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value!)}"));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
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

        if (missingOk && resp.StatusCode == HttpStatusCode.NotFound)
            return default;
        if (!resp.IsSuccessStatusCode)
        {
            var msg = root.Str("status_message");
            throw new InvalidOperationException(
                $"TMDb 请求失败（HTTP {(int)resp.StatusCode}）" + (msg is null ? "" : "：" + msg));
        }

        if (root.ValueKind == JsonValueKind.Undefined)
            throw new InvalidOperationException("TMDb 返回了无法解析的内容");
        return root;
    }

    public static string ParseId(string id)
    {
        var m = Regex.Match(id ?? "", @"/(?:movie|tv|person)/(\d+)");
        if (!m.Success)
            m = Regex.Match(id ?? "", @"\d+");
        if (!m.Success)
            throw new InvalidOperationException($"无法识别的 TMDb ID：{id}");
        return m.Groups[m.Groups.Count - 1].Value;
    }

    /// <summary>
    /// Details with their parts in one request, and the pictures in another: only without a language are they of every language.
    /// </summary>
    public async Task<(JsonElement Details, JsonElement Images)> GetWithImagesAsync(string path, string parts, CancellationToken ct)
    {
        var details = GetAsync(path, [("language", Language), ("append_to_response", parts), ("include_video_language", VideoLanguages)], ct);
        var images = GetAsync(path + "/images", [], ct);
        await Task.WhenAll(details, images).ConfigureAwait(false);
        return (details.Result, images.Result);
    }

    private string VideoLanguages => string.Join(',', new[] { Language2, "en", "ja", "ko", "null" }.Distinct());

    /// <summary>The ids of the regular cast, to tell the guests apart in aggregate_credits.</summary>
    public static IEnumerable<string> CastIds(JsonElement item) => item.Obj("credits").Items("cast").Names("id");

    /// <summary>
    /// Everyone of "credits", or of "aggregate_credits" (the whole run of a series or season) where it is there.
    /// Cast members not among <paramref name="regulars"/> are guests; without any regulars nobody is.
    /// </summary>
    public IReadOnlyList<PersonInfo> People(JsonElement item, IReadOnlySet<string>? regulars = null)
    {
        var people = new PeopleList(this);
        foreach (var c in item.Items("created_by"))
            people.Add(c, "Creator", ["Creator"]);
        var aggregate = item.Obj("aggregate_credits");
        var credits = aggregate.Items("cast").Any() || aggregate.Items("crew").Any() ? aggregate : item.Obj("credits");
        var cast = credits.Items("cast").OrderBy(c => c.Int("order") ?? int.MaxValue)
            .ToLookup(c => regulars is { Count: > 0 } && c.Str("id") is { } id && !regulars.Contains(id));
        foreach (var c in cast[false])
            people.Add(c, "Actor", Roles(c));
        foreach (var c in cast[true])
            people.Add(c, "GuestStar", Roles(c));
        people.AddCrew(credits.Items("crew"));
        return people.List;

        static IEnumerable<string?> Roles(JsonElement c) => c.Items("roles").Any()
            ? c.Items("roles").OrderByDescending(r => r.Int("episode_count") ?? 0).Select(r => r.Str("character"))
            : [c.Str("character")];
    }

    /// <summary>An episode lists only its guests and crew; the season's regular cast belongs to every episode.</summary>
    public IReadOnlyList<PersonInfo> EpisodePeople(JsonElement episode, JsonElement season)
    {
        var people = new PeopleList(this);
        foreach (var c in season.Obj("credits").Items("cast").OrderBy(c => c.Int("order") ?? int.MaxValue))
            people.Add(c, "Actor", [c.Str("character")]);
        foreach (var c in episode.Items("guest_stars").OrderBy(c => c.Int("order") ?? int.MaxValue))
            people.Add(c, "GuestStar", [c.Str("character")]);
        people.AddCrew(episode.Items("crew"));
        return people.List;
    }

    /// <summary>One entry per person and type, with all their roles or jobs in it.</summary>
    private sealed class PeopleList(TmdbClient client)
    {
        private readonly Dictionary<(string Type, string Person), int> _index = [];

        public List<PersonInfo> List { get; } = [];

        public void Add(JsonElement person, string type, IEnumerable<string?> roles)
        {
            if (person.Str("name") is not { } name)
                return;
            var id = person.Str("id");
            if (!_index.TryGetValue((type, id ?? name), out var i))
            {
                i = _index[(type, id ?? name)] = List.Count;
                List.Add(new PersonInfo(name, null, type, client.ImageUrl(person.Str("profile_path")),
                    id is null ? null : new Dictionary<string, string> { ["Tmdb"] = id }));
            }
            var all = (List[i].Role?.Split(" / ") ?? []).Union(roles.OfType<string>()).ToList();
            List[i] = List[i] with { Role = all.Count == 0 ? null : string.Join(" / ", all) };
        }

        public void AddCrew(IEnumerable<JsonElement> crew)
        {
            var jobs = crew.SelectMany(c => (c.Items("jobs").Any() ? c.Items("jobs") : [c]).Select(j => (Person: c, Job: j.Str("job"))))
                .Select(c => (c.Person, c.Job, Type: CrewType(c.Job))).ToList();
            foreach (var type in new[] { "Director", "Writer", "Producer" })
                foreach (var c in jobs.Where(c => c.Type == type))
                    Add(c.Person, type, [c.Job]);
        }
    }

    private static string? CrewType(string? job) => job switch
    {
        "Director" or "Co-Director" or "Series Director" => "Director",
        "Writer" or "Co-Writer" or "Screenplay" or "Teleplay" or "Story" or "Original Story" or "Short Story" or "Novel" or "Book"
            or "Comic Book" or "Graphic Novel" or "Theatre Play" or "Author" or "Characters" or "Adaptation" or "Scenario Writer"
            or "Series Composition" or "Original Film Writer" or "Original Series Creator" or "Original Concept" or "Idea" => "Writer",
        _ when job?.EndsWith("Producer", StringComparison.Ordinal) == true => "Producer",
        _ => null,
    };

    /// <summary>
    /// All pictures: of each type the one TMDb shows first, then those in the user's language, without text, in the
    /// work's language, English and the rest.
    /// </summary>
    public IReadOnlyList<ScrapedImage> Images(JsonElement item, JsonElement images)
    {
        var original = item.Str("original_language");
        var list = new List<ScrapedImage>();
        Add(ImageType.Primary, "posters", item.Str("poster_path"));
        Add(ImageType.Backdrop, "backdrops", item.Str("backdrop_path"));
        Add(ImageType.Logo, "logos", null);
        return list;

        void Add(ImageType type, string name, string? main)
        {
            var found = images.Items(name).Where(i => i.Str("file_path") != null).ToList();
            if (main != null && found.All(i => i.Str("file_path") != main))
                list.Add(new ScrapedImage(type, ImageUrl(main)!));
            list.AddRange(found.OrderBy(i => i.Str("file_path") == main ? -1 : Rank(Lang(i))).DistinctBy(i => i.Str("file_path"))
                .Select(i => new ScrapedImage(type, ImageUrl(i.Str("file_path"))!, i.Int("width"), i.Int("height"), Lang(i))));
        }

        int Rank(string? language) => language == Language2 ? 0 : language == null ? 1 : language == original ? 2 : language == "en" ? 3 : 4;

        // "xx" is also "no language".
        static string? Lang(JsonElement image) => image.Str("iso_639_1") is { } l and not "xx" ? l : null;
    }

    private static readonly (string Name, string Key)[] Sites =
    [
        ("imdb_id", "Imdb"), ("tvdb_id", "Tvdb"), ("wikidata_id", "Wikidata"), ("tvrage_id", "TvRage"), ("freebase_mid", "Freebase"),
        ("facebook_id", "Facebook"), ("instagram_id", "Instagram"), ("twitter_id", "Twitter"), ("tiktok_id", "TikTok"), ("youtube_id", "YouTube"),
    ];

    /// <summary>The TMDb id and those of "external_ids".</summary>
    public static Dictionary<string, string> Ids(string id, JsonElement item)
    {
        var ids = new Dictionary<string, string> { ["Tmdb"] = id };
        foreach (var (name, key) in Sites)
            if ((item.Obj("external_ids").Str(name) ?? item.Str(name)) is { } value and not "0")
                ids[key] = value;
        return ids;
    }

    /// <summary>Addresses of the trailers and teasers: trailers, the user's language and official ones first.</summary>
    public string? Trailers(JsonElement item) => MetaFields.OfList(item.Obj("videos").Items("results")
        .Where(v => v.Str("type") is "Trailer" or "Teaser")
        .OrderBy(v => v.Str("type") == "Trailer" ? 0 : 1).ThenBy(v => v.Str("iso_639_1") == Language2 ? 0 : 1)
        .ThenBy(v => v.Obj("official").ValueKind == JsonValueKind.True ? 0 : 1)
        .Select(v => (v.Str("site"), v.Str("key")) switch
        {
            ("YouTube", { } key) => "https://www.youtube.com/watch?v=" + key,
            ("Vimeo", { } key) => "https://vimeo.com/" + key,
            _ => null,
        }).OfType<string>());

    /// <summary>The other titles, those of the user's country first.</summary>
    public string? AlternativeTitles(JsonElement item)
    {
        var titles = item.Obj("alternative_titles");
        return MetaFields.OfList(titles.Items("titles").Concat(titles.Items("results"))
            .OrderBy(t => t.Str("iso_3166_1") == Region ? 0 : 1).Names("title"));
    }

    /// <summary>"keywords" of a movie, "results" of a series.</summary>
    public static string? Tags(JsonElement item) =>
        MetaFields.OfList(item.Obj("keywords").Items("keywords").Concat(item.Obj("keywords").Items("results")).Names());

    public static string? Countries(JsonElement item) =>
        MetaFields.OfList(item.Items("production_countries").Names() is { Count: > 0 } names ? names : item.Strings("origin_country"));

    public static string? Languages(JsonElement item) =>
        MetaFields.OfList(item.Items("spoken_languages").Select(l => l.Str("name") ?? l.Str("english_name")).OfType<string>());

    /// <summary>A number as a field value; TMDb gives 0 for unknown.</summary>
    public static string? Positive(double? number) => number > 0 ? MetaFields.OfNumber(number) : null;

    public static double? Rating(JsonElement e) =>
        (e.Int("vote_count") ?? 0) == 0 ? null : e.Dbl("vote_average");
}

public sealed class TmdbMovieProvider : IMetadataProvider
{
    private readonly TmdbClient _client;

    public TmdbMovieProvider(HttpClient http, Func<ScrapeSettings> settings) : this(new TmdbClient(http, settings))
    {
    }

    public TmdbMovieProvider(TmdbClient client) => _client = client;

    public string Key => "TmdbMovie";
    public string Name => "TMDb 电影";
    public ScrapeKind Kind => ScrapeKind.Movie;

    public async Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default)
    {
        var results = await SearchCoreAsync(query, year, cancellationToken).ConfigureAwait(false);
        if (results.Count == 0 && year is not null)
            results = await SearchCoreAsync(query, null, cancellationToken).ConfigureAwait(false);
        return results;
    }

    private async Task<List<ScrapeSearchResult>> SearchCoreAsync(string query, int? year, CancellationToken ct)
    {
        var root = await _client.GetAsync("/search/movie",
        [
            ("query", query),
            ("year", year?.ToString(CultureInfo.InvariantCulture)),
            ("language", _client.Language),
            ("include_adult", "false"),
        ], ct).ConfigureAwait(false);

        var list = new List<ScrapeSearchResult>();
        foreach (var r in root.Items("results"))
        {
            var id = r.Str("id");
            if (id is null)
                continue;
            var date = ScrapeJson.ParseDate(r.Str("release_date"));
            list.Add(new ScrapeSearchResult(id, r.Str("title") ?? r.Str("original_title") ?? id, date?.Year,
                _client.ImageUrl(r.Str("poster_path")), r.Str("original_title"), r.Str("overview"), $"{TmdbClient.SiteUrl}/movie/{id}"));
        }

        return list;
    }

    public async Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        var tmdbId = TmdbClient.ParseId(id);
        var (m, images) = await _client.GetWithImagesAsync($"/movie/{tmdbId}",
            "credits,release_dates,external_ids,keywords,videos,alternative_titles,translations", cancellationToken).ConfigureAwait(false);

        var date = ScrapeJson.ParseDate(m.Str("release_date"));
        tmdbId = m.Str("id") ?? tmdbId;

        return new ScrapedMetadata(
            tmdbId,
            m.Str("title") ?? m.Str("original_title") ?? tmdbId,
            m.Str("original_title"),
            m.Str("overview"),
            date?.Year,
            date,
            Certification(m.Obj("release_dates")),
            TmdbClient.Rating(m),
            m.Items("genres").Names(),
            m.Items("production_companies").Names(),
            _client.People(m),
            TmdbClient.Ids(tmdbId, m),
            _client.Images(m, images),
            Extra: ScrapeJson.Extra(
                (MetaFields.AlternativeTitles, _client.AlternativeTitles(m)),
                (MetaFields.Tagline, m.Str("tagline")),
                (MetaFields.Status, m.Str("status")),
                (MetaFields.Runtime, TmdbClient.Positive(m.Dbl("runtime"))),
                (MetaFields.Votes, TmdbClient.Positive(m.Dbl("vote_count"))),
                (MetaFields.Popularity, TmdbClient.Positive(m.Dbl("popularity"))),
                (MetaFields.Tags, TmdbClient.Tags(m)),
                (MetaFields.Collection, m.Obj("belongs_to_collection").Str("name")),
                (MetaFields.Countries, TmdbClient.Countries(m)),
                (MetaFields.OriginalLanguage, m.Str("original_language")),
                (MetaFields.Languages, TmdbClient.Languages(m)),
                (MetaFields.Budget, TmdbClient.Positive(m.Dbl("budget"))),
                (MetaFields.Revenue, TmdbClient.Positive(m.Dbl("revenue"))),
                (MetaFields.Homepage, m.Str("homepage")),
                (MetaFields.Trailers, _client.Trailers(m))),
            Url: $"{TmdbClient.SiteUrl}/movie/{tmdbId}",
            Raw: ScrapeJson.Raw(m, null, ("images", images)));
    }

    private string? Certification(JsonElement releaseDates)
    {
        foreach (var region in new[] { _client.Region, "US" })
        {
            var country = releaseDates.Items("results").FirstOrDefault(r => r.Str("iso_3166_1") == region);
            var cert = country.Items("release_dates").Select(d => d.Str("certification")).FirstOrDefault(c => c is not null);
            if (cert is not null)
                return cert;
        }

        return null;
    }
}

public sealed class TmdbSeriesProvider : IMetadataProvider
{
    private readonly TmdbClient _client;

    public TmdbSeriesProvider(HttpClient http, Func<ScrapeSettings> settings) : this(new TmdbClient(http, settings))
    {
    }

    public TmdbSeriesProvider(TmdbClient client) => _client = client;

    public string Key => "TmdbSeries";
    public string Name => "TMDb 剧集";
    public ScrapeKind Kind => ScrapeKind.Series;

    public async Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default)
    {
        var results = await SearchCoreAsync(query, year, cancellationToken).ConfigureAwait(false);
        if (results.Count == 0 && year is not null)
            results = await SearchCoreAsync(query, null, cancellationToken).ConfigureAwait(false);
        return results;
    }

    private async Task<List<ScrapeSearchResult>> SearchCoreAsync(string query, int? year, CancellationToken ct)
    {
        var root = await _client.GetAsync("/search/tv",
        [
            ("query", query),
            ("first_air_date_year", year?.ToString(CultureInfo.InvariantCulture)),
            ("language", _client.Language),
        ], ct).ConfigureAwait(false);

        var list = new List<ScrapeSearchResult>();
        foreach (var r in root.Items("results"))
        {
            var id = r.Str("id");
            if (id is null)
                continue;
            var date = ScrapeJson.ParseDate(r.Str("first_air_date"));
            list.Add(new ScrapeSearchResult(id, r.Str("name") ?? r.Str("original_name") ?? id, date?.Year,
                _client.ImageUrl(r.Str("poster_path")), r.Str("original_name"), r.Str("overview"), $"{TmdbClient.SiteUrl}/tv/{id}"));
        }

        return list;
    }

    public async Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        var tmdbId = TmdbClient.ParseId(id);
        var (t, images) = await _client.GetWithImagesAsync($"/tv/{tmdbId}",
            "credits,aggregate_credits,content_ratings,external_ids,keywords,videos,alternative_titles,translations", cancellationToken).ConfigureAwait(false);
        tmdbId = t.Str("id") ?? tmdbId;

        var numbers = t.Items("seasons").Where(s => s.Int("season_number") is { } n && (n != 0 || s.Int("episode_count") > 0))
            .Select(s => s.Int("season_number")!.Value).ToList();
        // Each season by itself: appended to the series it would come without its own credits, ids and pictures.
        var answers = new (JsonElement Details, JsonElement Images)[numbers.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, numbers.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) => answers[i] = await _client.GetWithImagesAsync($"/tv/{tmdbId}/season/{numbers[i]}",
                "credits,aggregate_credits,external_ids,videos,translations", ct).ConfigureAwait(false)).ConfigureAwait(false);

        var date = ScrapeJson.ParseDate(t.Str("first_air_date"));
        var ended = t.Str("status") is "Ended" or "Canceled";
        var regulars = answers.Select(a => a.Details).Prepend(t).SelectMany(TmdbClient.CastIds).ToHashSet();
        return new ScrapedMetadata(
            tmdbId,
            t.Str("name") ?? t.Str("original_name") ?? tmdbId,
            t.Str("original_name"),
            t.Str("overview"),
            date?.Year,
            date,
            ContentRating(t.Obj("content_ratings")),
            TmdbClient.Rating(t),
            t.Items("genres").Names(),
            t.Items("networks").Concat(t.Items("production_companies")).Names().Distinct().ToList(),
            _client.People(t, regulars),
            TmdbClient.Ids(tmdbId, t),
            _client.Images(t, images),
            answers.Select((a, i) => Season(tmdbId, numbers[i], a.Details, a.Images, ended || numbers[i] < numbers.Max())).ToList(),
            ScrapeJson.Extra(
                (MetaFields.AlternativeTitles, _client.AlternativeTitles(t)),
                (MetaFields.Tagline, t.Str("tagline")),
                (MetaFields.End, ended ? MetaFields.OfDate(ScrapeJson.ParseDate(t.Str("last_air_date"))) : null),
                (MetaFields.Status, t.Str("status")),
                (MetaFields.Runtime, t.Items("episode_run_time").Where(r => r.ValueKind == JsonValueKind.Number)
                    .Select(r => TmdbClient.Positive(r.GetDouble())).FirstOrDefault(r => r != null)),
                (MetaFields.Votes, TmdbClient.Positive(t.Dbl("vote_count"))),
                (MetaFields.Popularity, TmdbClient.Positive(t.Dbl("popularity"))),
                (MetaFields.Tags, TmdbClient.Tags(t)),
                (MetaFields.Networks, MetaFields.OfList(t.Items("networks").Names())),
                (MetaFields.Countries, TmdbClient.Countries(t)),
                (MetaFields.OriginalLanguage, t.Str("original_language")),
                (MetaFields.Languages, TmdbClient.Languages(t)),
                (MetaFields.Homepage, t.Str("homepage")),
                (MetaFields.Trailers, _client.Trailers(t))),
            $"{TmdbClient.SiteUrl}/tv/{tmdbId}",
            ScrapeJson.Raw(t, null, ("images", images)));
    }

    private string? ContentRating(JsonElement ratings)
    {
        foreach (var region in new[] { _client.Region, "US" })
        {
            var rating = ratings.Items("results").Where(r => r.Str("iso_3166_1") == region)
                .Select(r => r.Str("rating")).FirstOrDefault(r => r is not null);
            if (rating is not null)
                return rating;
        }

        return null;
    }

    /// <param name="over">No more episodes come, so the last one's date is the end.</param>
    private ScrapedSeason Season(string seriesId, int number, JsonElement s, JsonElement images, bool over)
    {
        var url = $"{TmdbClient.SiteUrl}/tv/{seriesId}/season/{number}";
        var date = ScrapeJson.ParseDate(s.Str("air_date"));
        var last = s.Items("episodes").LastOrDefault();
        var end = over || last.Str("episode_type") == "finale" ? ScrapeJson.ParseDate(last.Str("air_date")) : null;
        var seasonId = s.Str("id") ?? $"{seriesId}-{number}";
        var season = new ScrapedMetadata(seasonId, s.Str("name") ?? $"Season {number}", null, s.Str("overview"),
            date?.Year, date, null, s.Dbl("vote_average") is > 0 and var rating ? rating : null,
            People: _client.People(s, TmdbClient.CastIds(s).ToHashSet()),
            ProviderIds: TmdbClient.Ids(seasonId, s),
            Images: _client.Images(s, images),
            Extra: ScrapeJson.Extra(
                (MetaFields.SeasonNumber, MetaFields.OfNumber(number)),
                (MetaFields.End, end <= DateOnly.FromDateTime(DateTime.Today) ? MetaFields.OfDate(end) : null),
                (MetaFields.Trailers, _client.Trailers(s))),
            Url: url,
            Raw: ScrapeJson.Raw(s, "episodes", ("images", images)));

        var episodes = new List<ScrapedEpisode>();
        foreach (var e in s.Items("episodes"))
        {
            if (e.Int("episode_number") is not { } epNumber)
                continue;
            var epSeason = e.Int("season_number") ?? number;
            var epDate = ScrapeJson.ParseDate(e.Str("air_date"));
            var epId = e.Str("id") ?? $"{seriesId}-{number}-{epNumber}";
            episodes.Add(new ScrapedEpisode(epSeason, epNumber,
                new ScrapedMetadata(epId, e.Str("name") ?? $"Episode {epNumber}", null, e.Str("overview"), epDate?.Year,
                    epDate, null, TmdbClient.Rating(e),
                    People: _client.EpisodePeople(e, s),
                    ProviderIds: new Dictionary<string, string> { ["Tmdb"] = epId },
                    Images: _client.ImageUrl(e.Str("still_path")) is { } still ? [new ScrapedImage(ImageType.Thumb, still)] : [],
                    Extra: ScrapeJson.Extra(
                        (MetaFields.SeasonNumber, MetaFields.OfNumber(epSeason)),
                        (MetaFields.EpisodeNumber, MetaFields.OfNumber(epNumber)),
                        (MetaFields.Runtime, TmdbClient.Positive(e.Dbl("runtime"))),
                        (MetaFields.Votes, TmdbClient.Positive(e.Dbl("vote_count")))),
                    Url: $"{url}/episode/{epNumber}",
                    Raw: ScrapeJson.Raw(e))));
        }

        return new ScrapedSeason(number, season, episodes);
    }
}
