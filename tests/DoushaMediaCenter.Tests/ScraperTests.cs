using System.Net;
using System.Text;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

public sealed class ScraperTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Fixture)> map) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request);
            var (status, fixture) = map(request);
            var json = fixture.StartsWith('{') ? fixture : File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static (HttpClient Http, FakeHandler Handler) Fake(Func<HttpRequestMessage, string> fixture,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var h = new FakeHandler(r => (status, fixture(r)));
        return (new HttpClient(h), h);
    }

    private static string Path_(HttpRequestMessage r) => r.RequestUri!.AbsolutePath;

    private static string TmdbFixture(HttpRequestMessage r) => Path_(r) switch
    {
        "/3/search/movie" => r.RequestUri!.Query.Contains("year=") ? "tmdb/search_movie_empty.json" : "tmdb/search_movie.json",
        "/3/movie/603" => "tmdb/movie_603.json",
        "/3/search/tv" => "tmdb/search_tv.json",
        "/3/tv/1396" => "tmdb/tv_1396.json",
        "/3/tv/1396/season/1" => "tmdb/tv_1396_season_1.json",
        "/3/tv/1396/season/2" => "tmdb/tv_1396_season_2.json",
        "/3/movie/603/images" => MovieImages,
        var path when path.EndsWith("/images") => """{"id":1,"posters":[]}""",
        _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
    };

    private const string MovieImages = """
        {"id":603,
        "posters":[
        {"file_path":"/p_fr.jpg","iso_639_1":"fr","width":1000,"height":1500},
        {"file_path":"/p_en.jpg","iso_639_1":"en","width":1000,"height":1500},
        {"file_path":"/p_none.jpg","iso_639_1":null,"width":1000,"height":1500},
        {"file_path":"/p_zh.jpg","iso_639_1":"zh","width":1000,"height":1500},
        {"file_path":"/f89U3ADr1oiB1s9GkdPOEpXUk5H.jpg","iso_639_1":"en","width":2000,"height":3000}],
        "backdrops":[
        {"file_path":"/fNG7i7RqMErkcqhohV2a6cV1Ehy.jpg","iso_639_1":null},
        {"file_path":"/b2.jpg","iso_639_1":null},{"file_path":"/b3.jpg","iso_639_1":null},
        {"file_path":"/b4.jpg","iso_639_1":null},{"file_path":"/b5.jpg","iso_639_1":null}],
        "logos":[{"file_path":"/logo_en.png","iso_639_1":"en"},{"file_path":"/logo_zh.png","iso_639_1":"zh"}]}
        """;

    private static ScrapeSettings Tmdb(string key = "abc123", string lang = "zh-CN") =>
        new() { TmdbApiKey = key, Language = lang };

    [Fact]
    public async Task TmdbMovieSearchMapsResultsAndRetriesWithoutYear()
    {
        var (http, h) = Fake(TmdbFixture);
        var p = new TmdbMovieProvider(http, () => Tmdb());
        var results = await p.SearchAsync("The Matrix", 1999);

        Assert.Equal(2, h.Requests.Count);
        Assert.Contains("year=1999", h.Requests[0].RequestUri!.Query);
        Assert.DoesNotContain("year=", h.Requests[1].RequestUri!.Query);
        Assert.Contains("language=zh-CN", h.Requests[0].RequestUri!.Query);
        Assert.Equal(2, results.Count);
        Assert.Equal("603", results[0].Id);
        Assert.Equal("黑客帝国", results[0].Title);
        Assert.Equal("The Matrix", results[0].OriginalTitle);
        Assert.Equal(1999, results[0].Year);
        Assert.Equal("https://image.tmdb.org/t/p/original/f89U3ADr1oiB1s9GkdPOEpXUk5H.jpg", results[0].PosterUrl);
        Assert.Null(results[1].Year);
        Assert.Null(results[1].PosterUrl);
        Assert.Equal("TmdbMovie", p.Key);
        Assert.Equal(ScrapeKind.Movie, p.Kind);
    }

    [Fact]
    public async Task TmdbMovieDetailsMapping()
    {
        var (http, h) = Fake(TmdbFixture);
        var p = new TmdbMovieProvider(http, () => Tmdb());
        var m = await p.GetByIdAsync("603");

        Assert.Equal(2, h.Requests.Count);
        Assert.Contains("append_to_response=credits%2Crelease_dates%2Cexternal_ids%2C", h.Requests[0].RequestUri!.Query);
        // Pictures of all languages come only without one.
        Assert.Equal("/3/movie/603/images", Path_(h.Requests[1]));
        Assert.DoesNotContain("language", h.Requests[1].RequestUri!.Query);
        Assert.Equal("黑客帝国", m.Title);
        Assert.Equal("The Matrix", m.OriginalTitle);
        Assert.Equal(1999, m.Year);
        Assert.Equal(new DateOnly(1999, 3, 30), m.PremiereDate);
        Assert.Equal(8.2, m.CommunityRating);
        // CN has no certification, so the US one is used
        Assert.Equal("R", m.OfficialRating);
        Assert.Equal(["动作", "科幻"], m.GenreList);
        Assert.Contains("Warner Bros. Pictures", m.StudioList);
        Assert.Equal("603", m.ProviderIdMap["Tmdb"]);
        Assert.Equal("tt0133093", m.ProviderIdMap["Imdb"]);

        Assert.Contains(new PersonInfo("Keanu Reeves", "Thomas A. Anderson / Neo", "Actor"), m.PeopleList);
        Assert.Equal(2, m.PeopleList.Count(x => x.Type == "Director"));
        Assert.Single(m.PeopleList, x => x.Type == "Writer");
        Assert.Contains(new PersonInfo("Joel Silver", "Producer", "Producer"), m.PeopleList);

        const string b = "https://image.tmdb.org/t/p/original";
        var posters = m.ImageList.Where(i => i.Type == ImageType.Primary).ToList();
        Assert.Equal(new ScrapedImage(ImageType.Primary, $"{b}/f89U3ADr1oiB1s9GkdPOEpXUk5H.jpg", 2000, 3000, "en"), posters[0]);
        Assert.Equal(["zh", null, "en", "fr"], posters.Skip(1).Select(i => i.Language));
        var backdrops = m.ImageList.Where(i => i.Type == ImageType.Backdrop).ToList();
        Assert.Equal(5, backdrops.Count);
        Assert.Equal($"{b}/fNG7i7RqMErkcqhohV2a6cV1Ehy.jpg", backdrops[0].Url);
        Assert.Equal([$"{b}/logo_zh.png", $"{b}/logo_en.png"], m.ImageList.Where(i => i.Type == ImageType.Logo).Select(i => i.Url));
    }

    private static string Field(ScrapedMetadata m, string key) => MetaFields.Values(m).GetValueOrDefault(key) ?? "";

    private static IReadOnlyList<string> ListOf(ScrapedMetadata m, string key) => MetaFields.ToList(Field(m, key));

    [Fact]
    public async Task TmdbMovieFillsEveryField()
    {
        var cast = string.Join(',', Enumerable.Range(0, 30).Select(i => $$"""{"id":{{100 + i}},"name":"演员{{i}}","character":"角色{{i}}","order":{{i}},"profile_path":"/a{{i}}.jpg"}"""));
        var json = """
            {"id":1,"imdb_id":"tt1","title":"片","original_title":"Film","original_language":"ja","tagline":"一句话","status":"Released",
            "runtime":136,"budget":63000000,"revenue":0,"homepage":"https://film.test","popularity":80.1234,"vote_average":7,"vote_count":25000,"release_date":"1999-03-30",
            "belongs_to_collection":{"id":9,"name":"片系列"},"production_countries":[{"iso_3166_1":"JP","name":"Japan"}],
            "spoken_languages":[{"english_name":"Japanese","name":"日本語"},{"english_name":"Sign","name":""}],
            "external_ids":{"imdb_id":"tt1","wikidata_id":"Q1","facebook_id":"","twitter_id":null},
            "keywords":{"keywords":[{"id":1,"name":"dream"},{"id":2,"name":"future"}]},
            "alternative_titles":{"titles":[{"iso_3166_1":"US","title":"The Film"},{"iso_3166_1":"CN","title":"影片"}]},
            "videos":{"results":[
            {"type":"Featurette","site":"YouTube","key":"f"},{"type":"Teaser","site":"YouTube","key":"t"},
            {"type":"Trailer","site":"Vimeo","key":"v","iso_639_1":"en"},{"type":"Trailer","site":"YouTube","key":"y","iso_639_1":"zh"}]},
            "credits":{"cast":[CAST],"crew":[
            {"id":7,"name":"W","job":"Story","department":"Writing"},{"id":7,"name":"W","job":"Screenplay","department":"Writing"},
            {"id":8,"name":"P","job":"Executive Producer"},{"id":7,"name":"W","job":"Director"},{"id":9,"name":"E","job":"Editor"}]}}
            """.Replace("CAST", cast);
        var (http, _) = Fake(r => Path_(r) == "/3/movie/1" ? json : """{"id":1,"posters":[{"file_path":"/p.jpg","iso_639_1":"xx"}]}""");
        var m = await new TmdbMovieProvider(http, () => Tmdb()).GetByIdAsync("1");

        Assert.Equal("一句话", Field(m, MetaFields.Tagline));
        Assert.Equal("Released", Field(m, MetaFields.Status));
        Assert.Equal("136", Field(m, MetaFields.Runtime));
        Assert.Equal("25000", Field(m, MetaFields.Votes));
        Assert.Equal("80.123", Field(m, MetaFields.Popularity));
        Assert.Equal("63000000", Field(m, MetaFields.Budget));
        Assert.Equal("", Field(m, MetaFields.Revenue));
        Assert.Equal("片系列", Field(m, MetaFields.Collection));
        Assert.Equal("ja", Field(m, MetaFields.OriginalLanguage));
        Assert.Equal("https://film.test", Field(m, MetaFields.Homepage));
        Assert.Equal(["影片", "The Film"], ListOf(m, MetaFields.AlternativeTitles));
        Assert.Equal(["dream", "future"], ListOf(m, MetaFields.Tags));
        Assert.Equal(["Japan"], ListOf(m, MetaFields.Countries));
        Assert.Equal(["日本語", "Sign"], ListOf(m, MetaFields.Languages));
        Assert.Equal(["https://www.youtube.com/watch?v=y", "https://vimeo.com/v", "https://www.youtube.com/watch?v=t"], ListOf(m, MetaFields.Trailers));
        Assert.Equal(new Dictionary<string, string> { ["Tmdb"] = "1", ["Imdb"] = "tt1", ["Wikidata"] = "Q1" }, m.ProviderIdMap);

        Assert.Equal(30, m.PeopleList.Count(p => p.Type == "Actor"));
        Assert.Equal("https://image.tmdb.org/t/p/original/a29.jpg", m.PeopleList[29].ImageUrl);
        Assert.Equal("129", m.PeopleList[29].Ids!["Tmdb"]);
        Assert.Equal([("W", "Director", "Director"), ("W", "Story / Screenplay", "Writer"), ("P", "Executive Producer", "Producer")],
            m.PeopleList.Skip(30).Select(p => (p.Name, p.Role!, p.Type)));

        Assert.Null(m.ImageList.Single().Language);
        Assert.Equal("https://www.themoviedb.org/movie/1", m.Url);
        using var raw = System.Text.Json.JsonDocument.Parse(m.Raw!);
        Assert.Equal("Featurette", raw.RootElement.GetProperty("videos").GetProperty("results")[0].GetProperty("type").GetString());
        Assert.Equal("/p.jpg", raw.RootElement.GetProperty("images").GetProperty("posters")[0].GetProperty("file_path").GetString());
        Assert.Contains("一句话", m.Raw);
    }

    [Fact]
    public async Task TmdbSeriesSeasonsAndEpisodesHaveTheirOwnData()
    {
        const string series = """
            {"id":5,"name":"剧","original_language":"en","first_air_date":"2008-01-20","last_air_date":"2009-05-31","status":"Ended","episode_run_time":[45],"tagline":"T",
            "networks":[{"name":"AMC"}],"origin_country":["US"],"created_by":[{"id":1,"name":"主创","profile_path":"/c.jpg"}],
            "seasons":[{"season_number":1,"episode_count":1}],"keywords":{"results":[{"name":"drug"}]},
            "credits":{"cast":[]},
            "aggregate_credits":{"cast":[
            {"id":20,"name":"客串","order":1,"roles":[{"character":"路人","episode_count":1}]},
            {"id":10,"name":"主演","order":0,"roles":[{"character":"乙","episode_count":1},{"character":"甲","episode_count":9}]}],
            "crew":[{"id":30,"name":"导演","jobs":[{"job":"Director","episode_count":2},{"job":"Co-Producer","episode_count":1}]}]}}
            """;
        const string season = """
            {"id":51,"season_number":1,"name":"第 1 季","air_date":"2008-01-20","poster_path":"/s1.jpg","vote_average":8.5,
            "external_ids":{"tvdb_id":30272,"wikidata_id":"Q5"},
            "credits":{"cast":[{"id":10,"name":"主演","character":"甲","order":0}]},
            "episodes":[{"id":511,"season_number":1,"episode_number":1,"name":"试播集","air_date":"2008-01-20","runtime":58,"still_path":"/e.jpg",
            "vote_average":8.1,"vote_count":300,"production_code":"CODE-1",
            "crew":[{"id":30,"name":"导演","job":"Director"}],"guest_stars":[{"id":20,"name":"客串","character":"路人","order":500}]}]}
            """;
        var (http, h) = Fake(r => Path_(r) switch
        {
            "/3/tv/5" => series,
            "/3/tv/5/season/1" => season,
            "/3/tv/5/season/1/images" => """{"posters":[{"file_path":"/s1_de.jpg","iso_639_1":"de"},{"file_path":"/s1.jpg","iso_639_1":"zh","width":10,"height":15}]}""",
            _ => """{"id":5}""",
        });
        var m = await new TmdbSeriesProvider(http, () => Tmdb()).GetByIdAsync("5");
        Assert.Equal(4, h.Requests.Count);

        Assert.Equal("2009-05-31", Field(m, MetaFields.End));
        Assert.Equal("45", Field(m, MetaFields.Runtime));
        Assert.Equal(["AMC"], ListOf(m, MetaFields.Networks));
        Assert.Equal(["US"], ListOf(m, MetaFields.Countries));
        Assert.Equal(["drug"], ListOf(m, MetaFields.Tags));
        Assert.Equal([("主创", "Creator", "Creator"), ("主演", "甲 / 乙", "Actor"), ("客串", "路人", "GuestStar"), ("导演", "Director", "Director"), ("导演", "Co-Producer", "Producer")],
            m.PeopleList.Select(p => (p.Name, p.Role!, p.Type)));
        Assert.DoesNotContain("CODE-1", m.Raw);

        var s = m.Seasons!.Single();
        Assert.Equal("1", Field(s.Metadata, MetaFields.SeasonNumber));
        Assert.Equal("2008-01-20", Field(s.Metadata, MetaFields.End));
        Assert.Equal(8.5, s.Metadata.CommunityRating);
        Assert.Equal("30272", s.Metadata.ProviderIdMap["Tvdb"]);
        Assert.Equal(["zh", "de"], s.Metadata.ImageList.Select(i => i.Language));
        Assert.Equal("https://www.themoviedb.org/tv/5/season/1", s.Metadata.Url);
        Assert.Contains("\"wikidata_id\"", s.Metadata.Raw);
        Assert.DoesNotContain("CODE-1", s.Metadata.Raw);

        var e = s.Episodes.Single().Metadata;
        Assert.Equal(("1", "1", "58", "300"), (Field(e, MetaFields.SeasonNumber), Field(e, MetaFields.EpisodeNumber), Field(e, MetaFields.Runtime), Field(e, MetaFields.Votes)));
        Assert.Equal([("主演", "Actor"), ("客串", "GuestStar"), ("导演", "Director")], e.PeopleList.Select(p => (p.Name, p.Type)));
        Assert.Equal("https://www.themoviedb.org/tv/5/season/1/episode/1", e.Url);
        Assert.Contains("CODE-1", e.Raw);
    }

    [Fact]
    public async Task TmdbPerson()
    {
        const string json = """
            {"id":6384,"name":"基努·里维斯","biography":"生平。","birthday":"1964-09-02","deathday":null,"place_of_birth":"Beirut","gender":2,
            "also_known_as":["Keanu Reeves","キアヌ"],"profile_path":"/k.jpg","homepage":null,"known_for_department":"Acting","imdb_id":"nm0000206",
            "external_ids":{"wikidata_id":"Q43416"},"images":{"profiles":[{"file_path":"/k2.jpg"}]}}
            """;
        var (http, h) = Fake(_ => json);
        var p = (await new TmdbPersonProvider(new TmdbClient(http, () => Tmdb())).GetPersonAsync("6384"))!;
        Assert.Equal("/3/person/6384", Path_(h.Requests.Single()));
        Assert.Equal(("Tmdb", "6384", "基努·里维斯", "https://www.themoviedb.org/person/6384"), (p.Provider, p.ProviderId, p.Name, p.Url));
        Assert.Equal(["Aliases", "Biography", "BirthPlace", "Birthday", "Gender", "ImageUrl", "Profession", "ProviderIds"], p.Values.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("1964-09-02", p.Values["Birthday"]);
        Assert.Equal("Male", p.Values["Gender"]);
        Assert.Equal("https://image.tmdb.org/t/p/original/k.jpg", p.Values["ImageUrl"]);
        Assert.Equal(["Keanu Reeves", "キアヌ"], MetaFields.ToList(p.Values["Aliases"]));
        Assert.Equal("nm0000206", MetaFields.ToIds(p.Values["ProviderIds"])["Imdb"]);
        Assert.Contains("/k2.jpg", p.Raw);

        var (gone, _) = Fake(_ => """{"status_code":34,"status_message":"not found"}""", HttpStatusCode.NotFound);
        Assert.Null(await new TmdbPersonProvider(new TmdbClient(gone, () => Tmdb())).GetPersonAsync("1"));
    }

    [Fact]
    public async Task TmdbMovieOfficialRatingPrefersRegion()
    {
        // en-US language: region US
        var (http, _) = Fake(TmdbFixture);
        var m = await new TmdbMovieProvider(http, () => Tmdb(lang: "en-US")).GetByIdAsync("603");
        Assert.Equal("R", m.OfficialRating);
        Assert.Equal("https://image.tmdb.org/t/p/original/logo_en.png", m.ImageList.First(i => i.Type == ImageType.Logo).Url);
    }

    [Fact]
    public async Task TmdbAuthApiKeyVersusBearer()
    {
        var (http, h) = Fake(TmdbFixture);
        await new TmdbMovieProvider(http, () => Tmdb("plainkey")).GetByIdAsync("603");
        Assert.Null(h.Requests[0].Headers.Authorization);
        Assert.Contains("api_key=plainkey", h.Requests[0].RequestUri!.Query);

        var (http2, h2) = Fake(TmdbFixture);
        await new TmdbMovieProvider(http2, () => Tmdb("eyJhbGciOi.token")).GetByIdAsync("603");
        Assert.Equal("Bearer", h2.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("eyJhbGciOi.token", h2.Requests[0].Headers.Authorization!.Parameter);
        Assert.DoesNotContain("api_key", h2.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task TmdbCustomApiAndImageUrls()
    {
        var (http, h) = Fake(r => r.RequestUri!.AbsolutePath.Contains("search") ? "tmdb/search_movie.json" : "tmdb/movie_603.json");
        var s = Tmdb();
        s.TmdbApiUrl = "https://proxy.example/tmdb/3/";
        s.TmdbImageUrl = "https://img.example/t/";
        var results = await new TmdbMovieProvider(http, () => s).SearchAsync("matrix", null);
        Assert.StartsWith("https://proxy.example/tmdb/3/search/movie?", h.Requests[0].RequestUri!.ToString());
        Assert.StartsWith("https://img.example/t/f89", results[0].PosterUrl);
    }

    [Fact]
    public async Task TmdbSeriesSearchAndDetails()
    {
        var (http, h) = Fake(TmdbFixture);
        var p = new TmdbSeriesProvider(http, () => Tmdb());
        Assert.Equal("TmdbSeries", p.Key);
        Assert.Equal(ScrapeKind.Series, p.Kind);

        var results = await p.SearchAsync("breaking bad", 2008);
        Assert.Contains("first_air_date_year=2008", h.Requests[0].RequestUri!.Query);
        Assert.Equal("绝命毒师", results[0].Title);
        Assert.Equal("Breaking Bad", results[0].OriginalTitle);
        Assert.Equal(2008, results[0].Year);

        var m = await p.GetByIdAsync("1396");
        Assert.Equal("绝命毒师", m.Title);
        Assert.Equal("TV-MA", m.OfficialRating);
        Assert.Equal(["AMC", "Sony Pictures Television Studios"], m.StudioList);
        Assert.Equal("tt0903747", m.ProviderIdMap["Imdb"]);
        Assert.Equal("81189", m.ProviderIdMap["Tvdb"]);
        Assert.Equal("1396", m.ProviderIdMap["Tmdb"]);

        // special season 0 has no episodes and is skipped
        var seasons = m.Seasons!;
        Assert.Equal([1, 2], seasons.Select(s => s.Number));
        Assert.Equal("第 1 季", seasons[0].Metadata.Title);
        Assert.Equal("3572", seasons[0].Metadata.ProviderIdMap["Tmdb"]);
        Assert.Equal(new DateOnly(2008, 1, 20), seasons[0].Metadata.PremiereDate);
        Assert.Equal("https://image.tmdb.org/t/p/original/s1.jpg", seasons[0].Metadata.ImageList.Single().Url);

        var ep = seasons[0].Episodes;
        Assert.Equal(2, ep.Count);
        Assert.Equal(1, ep[0].Season);
        Assert.Equal(1, ep[0].Number);
        Assert.Equal("试播集", ep[0].Metadata.Title);
        Assert.Equal(8.1, ep[0].Metadata.CommunityRating);
        Assert.Equal(ImageType.Thumb, ep[0].Metadata.ImageList.Single().Type);
        Assert.Equal("62085", ep[0].Metadata.ProviderIdMap["Tmdb"]);
        Assert.Null(ep[1].Metadata.CommunityRating);
        Assert.Empty(ep[1].Metadata.ImageList);
        Assert.Equal(2, seasons[1].Episodes.Count);
        Assert.Equal(2, seasons[1].Episodes[1].Season);
    }

    [Theory]
    [InlineData("1396")]
    [InlineData("https://www.themoviedb.org/tv/1396-breaking-bad")]
    [InlineData("https://www.themoviedb.org/tv/1396-breaking-bad/season/2")]
    public async Task TmdbSeriesAcceptsUrls(string id)
    {
        var (http, h) = Fake(TmdbFixture);
        await new TmdbSeriesProvider(http, () => Tmdb()).GetByIdAsync(id);
        Assert.Equal("/3/tv/1396", Path_(h.Requests[0]));
    }

    [Fact]
    public async Task TmdbMovieAcceptsUrl()
    {
        var (http, h) = Fake(TmdbFixture);
        await new TmdbMovieProvider(http, () => Tmdb()).GetByIdAsync("https://www.themoviedb.org/movie/603");
        Assert.Equal("/3/movie/603", Path_(h.Requests[0]));
    }

    [Fact]
    public async Task TmdbMissingKeyThrows()
    {
        var (http, h) = Fake(TmdbFixture);
        var p = new TmdbMovieProvider(http, () => Tmdb(key: ""));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => p.SearchAsync("x", null));
        Assert.Equal("未设置 TMDb API Key（设置 › 刮削）", ex.Message);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task TmdbHttpErrorIncludesStatusMessage()
    {
        var (http, _) = Fake(_ => "tmdb/error_401.json", HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TmdbMovieProvider(http, () => Tmdb()).GetByIdAsync("603"));
        Assert.Contains("Invalid API key", ex.Message);
        Assert.Contains("401", ex.Message);
    }

    // ---- MetaTube ----

    private static string MetaFixture(HttpRequestMessage r) => Path_(r) switch
    {
        "/base/v1/providers" => "metatube/providers.json",
        "/base/v1/movies/search" => "metatube/search.json",
        "/base/v1/movies/FANZA/ssis00001" => "metatube/info.json",
        "/base/v1/movies/JavBus/MISSING" => "metatube/error.json",
        "/base/v1/movies/FANZA/full" => FullWork,
        "/base/v1/actors/search" when r.RequestUri!.Query.Contains(Uri.EscapeDataString("女优")) => ActorSearch,
        "/base/v1/actors/search" => "metatube/error.json",
        "/base/v1/actors/AV-LEAGUE/77" => """
            {"data":{"id":"77","name":"女优","provider":"AV-LEAGUE","homepage":"https://av.test/77","summary":"","nationality":"東京","height":160,
            "aliases":["别名"],"images":["https://pic.test/g.jpg","https://pic.test/77.jpg"],"birthday":"1995-01-02T00:00:00Z","debut_date":"0001-01-01T00:00:00Z"}}
            """,
        _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
    };

    private const string FullWork = """
        {"data":{"id":"full","number":"ABC-123","title":"作品","provider":"FANZA","homepage":"https://site.test/full","summary":"",
        "director":"","actors":["女优(别名)","无名"],"genres":["剧情"],"maker":"片商","label":"厂牌","series":"系列","runtime":120,"score":0,
        "thumb_url":"https://pic.test/s.jpg","big_thumb_url":"https://pic.test/b.jpg?a=1&b=2","cover_url":"https://pic.test/c.jpg","big_cover_url":"",
        "preview_video_url":"https://pic.test/v.mp4","preview_video_hls_url":"https://pic.test/v.m3u8",
        "preview_images":["https://pic.test/1.jpg","https://pic.test/2.jpg"],"release_date":"2021-03-05T00:00:00Z"}}
        """;

    private const string ActorSearch = """
        {"data":[
        {"id":"70","name":"女优子","provider":"AV-LEAGUE","homepage":"h","images":["https://pic.test/70.jpg"]},
        {"id":"77","name":"女优","provider":"AV-LEAGUE","homepage":"h","images":["https://pic.test/77.jpg"]},
        {"id":"女优","name":"女优","provider":"Gfriends","homepage":"h","images":["https://pic.test/g.jpg"]}]}
        """;

    [Fact]
    public async Task MetaTubeFillsEveryField()
    {
        var (http, h) = Fake(MetaFixture);
        var client = new MetaTubeClient(http, () => Meta());
        var m = await new MetaTubeProvider(client, "FANZA").GetByIdAsync("full");
        Assert.Equal("ABC-123", Field(m, MetaFields.Number));
        Assert.Equal("120", Field(m, MetaFields.Runtime));
        Assert.Equal("系列", Field(m, MetaFields.Collection));
        Assert.Equal(["片商"], m.StudioList);
        Assert.Equal(["厂牌"], ListOf(m, MetaFields.Labels));
        Assert.Equal(["https://pic.test/v.mp4", "https://pic.test/v.m3u8"], ListOf(m, MetaFields.Trailers));
        Assert.Equal("https://site.test/full", m.Url);
        Assert.Contains("\"preview_images\"", m.Raw);

        const string cover = "http://nas:8080/base/v1/images/backdrop/FANZA/full?url=https%3A%2F%2Fpic.test%2F";
        Assert.Equal([cover + "b.jpg%3Fa%3D1%26b%3D2"], m.ImageList.Where(i => i.Type == ImageType.Primary).Skip(1).Select(i => i.Url));
        Assert.Equal([cover + "1.jpg", cover + "2.jpg"], m.ImageList.Where(i => i.Type == ImageType.Backdrop).Skip(1).Select(i => i.Url));

        // Found by exact name only; an actor no site knows stays a name.
        Assert.Equal(("女优(别名)", "https://pic.test/g.jpg", "AV-LEAGUE:77"), (m.PeopleList[0].Name, m.PeopleList[0].ImageUrl, m.PeopleList[0].Ids!["MetaTube"]));
        Assert.Equal(new PersonInfo("无名", null, "Actor"), m.PeopleList[1]);

        var asked = h.Requests.Count;
        await new MetaTubeProvider(client, "FANZA").GetByIdAsync("full");
        Assert.Equal(asked + 1, h.Requests.Count);  // the actors are known by now
    }

    [Theory]
    [InlineData("AV-LEAGUE:77")]
    [InlineData("女优")]
    public async Task MetaTubePerson(string id)
    {
        var (http, _) = Fake(MetaFixture);
        var p = (await new MetaTubePersonProvider(new MetaTubeClient(http, () => Meta())).GetPersonAsync(id))!;
        Assert.Equal(("MetaTube", "AV-LEAGUE:77", "女优", "https://av.test/77"), (p.Provider, p.ProviderId, p.Name, p.Url));
        Assert.Equal(["Aliases", "BirthPlace", "Birthday", "ImageUrl", "ProviderIds"], p.Values.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("1995-01-02", p.Values["Birthday"]);
        Assert.Contains("\"height\":160", p.Raw);
        Assert.Null(await new MetaTubePersonProvider(new MetaTubeClient(http, () => Meta())).GetPersonAsync("无名"));
    }

    [Fact]
    public async Task MetaTubeSearchesAllSites()
    {
        var (http, h) = Fake(MetaFixture);
        var hits = await new MetaTubeClient(http, () => Meta()).SearchAllAsync("SSIS-001");
        Assert.Equal("?q=SSIS-001", h.Requests.Single().RequestUri!.Query);
        Assert.Equal([("MetaTube:FANZA", "ssis00001"), ("MetaTube:JavBus", "SSIS-001")], hits.Select(x => (x.Key, x.Result.Id)));
        Assert.Equal("http://nas:8080/base/v1/images/primary/JavBus/SSIS-001", hits[1].Result.PosterUrl);

        var (none, _) = Fake(_ => "metatube/error.json", HttpStatusCode.NotFound);
        Assert.Empty(await new MetaTubeClient(none, () => Meta()).SearchAllAsync("x"));
    }

    private static ScrapeSettings Meta(string? token = null) =>
        new() { MetaTubeUrl = "http://nas:8080/base/", MetaTubeToken = token };

    [Theory]
    [InlineData(null, "ABC-123 作品")]
    [InlineData("[{番号}] {标题} ({年份})", "[ABC-123] 作品 (2021)")]
    [InlineData("{标题} - {导演}", "作品")]  // no director
    [InlineData("{系列}/{制作公司}/{厂牌} {演员} {日期} {网站} {别的}", "系列/片商/厂牌 女优(别名) 无名 2021-03-05 FANZA {别的}")]
    [InlineData("{导演}", "full")]
    public async Task MetaTubeTitleFollowsTheTemplate(string? template, string expected)
    {
        var (http, _) = Fake(MetaFixture);
        var settings = Meta();
        settings.MetaTubeTitle = template;
        Assert.Equal(expected, (await new MetaTubeProvider(http, () => settings, "FANZA").GetByIdAsync("full")).Title);
    }

    [Theory]
    [InlineData("SSIS-001 Other", "SSIS-001 Other")]
    [InlineData("ssis-001Other", "SSIS-001 Other")]
    [InlineData("Other SSIS-001", "Other SSIS-001")]
    [InlineData("SSIS-001", "SSIS-001")]
    [InlineData(null, "SSIS-001")]
    public void ANumberIsNotSaidTwice(string? title, string expected) =>
        Assert.Equal(expected, TitleTemplate.Format("", new Dictionary<string, string?> { [TitleTemplate.NumberName] = "SSIS-001", [TitleTemplate.TitleName] = title }));

    [Fact]
    public void ResultsAreGroupedByNumberElseTitle()
    {
        SourceHit Hit(string id, string? number, string title, ScrapeKind kind = ScrapeKind.Movie) =>
            new("P" + id, "P", kind, new ScrapeSearchResult(id, $"{number} {title}".Trim(), null, null, title, Number: number), null);
        var groups = HitGroups.Of(
        [
            Hit("1", null, "Night"), Hit("2", "SKY-209", "甲"), Hit("3", "sky209", "乙"), Hit("4", null, "甲"), Hit("5", "071319_870", "丙"), Hit("6", "071319-870", "丁"),
            Hit("7", null, "ＮＩＧＨＴ"), Hit("8", null, "Night", ScrapeKind.Series), Hit("9", "SKY-210", "戊"),
        ]);
        Assert.Equal([("SKY-209", "2 3 4"), ("Night", "1 7")], groups.Select(g => (g.Name, string.Join(' ', g.Hits.Select(h => h.Result.Id)))));
    }

    [Fact]
    public async Task MetaTubeListsMovieProvidersSorted()
    {
        var (http, h) = Fake(MetaFixture);
        var names = await new MetaTubeClient(http, () => Meta()).ListMovieProvidersAsync();
        Assert.Equal(["DMM", "FANZA", "JavBus"], names);
        Assert.Equal("http://nas:8080/base/v1/providers", h.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task MetaTubeSearchMapping()
    {
        var (http, h) = Fake(MetaFixture);
        var p = new MetaTubeProvider(http, () => Meta("secret"), "FANZA");
        Assert.Equal("MetaTube:FANZA", p.Key);
        Assert.Equal("FANZA", p.Name);
        Assert.Equal(ScrapeKind.Movie, p.Kind);

        var results = await p.SearchAsync("SSIS-001", null);
        var q = h.Requests[0].RequestUri!.Query;
        Assert.Contains("q=SSIS-001", q);
        Assert.Contains("provider=FANZA", q);
        Assert.Contains("fallback=true", q);
        Assert.Equal("Bearer", h.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("secret", h.Requests[0].Headers.Authorization!.Parameter);

        Assert.Equal(2, results.Count);
        Assert.Equal("ssis00001", results[0].Id);
        Assert.Equal("SSIS-001 Sample title", results[0].Title);
        Assert.Equal("Sample title", results[0].OriginalTitle);
        Assert.Equal(2021, results[0].Year);
        Assert.Equal("http://nas:8080/base/v1/images/primary/FANZA/ssis00001", results[0].PosterUrl);
        // other provider via fallback: id encoded, number already in title, unknown date
        Assert.Equal("JavBus:SSIS-001", results[1].Id);
        Assert.Equal("SSIS-001 Other title", results[1].Title);
        Assert.Null(results[1].Year);
        Assert.Equal("http://nas:8080/base/v1/images/primary/JavBus/SSIS-001", results[1].PosterUrl);
    }

    [Fact]
    public async Task MetaTubeNoTokenMeansNoAuthHeader()
    {
        var (http, h) = Fake(MetaFixture);
        await new MetaTubeProvider(http, () => Meta(), "FANZA").SearchAsync("x", null);
        Assert.Null(h.Requests[0].Headers.Authorization);
    }

    [Theory]
    [InlineData("ssis00001")]
    [InlineData("FANZA:ssis00001")]
    public async Task MetaTubeInfoMapping(string id)
    {
        var (http, h) = Fake(MetaFixture);
        var m = await new MetaTubeProvider(http, () => Meta(), "FANZA").GetByIdAsync(id);

        Assert.Equal("/base/v1/movies/FANZA/ssis00001", Path_(h.Requests[0]));
        Assert.Equal("SSIS-001 Sample title", m.Title);
        Assert.Equal("Sample title", m.OriginalTitle);
        Assert.Equal("A summary.", m.Overview);
        Assert.Equal(2021, m.Year);
        Assert.Equal(new DateOnly(2021, 3, 5), m.PremiereDate);
        Assert.Equal(8.4, m.CommunityRating!.Value, 6);
        Assert.Equal(["Drama", "Idol"], m.GenreList);
        Assert.Equal(["S1"], m.StudioList);
        Assert.Equal(new PersonInfo("Actor One", null, "Actor"), m.PeopleList[0]);
        Assert.Equal(new PersonInfo("Some Director", null, "Director"), m.PeopleList[^1]);
        Assert.Empty(m.ProviderIdMap);
        Assert.Equal("http://nas:8080/base/v1/images/primary/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Primary).Url);
        Assert.Equal("http://nas:8080/base/v1/images/backdrop/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Backdrop).Url);
        Assert.Equal("http://nas:8080/base/v1/images/thumb/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Thumb).Url);
    }

    [Fact]
    public async Task MetaTubeTakesAddresses()
    {
        var (http, h) = Fake(MetaFixture);
        var p = new MetaTubeProvider(http, () => Meta(), "FANZA");
        await p.GetByIdAsync("https://video.dmm.co.jp/av/content/?id=ssis00001&i3_ref=x");
        await p.GetByIdAsync("https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=ssis00001/");
        Assert.Equal(2, h.Requests.Count(r => Path_(r) == "/base/v1/movies/FANZA/ssis00001"));
        Assert.DoesNotContain(h.Requests, r => Path_(r) == "/base/v1/movies/search");

        h.Requests.Clear();
        await p.GetByIdAsync("javbus.com/SSNI-776");
        Assert.Contains("q=" + Uri.EscapeDataString("https://www.javbus.com/SSNI-776") + "&", h.Requests[0].RequestUri!.OriginalString);
        Assert.Equal("/base/v1/movies/FANZA/ssis00001", Path_(h.Requests[1]));
    }

    [Fact]
    public async Task MetaTubeErrorUsesServerMessage()
    {
        var (http, _) = Fake(_ => "metatube/error.json", HttpStatusCode.NotFound);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MetaTubeProvider(http, () => Meta(), "JavBus").GetByIdAsync("MISSING"));
        Assert.Equal("movie not found", ex.Message);
    }

    [Fact]
    public async Task MetaTubeWorkWithoutCoverIsTakenFromTheSearch()
    {
        var (http, _) = Fake(r => Path_(r) == "/base/v1/movies/search"
            ? """{"data":[{"id":"sky-209","number":"SKY-209","title":"作品","provider":"JAV321","homepage":"https://site.test/sky","thumb_url":"","cover_url":"","score":4,"actors":[],"release_date":"2021-03-05T00:00:00Z"}]}"""
            : """{"error":{"code":500,"message":"incomplete metadata"}}""");
        var m = await new MetaTubeProvider(http, () => Meta(), "JAV321").GetByIdAsync("sky-209");
        Assert.Equal(("SKY-209 作品", 2021, 8.0, "https://site.test/sky"), (m.Title, m.Year!.Value, m.CommunityRating!.Value, m.Url));
        Assert.Empty(m.ImageList);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MetaTubeProvider(http, () => Meta(), "JAV321").GetByIdAsync("other"));
    }

    [Fact]
    public async Task MetaTubeMissingServerThrows()
    {
        var (http, _) = Fake(MetaFixture);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MetaTubeProvider(http, () => new ScrapeSettings(), "FANZA").SearchAsync("x", null));
        Assert.Equal("没有可用的 MetaTube：缺少 metatube-server.exe，也没有设置其他服务器", ex.Message);
    }
}
