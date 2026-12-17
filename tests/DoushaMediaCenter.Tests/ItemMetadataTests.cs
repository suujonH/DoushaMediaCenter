using System.Net;
using System.Text;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

/// <summary>Search, fetch, defaults, refresh and the pictures of sources, against made-up sites.</summary>
public sealed class ItemMetadataTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly Site _site = new();
    private readonly JsonSettings<PipelineSettings> _settings = new($"test-pipeline-{Guid.NewGuid():N}.json");
    private readonly LibraryService _service;
    private readonly ItemMetadataService _metadata;

    public ItemMetadataTests()
    {
        _settings.Value.Scraping = new ScrapeSettings { TmdbApiKey = "k", Language = "zh-CN", MetaTubeUrl = "http://127.0.0.1:1111" };
        _service = new LibraryService(_db.Database, _settings, new HttpClient(_site));
        _metadata = new ItemMetadataService(_service);
    }

    public void Dispose()
    {
        _service.PeopleSaved.Wait();
        _db.Dispose();
    }

    /// <summary>Answers by path; "!" fails, an address of a picture gives one, anything else is 404.</summary>
    private sealed class Site : HttpMessageHandler
    {
        public Dictionary<string, string> Pages { get; } = [];
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Requests)
                Requests.Add(uri.ToString());
            if (uri.Host == "image.tmdb.org" || uri.AbsolutePath.StartsWith("/v1/images/"))
                return Task.FromResult(uri.AbsolutePath.Contains("missing") ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(LibraryTests.Png(20 + uri.AbsolutePath.Length, 30)) });
            var page = Pages.GetValueOrDefault(uri.AbsolutePath);
            if (page == null && uri.AbsolutePath.EndsWith("/images"))
                page = "{}";
            if (page == "!")
                throw new HttpRequestException("断线");
            return Task.FromResult(new HttpResponseMessage(page == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(page ?? """{"error":{"code":404,"message":"没有"}}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    private long Count(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static ItemScrape Source(string id, params (string Key, string Value)[] values) =>
        new("TmdbMovie", id, null, DateTimeOffset.UnixEpoch, values.ToDictionary(v => v.Key, v => v.Value), [], null);

    private ItemRecord Item(ItemKind kind = ItemKind.Collection, string name = "名") =>
        _service.Store.CreateItem(ItemRecord.New(_service.Store.CreateLibrary("库", LibraryCategory.Video).Id, null, kind, name));

    // Search

    [Fact]
    public async Task Search_asks_all_sources_gets_posters_and_names_the_one_that_failed()
    {
        _site.Pages["/3/search/movie"] = """{"results":[{"id":603,"title":"黑客帝国","poster_path":"/p.png"},{"id":604,"title":"续","poster_path":"/missing.png"}]}""";
        _site.Pages["/3/search/tv"] = "!";
        _site.Pages["/v1/movies/search"] = """{"data":[{"id":"ssis00001","number":"SSIS-001","title":"题","provider":"FANZA"}]}""";
        var searcher = new ScrapeSearcher(_service);

        var found = await searcher.SearchAsync(" 黑客帝国 ", tmdb: true, metaTube: true, null, default);
        Assert.Equal([("TmdbMovie", "603"), ("TmdbMovie", "604"), ("MetaTube:FANZA", "ssis00001")], found.Hits.Select(h => (h.Provider, h.Result.Id)));
        Assert.True(File.Exists(found.Hits[0].PosterPath));
        Assert.Null(found.Hits[1].PosterPath);
        Assert.True(File.Exists(found.Hits[2].PosterPath));
        Assert.Contains("断线", Assert.Single(found.Failures));
        // Pictures only looked at are no files of the library.
        Assert.Equal(0, Count("SELECT count(*) FROM File"));
        Assert.Equal(2, Count("SELECT count(*) FROM ScrapedImage"));

        // The same words again, in another window: only the failed source is asked.
        _site.Requests.Clear();
        _site.Pages["/3/search/tv"] = """{"results":[]}""";
        found = await new ScrapeSearcher(_service).SearchAsync("黑客帝国", true, true, null, default);
        Assert.Equal(3, found.Hits.Count);
        Assert.Empty(found.Failures);
        Assert.Single(_site.Requests, r => r.Contains("/search"));

        // Only the chosen sources.
        Assert.All((await searcher.SearchAsync("黑客帝国", false, true, null, default)).Hits, h => Assert.StartsWith("MetaTube:", h.Provider));
    }

    [Fact]
    public async Task Fetch_keeps_the_order_and_goes_on_after_a_failure()
    {
        _site.Pages["/3/movie/603"] = """{"id":603,"title":"黑客帝国"}""";
        _site.Pages["/v1/movies/FANZA/ssis00001"] = """{"data":{"id":"ssis00001","number":"SSIS-001","title":"题","provider":"FANZA"}}""";
        var (sources, failures) = await new ScrapeSearcher(_service).FetchAsync(
            [("MetaTube:FANZA", "ssis00001"), ("TmdbMovie", "1"), ("TmdbMovie", "603")], null, default);
        Assert.Equal(["MetaTube:FANZA|ssis00001", "TmdbMovie|603"], sources.Select(s => s.Scrape.SourceKey));
        Assert.Single(failures);
        Assert.Equal("黑客帝国", sources[1].Scrape.Values[MetaFields.Title]);
        Assert.NotNull(sources[1].Scrape.Raw);
        // Nothing recorded has the port of the server on this computer.
        Assert.Contains("metatube:/v1/images/primary/FANZA/ssis00001", sources[0].Scrape.Images.Select(i => i.Url));
        Assert.DoesNotContain(sources[0].Metadata.ImageList, i => i.Url.Contains("127.0.0.1"));
    }

    [Fact]
    public async Task Pictures_of_the_own_server_survive_another_port_and_become_files_when_used()
    {
        const string url = "http://127.0.0.1:1111/v1/images/primary/FANZA/x";
        var sha = await _service.ScrapedImages.GetAsync(url);
        _settings.Value.Scraping.MetaTubeUrl = "http://127.0.0.1:2222";
        Assert.Equal(sha, await _service.ScrapedImages.GetAsync("metatube:/v1/images/primary/FANZA/x"));
        Assert.Equal(_service.ScrapedImages.PathOf(url), _service.ScrapedImages.PathOf("http://127.0.0.1:2222/v1/images/primary/FANZA/x"));
        Assert.Single(_site.Requests);
        // One not loaded yet comes from where the server is now.
        await _service.ScrapedImages.GetAsync("metatube:/v1/images/backdrop/FANZA/x?url=a%2Fb");
        Assert.Equal("http://127.0.0.1:2222/v1/images/backdrop/FANZA/x?url=a%2Fb", _site.Requests[^1]);

        Assert.Equal(0, Count("SELECT count(*) FROM OrphanFile"));
        Assert.Equal(sha, _service.ScrapedImages.Use(url));
        Assert.Equal(1, Count("SELECT count(*) FROM ImageInfo"));
        Assert.Throws<InvalidOperationException>(() => _service.ScrapedImages.Use("https://image.tmdb.org/other.png"));
    }

    // Defaults

    [Fact]
    public void Defaults_are_the_most_common_values_but_not_over_typed_or_removed_ones()
    {
        ItemScrape[] sources =
        [
            Source("1", (MetaFields.Title, "甲"), (MetaFields.Tagline, "t"), (MetaFields.Overview, "o"), (MetaFields.SeasonNumber, "1"), (MetaFields.ProviderIds, """{"Tmdb":"1"}""")),
            Source("2", (MetaFields.Title, "乙"), (MetaFields.ProviderIds, """{"Tmdb":"2","Imdb":"tt2"}""")),
            Source("3", (MetaFields.Title, "乙")),
        ];
        var fields = _metadata.Defaults(MetaLevel.Media, sources, new Dictionary<string, ItemFieldRecord>
        {
            [MetaFields.Tagline] = new(MetaFields.Tagline, null, null, Removed: true, Hints: false),
            [MetaFields.Overview] = new(MetaFields.Overview, "自己写的", ScrapeStore.Manual),
        }, null);
        Assert.Equal(("乙", "TmdbMovie|2"), (fields[MetaFields.Title].Value, fields[MetaFields.Title].Source));
        Assert.True(fields[MetaFields.Tagline] is { Removed: true, Hints: false });
        Assert.Equal("自己写的", fields[MetaFields.Overview].Value);
        Assert.False(fields.ContainsKey(MetaFields.SeasonNumber));  // not a field of a media
        Assert.Equal(new Dictionary<string, string> { ["Tmdb"] = "1", ["Imdb"] = "tt2" }, MetaFields.ToIds(fields[MetaFields.ProviderIds].Value));
    }

    [Fact]
    public void An_item_without_recorded_fields_offers_its_own_values_where_no_source_has_one()
    {
        var item = Item() with { Overview = "旧简介", Year = 1999 };
        var fields = _metadata.Defaults(MetaLevel.Media, [Source("1", (MetaFields.Title, "新名"))], null, item);
        Assert.Equal("新名", fields[MetaFields.Title].Value);
        Assert.Equal(("旧简介", ScrapeStore.Manual), (fields[MetaFields.Overview].Value, fields[MetaFields.Overview].Source));
        Assert.Equal("1999", fields[MetaFields.Year].Value);
    }

    [Fact]
    public void Saved_fields_follow_the_sources_unless_chosen_or_changed_elsewhere()
    {
        var item = Item(ItemKind.Session);
        ItemScrape[] before =
        [
            Source("1", (MetaFields.Title, "甲"), (MetaFields.Overview, "a"), (MetaFields.Rating, "PG"), (MetaFields.Year, "2001"), (MetaFields.SeasonNumber, "2")),
            Source("2", (MetaFields.Title, "甲"), (MetaFields.Overview, "b"), (MetaFields.Rating, "PG")),
        ];
        var fields = _metadata.Defaults(MetaLevel.Group, before, null, item).ToDictionary();
        // The user prefers what the second source says.
        fields[MetaFields.Overview] = new ItemFieldRecord(MetaFields.Overview, "b", "TmdbMovie|2");
        _metadata.Save(item.Id, before, fields);
        item = _service.Store.GetItem(item.Id)!;
        Assert.Equal(("甲", "b", 2001, 2), (item.Name, item.Overview, item.Year, item.Number));
        // Opening and saving without a change is no change.
        Assert.Equal(fields, _metadata.Defaults(MetaLevel.Group, before, _service.Scrapes.ListFields(item.Id), item));

        // Meanwhile the rating was set somewhere else.
        _service.Store.UpdateItem(item with { OfficialRating = "R" });
        item = _service.Store.GetItem(item.Id)!;
        ItemScrape[] after =
        [
            Source("1", (MetaFields.Title, "乙"), (MetaFields.Overview, "a2"), (MetaFields.Rating, "PG-13"), (MetaFields.Year, "2002"), (MetaFields.SeasonNumber, "2")),
            Source("2", (MetaFields.Title, "乙"), (MetaFields.Overview, "b2"), (MetaFields.Rating, "PG-13")),
        ];
        var next = _metadata.Defaults(MetaLevel.Group, after, _service.Scrapes.ListFields(item.Id), item);
        Assert.Equal("乙", next[MetaFields.Title].Value);
        Assert.Equal("2002", next[MetaFields.Year].Value);
        Assert.Equal(("b2", "TmdbMovie|2"), (next[MetaFields.Overview].Value, next[MetaFields.Overview].Source));
        Assert.Equal(("R", ScrapeStore.Manual), (next[MetaFields.Rating].Value, next[MetaFields.Rating].Source));
        // The chosen source was taken out of the list.
        Assert.Equal("a2", _metadata.Defaults(MetaLevel.Group, after[..1], _service.Scrapes.ListFields(item.Id), item)[MetaFields.Overview].Value);
        // What is being typed is not replaced by the stored row.
        var typed = new Dictionary<string, ItemFieldRecord> { [MetaFields.Rating] = new(MetaFields.Rating, "NC-17", ScrapeStore.Manual) };
        Assert.Equal("NC-17", _metadata.Defaults(MetaLevel.Group, after, typed, item)[MetaFields.Rating].Value);
    }

    [Fact]
    public async Task Emptied_removed_and_foreign_fields_stay_so_after_a_refresh()
    {
        _site.Pages["/3/movie/603"] = """{"id":603,"title":"名","overview":"简介","tagline":"语","release_date":"1999-03-31","genres":[{"name":"动作"}]}""";
        var (sources, _) = await new ScrapeSearcher(_service).FetchAsync([("TmdbMovie", "603")], null, default);
        var item = Item() with { Overview = "旧", Year = 1999, Genres = ["旧"] };
        _service.Store.UpdateItem(item);
        ItemFieldRecord[] own =
        [
            new(MetaFields.Overview, null, ScrapeStore.Manual),
            new(MetaFields.Genres, null, null, Removed: true, Hints: false),
            new(MetaFields.Year, null, null, Removed: true, Hints: false),
            new(MetaFields.Tagline, "语", "TmdbMovie|603", Hints: false),
            new(MetaFields.EpisodeNumber, "7", ScrapeStore.Manual),
            new("Unknown", "x", null),
        ];
        var scrapes = sources.Select(s => s.Scrape).ToList();
        _metadata.Save(item.Id, scrapes, _metadata.Defaults(MetaLevel.Media, scrapes, own.ToDictionary(f => f.Field), null));
        _site.Pages["/3/movie/603"] = _site.Pages["/3/movie/603"].Replace("语", "新语").Replace("简介", "新简介");
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(await _metadata.RefreshAsync(item.Id, null, default));
            var fields = _service.Scrapes.ListFields(item.Id);
            foreach (var record in own)
                Assert.Equal(record.Field == MetaFields.Tagline ? record with { Value = "新语" } : record, fields[record.Field]);
            var stored = _service.Store.GetItem(item.Id)!;
            Assert.Null(stored.Overview);
            Assert.Null(stored.Year);
            Assert.Empty(stored.Genres);
            Assert.NotNull(stored.PremiereDate);
        }
    }

    // Refresh

    [Fact]
    public async Task Refresh_updates_what_follows_the_sources_and_keeps_a_failed_ones_record()
    {
        _site.Pages["/3/movie/603"] = """{"id":603,"title":"旧名","overview":"旧","tagline":"旧"}""";
        _site.Pages["/v1/movies/FANZA/x"] = """{"data":{"id":"x","number":"X-001","title":"别的","summary":"甲","homepage":"https://site.test/x","provider":"FANZA"}}""";
        var (sources, _) = await new ScrapeSearcher(_service).FetchAsync([("TmdbMovie", "603"), ("MetaTube:FANZA", "x")], null, default);
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        var added = await _service.AddWorkAsync(library.Id, null, sources[0].Metadata,
            [new MediaFile(_db.AddVideo(), "a.mkv", "video/x-matroska"), new MediaFile(_db.AddVideo(), "b.mkv", "video/x-matroska")], sources: sources);
        var id = added.Root.Id;
        Assert.Equal(2, _service.Scrapes.ListScrapes(id).Count);
        Assert.Equal("X-001", _service.Scrapes.ListFields(id)[MetaFields.Number].Value);
        Assert.Equal(["Tmdb"], MetaFields.ToIds(_service.Scrapes.ListFields(id)[MetaFields.ProviderIds].Value).Keys);
        Assert.Equal(["https://www.themoviedb.org/movie/603", "https://site.test/x"], MetaFields.ToList(_service.Scrapes.ListFields(id)[MetaFields.SourceUrls].Value));
        var fields = _service.Scrapes.ListFields(id).ToDictionary();
        fields[MetaFields.Overview] = new(MetaFields.Overview, "自己写的", ScrapeStore.Manual);
        fields[MetaFields.Tagline] = new(MetaFields.Tagline, null, null, Removed: true, Hints: false);
        _metadata.Save(id, _service.Scrapes.ListScrapes(id), fields);

        _site.Pages["/3/movie/603"] = """{"id":603,"title":"新名","overview":"新","tagline":"新"}""";
        _site.Pages["/v1/movies/FANZA/x"] = "!";
        Assert.Contains("断线", Assert.Single(await _metadata.RefreshAsync(id, null, default)));
        var item = _service.Store.GetItem(id)!;
        Assert.Equal(("新名", "自己写的"), (item.Name, item.Overview));
        Assert.True(_service.Scrapes.ListFields(id)[MetaFields.Tagline].Removed);
        var kept = _service.Scrapes.ListScrapes(id);
        Assert.Equal(["TmdbMovie|603", "MetaTube:FANZA|x"], kept.Select(s => s.SourceKey));
        Assert.Equal("甲", kept[1].Values[MetaFields.Overview]);
        Assert.Equal("新", kept[0].Values[MetaFields.Overview]);

        Assert.Single(await _metadata.RefreshAsync(Item().Id, null, default));  // nothing recorded
    }

    private void Show(string season, string episode, bool second = true)
    {
        _site.Pages["/3/tv/77"] = """{"id":77,"name":"剧","seasons":[{"season_number":1,"episode_count":2}],"credits":{"cast":[{"id":5,"name":"演员"}]}}""";
        _site.Pages["/3/tv/77/season/1"] = $$"""{"id":771,"name":"{{season}}","episodes":[{"id":1,"season_number":1,"episode_number":1,"name":"{{episode}}","air_date":"2020-01-01"}""" +
            (second ? """,{"id":2,"season_number":1,"episode_number":2,"name":"二","air_date":"2020-01-08"}""" : "") + "]}";
    }

    [Fact]
    public async Task Seasons_and_episodes_have_their_own_sources_and_refresh_through_the_series()
    {
        Show("季", "一");
        _site.Pages["/3/person/5"] = """{"id":5,"name":"演员","biography":"生平"}""";
        var (sources, _) = await new ScrapeSearcher(_service).FetchAsync([("TmdbSeries", "77")], null, default);
        Assert.Equal("1", ScrapeSearcher.EpisodeOf(sources[0], 1, 1)!.Values[MetaFields.EpisodeNumber]);
        Assert.Null(ScrapeSearcher.SeasonOf(sources[0], 9));
        var library = _service.Store.CreateLibrary("剧集", LibraryCategory.Video);
        var root = (await _service.AddSeriesAsync(library.Id, null, sources[0].Metadata, [], sources: sources)).Root;
        var season = Assert.Single(_service.Store.ListChildren(library.Id, root.Id));
        var episodes = _service.Store.ListChildren(library.Id, season.Id);
        Assert.Equal("77/S1", Assert.Single(_service.Scrapes.ListScrapes(season.Id)).ProviderId);
        Assert.Equal(["77/S1E1", "77/S1E2"], episodes.Select(e => Assert.Single(_service.Scrapes.ListScrapes(e.Id)).ProviderId));
        Assert.Equal("1", _service.Scrapes.ListFields(season.Id)[MetaFields.SeasonNumber].Value);

        Show("新季", "新一", second: false);
        Assert.Empty(await _metadata.RefreshAsync(season.Id, null, default));
        Assert.Empty(await _metadata.RefreshAsync(episodes[0].Id, null, default));
        Assert.Contains("第 2 集", Assert.Single(await _metadata.RefreshAsync(episodes[1].Id, null, default)));
        Assert.Equal("新季", _service.Store.GetItem(season.Id)!.Name);
        Assert.Equal(["新一", "二"], _service.Store.ListChildren(library.Id, season.Id).Select(e => e.Name));
        Assert.Equal("77/S1E1", Assert.Single(_service.Scrapes.ListScrapes(episodes[0].Id)).ProviderId);

        // The people came along in the background, each once.
        await _service.PeopleSaved;
        Assert.Equal("生平", _service.Scrapes.GetPerson("Tmdb", "5")!.Values["Biography"]);
        Assert.Single(_site.Requests, r => r.Contains("/person/5"));
    }

    [Fact]
    public async Task A_season_known_by_fewer_ids_is_still_the_same_after_it_was_renamed()
    {
        static ScrapedMetadata Series(params (string, string)[] ids) => new("77", "剧", ProviderIds: new Dictionary<string, string> { ["Tmdb"] = "77" },
            Seasons: [new ScrapedSeason(1, new ScrapedMetadata("771", "季", ProviderIds: ids.ToDictionary(i => i.Item1, i => i.Item2)), [])]);
        EpisodeFile File(int n) => new(new MediaFile(_db.AddVideo(), $"{n}.mkv", "video/x-matroska"), 1, n);
        var library = _service.Store.CreateLibrary("剧集", LibraryCategory.Video);
        var root = (await _service.AddSeriesAsync(library.Id, null, Series(("Tmdb", "771")), [File(1)])).Root;
        var season = Assert.Single(_service.Store.ListChildren(library.Id, root.Id));
        _service.Store.UpdateItem(season with { Name = "改名" });
        await _service.AddSeriesAsync(library.Id, null, Series(("Tmdb", "771"), ("Tvdb", "9")), [File(2)]);
        Assert.Equal(2, _service.Store.ListChildren(library.Id, Assert.Single(_service.Store.ListChildren(library.Id, root.Id)).Id).Count);
        // An id that differs is another season, whatever else is equal.
        _service.Store.UpdateItem(_service.Store.GetItem(season.Id)! with { ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "771", ["Tvdb"] = "8" } });
        await _service.AddSeriesAsync(library.Id, null, Series(("Tmdb", "771"), ("Tvdb", "9")), [File(3)]);
        Assert.Equal(2, _service.Store.ListChildren(library.Id, root.Id).Count);
    }

    [Fact]
    public async Task Only_the_first_picture_of_a_type_is_linked_unless_chosen()
    {
        var pictures = Enumerable.Range(0, 30).Select(i => new ScrapedImage(i % 2 == 0 ? ImageType.Primary : ImageType.Backdrop, $"https://image.tmdb.org/{new string('a', i + 1)}.png")).ToList();
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        MediaFile File() => new(_db.AddVideo(), "a.mkv", "video/x-matroska");
        var metadata = new ScrapedMetadata("1", "片", Images: pictures);
        var item = (await _service.AddWorkAsync(library.Id, null, metadata, [File()])).Root;
        Assert.Equal(2, _service.Store.ListImages(item.Id).Count);
        Assert.Equal(2, _site.Requests.Count);
        // Nobody named a source: nothing is recorded as one.
        Assert.Empty(_service.Scrapes.ListFields(item.Id));
        item = (await _service.AddWorkAsync(library.Id, null, metadata, [File()], images: pictures[..6])).Root;
        Assert.Equal(6, _service.Store.ListImages(item.Id).Count);
    }
}
