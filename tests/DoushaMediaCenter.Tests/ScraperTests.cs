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
            Requests.Add(request);
            var (status, fixture) = map(request);
            var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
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
        _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
    };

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

        var q = h.Requests[0].RequestUri!.Query;
        Assert.Contains("append_to_response=credits%2Crelease_dates%2Cimages", q);
        Assert.Contains("include_image_language=zh%2Cen%2Cnull", q);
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
        Assert.DoesNotContain(m.PeopleList, x => x.Name == "Joel Silver");

        const string b = "https://image.tmdb.org/t/p/original";
        Assert.Equal($"{b}/f89U3ADr1oiB1s9GkdPOEpXUk5H.jpg", m.ImageList.Single(i => i.Type == ImageType.Primary).Url);
        var backdrops = m.ImageList.Where(i => i.Type == ImageType.Backdrop).ToList();
        Assert.Equal(4, backdrops.Count);
        Assert.Equal($"{b}/fNG7i7RqMErkcqhohV2a6cV1Ehy.jpg", backdrops[0].Url);
        Assert.Equal($"{b}/logo_zh.png", m.ImageList.Single(i => i.Type == ImageType.Logo).Url);
    }

    [Fact]
    public async Task TmdbMovieOfficialRatingPrefersRegion()
    {
        // en-US language: region US
        var (http, _) = Fake(TmdbFixture);
        var m = await new TmdbMovieProvider(http, () => Tmdb(lang: "en-US")).GetByIdAsync("603");
        Assert.Equal("R", m.OfficialRating);
        Assert.Equal($"https://image.tmdb.org/t/p/original/logo_en.png", m.ImageList.Single(i => i.Type == ImageType.Logo).Url);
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
        _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
    };

    private static ScrapeSettings Meta(string? token = null) =>
        new() { MetaTubeUrl = "http://nas:8080/base/", MetaTubeToken = token };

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
        Assert.Equal("MetaTube FANZA", p.Name);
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
        Assert.Equal(["S1", "S1 NO.1 STYLE"], m.StudioList);
        Assert.Equal(new PersonInfo("Actor One", null, "Actor"), m.PeopleList[0]);
        Assert.Equal(new PersonInfo("Some Director", null, "Director"), m.PeopleList[^1]);
        Assert.Equal("FANZA:ssis00001", m.ProviderIdMap["MetaTube"]);
        Assert.Equal("http://nas:8080/base/v1/images/primary/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Primary).Url);
        Assert.Equal("http://nas:8080/base/v1/images/backdrop/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Backdrop).Url);
        Assert.Equal("http://nas:8080/base/v1/images/thumb/FANZA/ssis00001", m.ImageList.Single(i => i.Type == ImageType.Thumb).Url);
    }

    [Theory]
    [InlineData("https://www.themoviedb.org/tv/103540-percy/season/1?language=zh-CN", "TmdbSeries")]
    [InlineData(" themoviedb.org/movie/603-the-matrix ", "TmdbMovie")]
    [InlineData("https://www.themoviedb.org/person/6384", null)]
    [InlineData("https://javbus.com/SSNI-776", "MetaTube:JavBus")]
    [InlineData("https://video.dmm.co.jp/av/content/?id=ssis00001", "MetaTube:FANZA")]
    [InlineData("https://www.caribbeancompr.com/moviepages/052121_002/index.html", "MetaTube:CaribbeancomPR")]
    [InlineData("https://www.heyzo.com/moviepages/2189/index.html", null)]  // not in the list
    [InlineData("https://notjavbus.com/SSNI-776", null)]
    [InlineData("103540", null)]
    [InlineData("SSNI-776", null)]
    [InlineData("JavBus:SSNI-776", null)]
    [InlineData("", null)]
    public void AddressFindsItsProvider(string text, string? expected) =>
        Assert.Equal(expected, ScrapeAddress.FindProvider(text,
            ["TmdbMovie", "TmdbSeries", "MetaTube:JavBus", "MetaTube:FANZA", "MetaTube:Caribbeancom", "MetaTube:CaribbeancomPR"]));

    [Fact]
    public async Task MetaTubeTakesAddresses()
    {
        var (http, h) = Fake(MetaFixture);
        var p = new MetaTubeProvider(http, () => Meta(), "FANZA");
        await p.GetByIdAsync("https://video.dmm.co.jp/av/content/?id=ssis00001&i3_ref=x");
        await p.GetByIdAsync("https://www.dmm.co.jp/mono/dvd/-/detail/=/cid=ssis00001/");
        Assert.All(h.Requests, r => Assert.Equal("/base/v1/movies/FANZA/ssis00001", Path_(r)));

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
    public async Task MetaTubeMissingServerThrows()
    {
        var (http, _) = Fake(MetaFixture);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MetaTubeProvider(http, () => new ScrapeSettings(), "FANZA").SearchAsync("x", null));
        Assert.Equal("没有可用的 MetaTube：缺少 metatube-server.exe，也没有设置其他服务器", ex.Message);
    }
}
