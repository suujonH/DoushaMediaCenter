using System.Globalization;
using System.Net.Http.Headers;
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
}

/// <summary>Shared TMDb v3 HTTP access. Settings are read on every call.</summary>
public sealed class TmdbClient(HttpClient http, Func<ScrapeSettings> settings)
{
    public const string DefaultApiUrl = "https://api.themoviedb.org/3";
    public const string DefaultImageUrl = "https://image.tmdb.org/t/p/original";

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

    public async Task<JsonElement> GetAsync(string path, IEnumerable<(string Key, string? Value)> query, CancellationToken ct)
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
        var m = Regex.Match(id ?? "", @"/(?:movie|tv)/(\d+)");
        if (!m.Success)
            m = Regex.Match(id ?? "", @"\d+");
        if (!m.Success)
            throw new InvalidOperationException($"无法识别的 TMDb ID：{id}");
        return m.Groups[m.Groups.Count - 1].Value;
    }

    public static IReadOnlyList<PersonInfo> People(JsonElement credits)
    {
        var people = new List<PersonInfo>();
        foreach (var c in credits.Items("cast").OrderBy(c => c.Int("order") ?? int.MaxValue).Take(20))
        {
            var n = c.Str("name");
            if (n is not null)
                people.Add(new PersonInfo(n, c.Str("character"), "Actor"));
        }

        foreach (var c in credits.Items("crew"))
        {
            var n = c.Str("name");
            var job = c.Str("job");
            var type = job switch
            {
                "Director" => "Director",
                "Writer" or "Screenplay" => "Writer",
                _ => null,
            };
            if (n is null || type is null || people.Any(p => p.Name == n && p.Type == type))
                continue;
            people.Add(new PersonInfo(n, job, type));
        }

        return people;
    }

    public IReadOnlyList<ScrapedImage> Images(JsonElement item)
    {
        var list = new List<ScrapedImage>();
        void Add(ImageType type, string? path)
        {
            var url = ImageUrl(path);
            if (url is not null && !list.Any(i => i.Type == type && i.Url == url))
                list.Add(new ScrapedImage(type, url));
        }

        Add(ImageType.Primary, item.Str("poster_path"));
        Add(ImageType.Backdrop, item.Str("backdrop_path"));
        var images = item.Obj("images");
        foreach (var b in images.Items("backdrops").Take(4))
        {
            if (list.Count(i => i.Type == ImageType.Backdrop) >= 4)
                break;
            Add(ImageType.Backdrop, b.Str("file_path"));
        }

        var logos = images.Items("logos").ToList();
        var logoPath = logos.Where(l => l.Str("iso_639_1") == Language2).Select(l => l.Str("file_path")).FirstOrDefault()
                       ?? logos.Where(l => l.Str("iso_639_1") == "en").Select(l => l.Str("file_path")).FirstOrDefault()
                       ?? logos.Select(l => l.Str("file_path")).FirstOrDefault();
        Add(ImageType.Logo, logoPath);
        return list;
    }

    public string ImageLanguages => $"{Language2},en,null";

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
                _client.ImageUrl(r.Str("poster_path")), r.Str("original_title"), r.Str("overview")));
        }

        return list;
    }

    public async Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        var tmdbId = TmdbClient.ParseId(id);
        var m = await _client.GetAsync($"/movie/{tmdbId}",
        [
            ("language", _client.Language),
            ("append_to_response", "credits,release_dates,images"),
            ("include_image_language", _client.ImageLanguages),
        ], cancellationToken).ConfigureAwait(false);

        var date = ScrapeJson.ParseDate(m.Str("release_date"));
        var ids = new Dictionary<string, string> { ["Tmdb"] = m.Str("id") ?? tmdbId };
        if (m.Str("imdb_id") is { } imdb)
            ids["Imdb"] = imdb;

        return new ScrapedMetadata(
            ids["Tmdb"],
            m.Str("title") ?? m.Str("original_title") ?? tmdbId,
            m.Str("original_title"),
            m.Str("overview"),
            date?.Year,
            date,
            Certification(m.Obj("release_dates")),
            TmdbClient.Rating(m),
            m.Items("genres").Select(g => g.Str("name")).OfType<string>().ToList(),
            m.Items("production_companies").Select(g => g.Str("name")).OfType<string>().ToList(),
            TmdbClient.People(m.Obj("credits")),
            ids,
            _client.Images(m));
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
                _client.ImageUrl(r.Str("poster_path")), r.Str("original_name"), r.Str("overview")));
        }

        return list;
    }

    public async Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        var tmdbId = TmdbClient.ParseId(id);
        var t = await _client.GetAsync($"/tv/{tmdbId}",
        [
            ("language", _client.Language),
            ("append_to_response", "credits,content_ratings,images,external_ids"),
            ("include_image_language", _client.ImageLanguages),
        ], cancellationToken).ConfigureAwait(false);

        var seasons = new List<ScrapedSeason>();
        foreach (var s in t.Items("seasons"))
        {
            var number = s.Int("season_number");
            if (number is null || (number == 0 && (s.Int("episode_count") ?? 0) == 0))
                continue;
            seasons.Add(await GetSeasonAsync(tmdbId, number.Value, cancellationToken).ConfigureAwait(false));
        }

        var date = ScrapeJson.ParseDate(t.Str("first_air_date"));
        var ext = t.Obj("external_ids");
        var ids = new Dictionary<string, string> { ["Tmdb"] = t.Str("id") ?? tmdbId };
        if (ext.Str("imdb_id") is { } imdb)
            ids["Imdb"] = imdb;
        if (ext.Str("tvdb_id") is { } tvdb)
            ids["Tvdb"] = tvdb;

        var studios = t.Items("networks").Concat(t.Items("production_companies"))
            .Select(g => g.Str("name")).OfType<string>().Distinct().ToList();

        return new ScrapedMetadata(
            ids["Tmdb"],
            t.Str("name") ?? t.Str("original_name") ?? tmdbId,
            t.Str("original_name"),
            t.Str("overview"),
            date?.Year,
            date,
            ContentRating(t.Obj("content_ratings")),
            TmdbClient.Rating(t),
            t.Items("genres").Select(g => g.Str("name")).OfType<string>().ToList(),
            studios,
            TmdbClient.People(t.Obj("credits")),
            ids,
            _client.Images(t),
            seasons);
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

    private async Task<ScrapedSeason> GetSeasonAsync(string seriesId, int number, CancellationToken ct)
    {
        var s = await _client.GetAsync($"/tv/{seriesId}/season/{number}", [("language", _client.Language)], ct)
            .ConfigureAwait(false);

        var date = ScrapeJson.ParseDate(s.Str("air_date"));
        var images = new List<ScrapedImage>();
        if (_client.ImageUrl(s.Str("poster_path")) is { } poster)
            images.Add(new ScrapedImage(ImageType.Primary, poster));
        var seasonId = s.Str("id") ?? $"{seriesId}-{number}";
        var season = new ScrapedMetadata(seasonId, s.Str("name") ?? $"Season {number}", null, s.Str("overview"),
            date?.Year, date, null, null, null, null, null, new Dictionary<string, string> { ["Tmdb"] = seasonId }, images);

        var episodes = new List<ScrapedEpisode>();
        foreach (var e in s.Items("episodes"))
        {
            var epNumber = e.Int("episode_number");
            if (epNumber is null)
                continue;
            var epDate = ScrapeJson.ParseDate(e.Str("air_date"));
            var epId = e.Str("id") ?? $"{seriesId}-{number}-{epNumber}";
            var epImages = new List<ScrapedImage>();
            if (_client.ImageUrl(e.Str("still_path")) is { } still)
                epImages.Add(new ScrapedImage(ImageType.Thumb, still));
            episodes.Add(new ScrapedEpisode(e.Int("season_number") ?? number, epNumber.Value,
                new ScrapedMetadata(epId, e.Str("name") ?? $"Episode {epNumber}", null, e.Str("overview"), epDate?.Year,
                    epDate, null, TmdbClient.Rating(e), null, null, null,
                    new Dictionary<string, string> { ["Tmdb"] = epId }, epImages)));
        }

        return new ScrapedSeason(number, season, episodes);
    }
}
