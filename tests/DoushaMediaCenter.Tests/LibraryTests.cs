using System.Net;
using System.Text.Json;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Views;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace DoushaMediaCenter.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>Serves a generated PNG of the size given in the URL (…/w/h) for every request.</summary>
    private sealed class ImageHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            if (request.RequestUri.AbsolutePath.Contains("missing"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var parts = request.RequestUri.AbsolutePath.Trim('/').Split('/');
            var bytes = Png(int.Parse(parts[^2]), int.Parse(parts[^1]), (byte)request.RequestUri.AbsolutePath.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    internal static byte[] Png(int width, int height, byte shade = 80)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(new SKColor(shade, 120, 200));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private (LibraryService Service, ImageHandler Handler) Service()
    {
        var handler = new ImageHandler();
        var settings = new JsonSettings<PipelineSettings>($"test-pipeline-{Guid.NewGuid():N}.json");
        return (new LibraryService(_db.Database, settings, new HttpClient(handler)), handler);
    }

    private static ScrapedMetadata Series() => new("1396", "绝命毒师", "Breaking Bad", "化学老师…", 2008, new DateOnly(2008, 1, 20), "TV-MA", 8.9,
        ["剧情"], ["AMC"], [new PersonInfo("Bryan Cranston", "Walter White", "Actor")], new Dictionary<string, string> { ["Tmdb"] = "1396" },
        [new ScrapedImage(ImageType.Primary, "https://img.test/poster/600/900"), new ScrapedImage(ImageType.Backdrop, "https://img.test/missing/1/1")],
        [
            new ScrapedSeason(1, new ScrapedMetadata("3572", "第 1 季", Images: [new ScrapedImage(ImageType.Primary, "https://img.test/s1/400/600")]),
            [
                new ScrapedEpisode(1, 1, new ScrapedMetadata("62085", "试播集", Images: [new ScrapedImage(ImageType.Thumb, "https://img.test/e1/1920/1080")])),
                new ScrapedEpisode(1, 2, new ScrapedMetadata("62086", "猫在袋子里")),
            ]),
        ]);

    // The template ships the 未分类 library; these tests only look at the ones they create.
    private static IEnumerable<LibraryRecord> Own(LibraryStore store) =>
        store.ListLibraries().Where(l => l.Id != "00000000-0000-4000-8000-000000000001");

    [Fact]
    public void Store_creates_moves_and_reorders_items()
    {
        var store = new LibraryStore(_db.Database);
        var movies = store.CreateLibrary("电影", LibraryCategory.Video);
        var shows = store.CreateLibrary("剧集", LibraryCategory.Video);
        Assert.Equal([movies.Id, shows.Id], Own(store).Select(l => l.Id));
        store.ReorderLibraries([shows.Id, movies.Id]);
        Assert.Equal([shows.Id, movies.Id], Own(store).Select(l => l.Id));

        var box = store.CreateItem(ItemRecord.New(movies.Id, null, ItemKind.Collection, "合集") with { SortOrder = -1 });
        var a = store.CreateItem(ItemRecord.New(movies.Id, box.Id, ItemKind.Video, "A") with { SortOrder = -1, Genres = ["动作"],
            People = [new PersonInfo("Keanu", "Neo", "Actor")], ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "603" } });
        var b = store.CreateItem(ItemRecord.New(movies.Id, box.Id, ItemKind.Video, "B") with { SortOrder = -1 });
        Assert.Equal([0, 1], store.ListChildren(movies.Id, box.Id).Select(i => i.SortOrder));

        var loaded = store.GetItem(a.Id)!;
        Assert.Equal("动作", Assert.Single(loaded.Genres));
        Assert.Equal("Neo", Assert.Single(loaded.People).Role);
        Assert.Equal(a.Id, Assert.Single(store.FindByProviderId("Tmdb", "603")).Id);

        store.MoveItem(b.Id, movies.Id, box.Id, 0);
        Assert.Equal(["B", "A"], store.ListChildren(movies.Id, box.Id).Select(i => i.Name));

        // Moving the collection to another library takes its children along.
        store.MoveItem(box.Id, shows.Id, null, 0);
        Assert.All(store.ListItems(shows.Id), i => Assert.Equal(shows.Id, i.LibraryId));
        Assert.Equal(3, store.ListItems(shows.Id).Count);
        Assert.Throws<InvalidOperationException>(() => store.MoveItem(box.Id, shows.Id, a.Id, 0));

        // A library can only be deleted once it is empty.
        Assert.Throws<InvalidOperationException>(() => store.DeleteLibrary(shows.Id));
        Assert.Equal(3, store.ListItems(shows.Id).Count);
        store.DeleteItem(box.Id);
        Assert.Null(store.GetItem(a.Id));
        store.DeleteLibrary(shows.Id);
        Assert.Null(store.GetLibrary(shows.Id));
    }

    [Fact]
    public async Task Series_is_saved_as_collection_seasons_and_episodes_with_images()
    {
        var (service, handler) = Service();
        var library = service.Store.CreateLibrary("剧集", LibraryCategory.Video);
        var e1 = new MediaFile(_db.AddVideo(), "Breaking.Bad.S01E01.mkv", "video/x-matroska");
        var e2 = new MediaFile(_db.AddVideo(), "Breaking.Bad.S01E02.mkv", "video/x-matroska");

        var result = await service.AddSeriesAsync(library.Id, null, Series(), [new EpisodeFile(e2, 1, 2), new EpisodeFile(e1, 1, 1)]);

        Assert.Equal(ItemKind.Collection, result.Root.Kind);
        Assert.Equal("绝命毒师", result.Root.Name);
        Assert.Single(result.Warnings); // the missing backdrop
        var season = Assert.Single(service.Store.ListChildren(library.Id, result.Root.Id));
        Assert.Equal((ItemKind.Session, "第 1 季", 1), (season.Kind, season.Name, season.SortOrder));
        Assert.Equal(1, season.Number);  // the season number drives the archive folder name
        var episodes = service.Store.ListChildren(library.Id, season.Id);
        Assert.Equal(["试播集", "猫在袋子里"], episodes.Select(e => e.Name));
        Assert.Equal(e1.Sha256, service.Store.GetSource(episodes[0].Id));

        var poster = Assert.Single(service.Store.ListImages(result.Root.Id));
        Assert.Equal(ImageType.Primary, poster.Type);
        Assert.Equal((600, 900), new MediaInfoStore(_db.Database).GetImageSize(poster.Sha256));
        Assert.Equal(ImageType.Thumb, Assert.Single(service.Store.ListImages(episodes[0].Id)).Type);

        // Adding a later episode reuses the series and season.
        var e3 = new MediaFile(_db.AddVideo(), "x.mkv", "video/x-matroska");
        var again = await service.AddSeriesAsync(library.Id, null, Series(), [new EpisodeFile(e3, 1, 3)]);
        Assert.Equal(result.Root.Id, again.Root.Id);
        Assert.Equal(["试播集", "猫在袋子里", "第 3 集"], service.Store.ListChildren(library.Id, season.Id).Select(e => e.Name));
        Assert.Contains(handler.Requests, r => r.Contains("poster"));

        // After the user reorders seasons, a later episode still finds its season by provider id.
        service.Store.ReorderItems([season.Id]);
        var e4 = new MediaFile(_db.AddVideo(), "y.mkv", "video/x-matroska");
        await service.AddSeriesAsync(library.Id, null, Series(), [new EpisodeFile(e4, 1, 4)]);
        Assert.Single(service.Store.ListChildren(library.Id, result.Root.Id));

        // A movie collection with the same TMDb id is not mistaken for the series.
        var other = service.Store.CreateLibrary("混合", LibraryCategory.Mixed);
        var movie = await service.AddWorkAsync(other.Id, null, new ScrapedMetadata("1396", "某电影", ProviderIds: new Dictionary<string, string> { ["Tmdb"] = "1396" }),
            [new MediaFile(_db.AddVideo(), "a.mkv", "video/x-matroska"), new MediaFile(_db.AddVideo(), "b.mkv", "video/x-matroska")]);
        var show = await service.AddSeriesAsync(other.Id, null, Series(), [new EpisodeFile(new MediaFile(_db.AddVideo(), "z.mkv", "video/x-matroska"), 1, 1)]);
        Assert.NotEqual(movie.Root.Id, show.Root.Id);
    }

    private static ScrapedMetadata Show(params (int Season, int Episode, DateOnly? Date)[] episodes) => new("77", "剧", "The Show",
        ProviderIds: new Dictionary<string, string> { ["Tmdb"] = "77" },
        Seasons: episodes.GroupBy(e => e.Season).Select(g => new ScrapedSeason(g.Key,
            new ScrapedMetadata($"s{g.Key}", $"季{g.Key}", ProviderIds: new Dictionary<string, string> { ["Tmdb"] = $"s{g.Key}" }),
            g.Select(e => new ScrapedEpisode(e.Season, e.Episode, new ScrapedMetadata("", $"集{e.Episode}", PremiereDate: e.Date,
                ProviderIds: new Dictionary<string, string> { ["Tmdb"] = $"e{e.Season}-{e.Episode}" }))).ToList())).ToList());

    [Fact]
    public async Task Episodes_without_a_file_are_listed_and_get_it_later()
    {
        var (service, _) = Service();
        var store = service.Store;
        var library = store.CreateLibrary("剧集", LibraryCategory.Video);
        DateOnly past = new(2020, 1, 1), future = DateOnly.FromDateTime(DateTime.Today.AddDays(30));
        var show = Show((0, 1, past), (1, 1, past), (1, 2, past), (1, 3, past), (1, 4, future), (2, 1, past), (3, 1, null));
        var e2 = new MediaFile(_db.AddVideo(), "e2.mkv", "video/x-matroska");

        var root = (await service.AddSeriesAsync(library.Id, null, show, [new EpisodeFile(e2, 1, 2)])).Root;
        // Neither specials nor what is not out yet.
        var seasons = store.ListChildren(library.Id, root.Id);
        Assert.Equal(["季1", "季2"], seasons.Select(s => s.Name));
        IReadOnlyList<ItemRecord> First() => store.ListChildren(library.Id, seasons[0].Id);
        Assert.Equal(["集1", "集2", "集3"], First().Select(e => e.Name));
        Assert.Equal([null, e2.Sha256, null], First().Select(e => store.GetSource(e.Id)));
        // The position names the archived file.
        Assert.Equal(2, store.PositionOf(First()[1]));

        // The file joins the episode that waits for it; a second file of an episode stays a second one.
        var e3 = new MediaFile(_db.AddVideo(), "e3.mkv", "video/x-matroska");
        var waiting = First()[2].Id;
        await service.AddSeriesAsync(library.Id, null, show, [new EpisodeFile(e3, 1, 3)]);
        Assert.Equal(e3.Sha256, store.GetSource(waiting));
        Assert.Equal(3, First().Count);
        await service.AddSeriesAsync(library.Id, null, show, [new EpisodeFile(new MediaFile(_db.AddVideo(), "x.mkv", "video/x-matroska"), 1, 3)]);
        Assert.Equal(["集1", "集2", "集3", "集3"], First().Select(e => e.Name));
    }

    [Fact]
    public void A_chosen_video_lists_the_level_that_has_more()
    {
        static LibraryNode Node(ItemKind kind, string name, string? file, params LibraryNode[] children)
        {
            var node = new LibraryNode(null, ItemRecord.New("lib", null, kind, name), null) { File = file };
            foreach (var child in children)
                node.Children.Add(child);
            return node;
        }
        var season = Node(ItemKind.Session, "季", null, Node(ItemKind.Video, "集1", "a"), Node(ItemKind.Video, "集2", "b"), Node(ItemKind.Video, "集3", null));
        var movie = Node(ItemKind.Collection, "电影", null, Node(ItemKind.Video, "片", "c"));
        var alone = Node(ItemKind.Collection, "一集", null, Node(ItemKind.Session, "季", null, Node(ItemKind.Video, "集1", "d")));
        var library = Node(ItemKind.Collection, "库", null, Node(ItemKind.Collection, "剧", null, season), movie, alone);
        string Level(string name) => LibraryNode.ListLevel(LibraryNode.PathTo([library], n => n.Title == name)).Title;

        Assert.Equal("季", Level("集1"));
        Assert.Equal("季", Level("集3"));
        // A movie is alone in its 媒体: the library is listed.
        Assert.Equal("库", Level("片"));
        Assert.Equal(["剧", "电影", "季"], new[] { "剧", "电影", "季" }.Select(Level));
        Assert.Equal("库", LibraryNode.ListLevel(LibraryNode.PathTo([library], n => n.File == "d")).Title);
        Assert.Equal(["库", "剧", "季", "集2"], LibraryNode.PathTo([library], n => n.File == "b").Select(n => n.Title));
        Assert.Empty(LibraryNode.PathTo([library], n => n.File == "x"));
    }

    [Fact]
    public void Deleting_a_file_takes_its_items_and_the_containers_left_empty()
    {
        var (service, _) = Service();
        var store = service.Store;
        var library = store.CreateLibrary("影视", LibraryCategory.Video);
        string movie = _db.AddVideo(), first = _db.AddVideo(), second = _db.AddVideo();
        ItemRecord Add(string? parent, ItemKind kind, string name, string? file = null) =>
            store.CreateItems([(ItemRecord.New(library.Id, parent, kind, name), file)])[0];
        var film = Add(null, ItemKind.Collection, "电影");
        Add(film.Id, ItemKind.Video, "片", movie);
        var show = Add(null, ItemKind.Collection, "剧");
        var season = Add(show.Id, ItemKind.Session, "季");
        var one = Add(season.Id, ItemKind.Video, "集1", first);
        Add(season.Id, ItemKind.Video, "集2", second);
        Add(null, ItemKind.Video, "又是集2", second);

        // A file that another item uses is not this one's alone.
        Assert.Equal([first], store.FilesOnlyIn([show.Id]));
        Assert.Equal(new[] { first, second }.Order(), store.FilesOnlyIn(store.ListItems(library.Id).Where(i => i.ParentId == null && i.Id != film.Id).Select(i => i.Id)).Order());

        store.DeleteItemsOf(movie);
        Assert.Null(store.GetItem(film.Id));
        store.DeleteItemsOf(first);
        Assert.Null(store.GetItem(one.Id));
        Assert.NotNull(store.GetItem(season.Id));
        store.DeleteItemsOf(second);
        Assert.Empty(store.ListItems(library.Id));
    }

    [Fact]
    public void Unsorted_scope_has_only_what_no_other_library_has()
    {
        var (service, _) = Service();
        var store = service.Store;
        var library = store.CreateLibrary("电影", LibraryCategory.Video);
        string filed = _db.AddVideo(), unsorted = _db.AddVideo(), nowhere = _db.AddVideo();
        var item = store.CreateItems([(ItemRecord.New(library.Id, null, ItemKind.Video, "片"), filed)])[0];
        store.EnsureUnsorted(unsorted, "a.mkv");

        var scope = LibraryScope.Of(store, unsorted: true, new HashSet<string>());
        Assert.Equal([false, true, true], new[] { filed, unsorted, nowhere }.Select(scope.Contains));
        var media = LibraryScope.Of(store, unsorted: false, new HashSet<string> { item.Id });
        Assert.Equal([true, false, false], new[] { filed, unsorted, nowhere }.Select(media.Contains));
        // A library without files shows none.
        Assert.False(LibraryScope.Of(store, unsorted: false, new HashSet<string>()).Contains(filed));
    }

    [Fact]
    public async Task Update_episodes_fills_the_gaps_in_place()
    {
        var (service, _) = Service();
        var store = service.Store;
        var library = store.CreateLibrary("剧集", LibraryCategory.Video);
        DateOnly past = new(2020, 1, 1);
        var show = Show((1, 1, past), (1, 2, past), (1, 3, past), (1, 4, past));
        var root = (await service.AddSeriesAsync(library.Id, null, show, [])).Root;
        var season = store.ListChildren(library.Id, root.Id)[0];
        IReadOnlyList<ItemRecord> Episodes() => store.ListChildren(library.Id, season.Id);
        // As added before missing episodes were listed, and reordered since: 2 and 4 with files, numbered from 0.
        var all = Episodes();
        store.AttachSource(all[1].Id, _db.AddVideo());
        store.AttachSource(all[3].Id, _db.AddVideo());
        store.DeleteItem(all[0].Id);
        store.DeleteItem(all[2].Id);
        store.ReorderItems([all[1].Id, all[3].Id]);

        string one = _db.AddVideo(), other = _db.AddVideo(), twice = _db.AddVideo();
        store.EnsureUnsorted(one, "The.Show.S01E01.mkv");
        store.EnsureUnsorted(other, "Another.Show.S01E03.mkv");
        store.EnsureUnsorted(twice, "The.Show.S01E02.mkv");  // that episode has a file
        await service.UpdateEpisodesAsync(root, show);

        Assert.Equal(["集1", "集2", "集3", "集4"], Episodes().Select(e => e.Name));
        Assert.Equal([all[1].Id, all[3].Id], new[] { Episodes()[1].Id, Episodes()[3].Id });
        Assert.Equal(one, store.GetSource(Episodes()[0].Id));
        Assert.Null(store.GetSource(Episodes()[2].Id));
        Assert.Equal(new[] { other, twice }.Order(), store.ListChildren(LibraryStore.UnsortedId, null).Select(i => store.GetSource(i.Id)!).Order());

        Assert.Empty((await service.UpdateEpisodesAsync(root, show)).Created);
    }

    [Fact]
    public async Task Work_with_several_files_becomes_a_collection()
    {
        var (service, _) = Service();
        var library = service.Store.CreateLibrary("电影", LibraryCategory.Video);
        var one = new MediaFile(_db.AddVideo(), "Part1.mkv", "video/x-matroska");
        var two = new MediaFile(_db.AddVideo(), "Part2.mkv", "video/x-matroska");

        // At the top of a library one video is a movie: a media holding it.
        var single = await service.AddWorkAsync(library.Id, null, new ScrapedMetadata("603", "黑客帝国", Year: 1999), [one]);
        Assert.Equal((ItemKind.Collection, "黑客帝国", 1999), (single.Root.Kind, single.Root.Name, single.Root.Year));
        Assert.Equal((ItemKind.Video, single.Root.Id), (single.Created[1].Kind, single.Created[1].ParentId));
        // Inside a media it stays a video.
        var extra = await service.AddWorkAsync(library.Id, single.Root.Id, new ScrapedMetadata("", "花絮"), [two]);
        Assert.Equal((ItemKind.Video, single.Root.Id), (extra.Root.Kind, extra.Root.ParentId));

        var multi = await service.AddWorkAsync(library.Id, null, new ScrapedMetadata("x", "上下集"), [one, two]);
        Assert.Equal(ItemKind.Collection, multi.Root.Kind);
        Assert.Equal(["Part1", "Part2"], service.Store.ListChildren(library.Id, multi.Root.Id).Select(i => i.Name));
    }

    [Fact]
    public async Task Video_cover_becomes_the_default_poster_and_can_be_picked()
    {
        var (service, _) = Service();
        var library = service.Store.CreateLibrary("电影", LibraryCategory.Video);
        var video = _db.AddVideo();
        var cover = service.Images.Import(Png(600, 900), imported: false, "cover.png");
        var still = service.Images.Import(Png(1920, 1080), imported: false, "still.png");
        var files = new FileStore(_db.Database);
        files.AddDerivation(video, cover, DerivationKind.Extract);
        files.AddDerivation(video, still, DerivationKind.Extract);
        new MediaInfoStore(_db.Database).SetDefaultCover(video, cover);

        var work = await service.AddWorkAsync(library.Id, null, new ScrapedMetadata("x", "有封面"), [new MediaFile(video, "a.mkv", "video/x-matroska")]);

        var item = work.Created.Single(i => i.Kind == ItemKind.Video);
        Assert.Equal(cover, service.VideoPictures(item.Id)[0]);
        Assert.Equal(2, service.VideoPictures(item.Id).Count);
        Assert.Equal(cover, service.Store.ListImages(item.Id).Single(i => i.Type == ImageType.Primary).Sha256);
    }

    [Fact]
    public void A_top_level_video_becomes_a_media_holding_it_in_its_place()
    {
        var (service, _) = Service();
        var library = service.Store.CreateLibrary("电影", LibraryCategory.Video);
        var first = service.Store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Collection, "前") with { SortOrder = -1 });
        var video = service.Store.CreateItems([(ItemRecord.New(library.Id, null, ItemKind.Video, "封神") with { Year = 2023, SortOrder = -1 }, _db.AddVideo())])[0];
        var last = service.Store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Collection, "后") with { SortOrder = -1 });
        var image = service.Images.Import(Png(600, 900), imported: false, "p.png");
        service.Store.SetImage(video.Id, ImageType.Primary, 0, image);

        var media = service.WrapInMedia(video.Id);

        Assert.Equal((ItemKind.Collection, "封神", 2023), (media.Kind, media.Name, media.Year));
        Assert.Equal([first.Id, media.Id, last.Id], service.Store.ListChildren(library.Id, null).Select(i => i.Id));
        Assert.Equal(video.Id, Assert.Single(service.Store.ListChildren(library.Id, media.Id)).Id);
        Assert.Equal(image, service.Store.ListImages(media.Id).Single(i => i.Type == ImageType.Primary).Sha256);
        Assert.Throws<InvalidOperationException>(() => service.WrapInMedia(video.Id));
    }

    [Fact]
    public async Task A_video_adopted_into_unsorted_on_completion_gets_its_cover_as_poster_but_other_items_are_left_alone()
    {
        var (service, _) = Service();
        var video = _db.AddVideo();
        var cover = service.Images.Import(Png(600, 900), imported: false, "cover.png");
        new FileStore(_db.Database).AddDerivation(video, cover, DerivationKind.Extract);
        new MediaInfoStore(_db.Database).SetDefaultCover(video, cover);
        // A library item of the same file whose poster the user removed stays without one.
        var library = service.Store.CreateLibrary("电影", LibraryCategory.Video);
        var own = service.Store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Video, "Own"));

        var store = new TranscodeStore(_db.Database);
        store.Add("job", video, "Movie.mkv", null, "p", "{}", JobState.Queued);
        Assert.Equal("job", store.TryClaim("w")?.Id);
        Assert.True(store.Complete("job", "w", "{}"));  // the file is in no item yet: adopted into 未分类
        service.Store.SetFile(own.Id, LibraryStore.SourceRole, video);

        await service.AddUnsortedImagesAsync(video);

        var adopted = Assert.Single(Unsorted(service.Store));
        Assert.Equal(cover, service.Store.ListImages(adopted.Id).Single(i => i.Type == ImageType.Primary).Sha256);
        Assert.Empty(service.Store.ListImages(own.Id));
    }

    private void Transcoded(string sha)
    {
        _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, Prefix, Manifest, CompletedAt) VALUES ($id, $sha, 'j', 'media/x/', '{}', 1)",
            ("$id", "out-" + sha[..8]), ("$sha", sha));
        _db.Execute("UPDATE File SET OutputId = $id WHERE Sha256 = $sha", ("$id", "out-" + sha[..8]), ("$sha", sha));
    }

    private IReadOnlyList<ItemRecord> Unsorted(LibraryStore store) => store.ListItems(LibraryStore.UnsortedId);

    [Fact]
    public void The_unsorted_library_is_seeded_and_cannot_be_renamed_or_deleted()
    {
        var store = new LibraryStore(_db.Database);
        var unsorted = Assert.Single(store.ListLibraries(), l => l.Id == LibraryStore.UnsortedId);
        Assert.Equal("未分类", unsorted.Name);
        Assert.Equal(1, store.ListLibraries().Count(l => l.Name == "未分类"));
        Assert.Throws<InvalidOperationException>(() => store.UpdateLibrary(LibraryStore.UnsortedId, "改名", LibraryCategory.Mixed));
        Assert.Throws<InvalidOperationException>(() => store.DeleteLibrary(LibraryStore.UnsortedId));
        Assert.Equal("未分类", store.GetLibrary(LibraryStore.UnsortedId)!.Name);
    }

    [Fact]
    public void The_unsorted_library_takes_videos_and_media_without_groups_and_anything_can_leave_it()
    {
        var store = new LibraryStore(_db.Database);
        var lib = store.CreateLibrary("电影", LibraryCategory.Video);
        var box = store.CreateItem(ItemRecord.New(lib.Id, null, ItemKind.Collection, "合集") with { SortOrder = -1 });
        var video = store.CreateItem(ItemRecord.New(lib.Id, box.Id, ItemKind.Video, "片") with { SortOrder = -1 });
        var inner = store.CreateItem(ItemRecord.New(lib.Id, null, ItemKind.Video, "另一部") with { SortOrder = -1 });

        var season = store.CreateItem(ItemRecord.New(lib.Id, box.Id, ItemKind.Session, "季") with { SortOrder = -1 });
        Assert.Throws<InvalidOperationException>(() => store.MoveItem(box.Id, LibraryStore.UnsortedId, null, 0));       // has a group
        Assert.Throws<InvalidOperationException>(() => store.MoveItem(season.Id, LibraryStore.UnsortedId, null, 0));
        Assert.Throws<InvalidOperationException>(() => store.MoveItem(video.Id, LibraryStore.UnsortedId, box.Id, 0));    // a media of another library
        Assert.Empty(Unsorted(store));
        store.DeleteItem(season.Id);

        // A media takes its videos along, both ways, and stays at the top.
        store.MoveItem(box.Id, LibraryStore.UnsortedId, null, 0);
        Assert.Equal(new[] { box.Id, video.Id }.Order(), Unsorted(store).Select(i => i.Id).Order());
        var other = store.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Collection, "又一个") with { SortOrder = -1 });
        Assert.Throws<InvalidOperationException>(() => store.MoveItem(other.Id, LibraryStore.UnsortedId, box.Id, 0));
        store.MoveItem(inner.Id, LibraryStore.UnsortedId, other.Id, 0);
        Assert.Equal(other.Id, store.GetItem(inner.Id)!.ParentId);
        store.MoveItem(inner.Id, lib.Id, null, 0);
        store.DeleteItem(other.Id);
        store.MoveItem(box.Id, lib.Id, null, 0);
        Assert.Equal((lib.Id, box.Id), (store.GetItem(video.Id)!.LibraryId, store.GetItem(video.Id)!.ParentId));
        Assert.Empty(Unsorted(store));

        store.MoveItem(video.Id, LibraryStore.UnsortedId, null, 0);
        Assert.Equal([video.Id], Unsorted(store).Select(i => i.Id));
        Assert.Equal(LibraryStore.UnsortedId, store.GetItem(video.Id)!.LibraryId);

        store.MoveItem(video.Id, lib.Id, box.Id, 0);   // leaving is unrestricted
        Assert.Empty(Unsorted(store));
        store.MoveItem(inner.Id, lib.Id, box.Id, 1);
        Assert.Equal(box.Id, store.GetItem(inner.Id)!.ParentId);
    }

    [Fact]
    public async Task Unsorted_videos_are_put_into_a_media_there_but_never_into_a_group()
    {
        var (service, _) = Service();
        var store = service.Store;
        var sha = _db.AddVideo();
        store.EnsureUnsorted(sha, "片.mkv");
        MediaFile[] files = [new(sha, "片.mkv", "video/x-matroska")];

        var added = await service.AddWorkAsync(LibraryStore.UnsortedId, null, new ScrapedMetadata("", "媒体"), files);
        Assert.Equal([(ItemKind.Collection, (string?)null), (ItemKind.Video, added.Root.Id)], Unsorted(store).OrderBy(i => i.Kind).Select(i => (i.Kind, i.ParentId)));

        Assert.Throws<InvalidOperationException>(() => store.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, added.Root.Id, ItemKind.Session, "季")));
        Assert.Throws<InvalidOperationException>(() => store.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Session, "季")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddSeriesAsync(LibraryStore.UnsortedId, null, new ScrapedMetadata("", "剧"),
            [new EpisodeFile(files[0], 1, 1)]));
        Assert.Equal(2, Unsorted(store).Count);
    }

    [Fact]
    public void Deleting_a_tree_is_final_and_takes_its_videos_out_of_the_catalog()
    {
        var store = new LibraryStore(_db.Database);
        var lib = store.CreateLibrary("剧集", LibraryCategory.Video);
        var box = store.CreateItem(ItemRecord.New(lib.Id, null, ItemKind.Collection, "系列") with { SortOrder = -1 });
        var season = store.CreateItem(ItemRecord.New(lib.Id, box.Id, ItemKind.Session, "第 1 季") with { SortOrder = -1 });
        var done = _db.AddVideo();
        var notYet = _db.AddVideo();
        var shared = _db.AddVideo();
        Transcoded(done);
        Transcoded(shared);
        store.CreateItems(
        [
            (ItemRecord.New(lib.Id, season.Id, ItemKind.Video, "已转码") with { SortOrder = -1 }, done),
            (ItemRecord.New(lib.Id, season.Id, ItemKind.Video, "未转码") with { SortOrder = -1 }, notYet),
            (ItemRecord.New(lib.Id, season.Id, ItemKind.Video, "共用") with { SortOrder = -1 }, shared),
        ]);
        // The shared file is also used by an item that stays.
        var keep = store.CreateLibrary("保留", LibraryCategory.Video);
        store.CreateItems([(ItemRecord.New(keep.Id, null, ItemKind.Video, "留下") with { SortOrder = -1 }, shared)]);

        var publisher = new CatalogPublisher(_db.Database, new JsonSettings<PipelineSettings>($"test-pipeline-{Guid.NewGuid():N}.json"));
        HashSet<string> Published() => publisher.LoadEntries(publisher.LoadLibraries()).Select(e => e.Sha256).ToHashSet();
        Assert.Equal(new HashSet<string> { done, shared }, Published());

        store.DeleteItem(box.Id);

        Assert.Equal([shared], Published());
        Assert.Empty(Unsorted(store));
        Assert.DoesNotContain(store.ListFiles(), f => f.Sha256 == done || f.Sha256 == notYet);
        Assert.Single(store.ListFiles(), f => f.Sha256 == shared);    // still used elsewhere: not duplicated
        Assert.Null(store.GetItem(season.Id));
    }

    [Fact]
    public void The_streaming_storage_comes_from_the_item_or_the_nearest_ancestor_that_sets_one()
    {
        var store = new LibraryStore(_db.Database);
        var lib = store.CreateLibrary("剧集", LibraryCategory.Video);
        var box = store.CreateItem(ItemRecord.New(lib.Id, null, ItemKind.Collection, "系列") with { SortOrder = -1 });
        var season = store.CreateItem(ItemRecord.New(lib.Id, box.Id, ItemKind.Session, "第 1 季") with { SortOrder = -1 });
        var sha = _db.AddVideo();
        var video = store.CreateItems([(ItemRecord.New(lib.Id, season.Id, ItemKind.Video, "e") with { SortOrder = -1 }, sha)])[0];
        Assert.Null(store.StreamingStorageFor(sha));

        store.SetStreamingStorage(box.Id, "s-media");
        Assert.Equal("s-media", store.StreamingStorageFor(sha));
        store.SetStreamingStorage(season.Id, "s-season");
        Assert.Equal("s-season", store.StreamingStorageFor(sha));
        store.SetStreamingStorage(video.Id, "s-video");
        Assert.Equal("s-video", store.StreamingStorageFor(sha));
        store.SetStreamingStorage(video.Id, null);
        store.SetStreamingStorage(season.Id, null);
        Assert.Equal("s-media", store.StreamingStorageFor(sha));
        Assert.Null(store.StreamingStorageFor(_db.AddVideo()));

        store.UpdateItem(store.GetItem(box.Id)! with { Name = "改名" });   // metadata edits keep these columns
        Assert.Equal("s-media", store.GetItem(box.Id)!.StreamingStorageId);
        store.SetNumber(season.Id, 3);
        Assert.Equal(3, store.GetItem(season.Id)!.Number);
    }

    [Fact]
    public void Chain_position_and_primary_item_follow_the_tree()
    {
        var store = new LibraryStore(_db.Database);
        var lib = store.CreateLibrary("剧集", LibraryCategory.Video);
        var box = store.CreateItem(ItemRecord.New(lib.Id, null, ItemKind.Collection, "系列") with { SortOrder = -1 });
        var a = _db.AddVideo();
        var b = _db.AddVideo();
        var items = store.CreateItems(
        [
            (ItemRecord.New(lib.Id, box.Id, ItemKind.Video, "甲") with { SortOrder = -1 }, a),
            (ItemRecord.New(lib.Id, box.Id, ItemKind.Video, "乙") with { SortOrder = -1 }, b),
        ]);
        Assert.Equal([items[1].Id, box.Id], store.Chain(items[1].Id).Select(i => i.Id));
        Assert.Equal([1, 2], items.Select(store.PositionOf));
        store.ReorderItems([items[1].Id, items[0].Id]);
        Assert.Equal(1, store.PositionOf(store.GetItem(items[1].Id)!));

        // A file in 未分类 and in a library belongs to the library item.
        var unsorted = store.CreateItems([(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Video, "散") with { SortOrder = -1 }, a)])[0];
        Assert.Equal(items[0].Id, store.PrimaryItemOf(a)!.Id);
        Assert.NotEqual(unsorted.Id, store.PrimaryItemOf(a)!.Id);
        Assert.Null(store.PrimaryItemOf(_db.AddVideo()));
    }

    private static TranscodeOutputRecord Output(string sha, string fileName) => new(sha, "job",
        JsonSerializer.Serialize(new
        {
            jobId = "j", sourceSha256 = sha, durationMs = 60_000,
            video = new[] { new { id = "720-h265", codec = "h265", width = 1280, height = 720, frameRate = 24.0, bitRate = 2_000_000L,
                peakBitRate = 3_000_000L, key = $"media/{sha}/video/720-h265.mp4", playlistKey = $"media/{sha}/video/720-h265.m3u8", codecs = (string?)null, size = 1 } },
            audio = Array.Empty<object>(), subtitles = Array.Empty<object>(), files = Array.Empty<object>(),
        }, ProtocolJson.Options), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), fileName);

    [Fact]
    public async Task Catalog_contains_libraries_items_and_scaled_images()
    {
        var (service, _) = Service();
        var library = service.Store.CreateLibrary("剧集", LibraryCategory.Video);
        var e1 = new MediaFile(_db.AddVideo(), "e1.mkv", "video/x-matroska");
        var e2 = new MediaFile(_db.AddVideo(), "e2.mkv", "video/x-matroska"); // not transcoded: left out
        var loose = _db.AddVideo(); // transcoded, in no library: 未分类
        var series = await service.AddSeriesAsync(library.Id, null, Series(), [new EpisodeFile(e1, 1, 1), new EpisodeFile(e2, 1, 2)]);

        // A photo inside the season and an empty collection that must not be published.
        var photoSha = service.Images.Import(Png(3000, 2000), imported: true, "p.png");
        var season = service.Store.ListChildren(library.Id, series.Root.Id)[0];
        service.Store.CreateItems([(ItemRecord.New(library.Id, season.Id, ItemKind.Image, "剧照") with { SortOrder = -1 }, photoSha)]);
        service.Store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Collection, "空合集") with { SortOrder = -1 });

        var entries = CatalogWriter.EntriesFrom([Output(e1.Sha256, "e1.mkv"), Output(loose, "Loose.mkv")], _ => []);
        var path = Path.Combine(_db.Directory, "catalog.db");
        var publisher = new CatalogPublisher(_db.Database, new JsonSettings<PipelineSettings>($"test-pipeline-{Guid.NewGuid():N}.json"));
        CatalogWriter.Write(path, entries, 1, DateTimeOffset.UtcNow, null, publisher.LoadLibraries());
        // Twice: ids must not change between publishes.
        var path2 = Path.Combine(_db.Directory, "catalog2.db");
        CatalogWriter.Write(path2, entries, 2, DateTimeOffset.UtcNow, null, publisher.LoadLibraries());

        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        Assert.Contains("剧集", (string)Scalar(c, "SELECT group_concat(Name, ',') FROM (SELECT Name FROM Library ORDER BY SortOrder)")!);
        Assert.Equal("Collection:绝命毒师,Image:剧照,Session:第 1 季,Video:试播集",
            Scalar(c, $"SELECT group_concat(Kind || ':' || Name, ',') FROM (SELECT * FROM Item WHERE LibraryId = '{library.Id}' ORDER BY Kind)"));
        Assert.Equal(series.Root.Id, Scalar(c, "SELECT Id FROM Item WHERE Kind = 'Collection'"));
        Assert.Equal("[\"剧情\"]", Scalar(c, "SELECT Genres FROM Item WHERE Kind = 'Collection'"));
        Assert.Contains("\"name\":\"Bryan Cranston\"", (string)Scalar(c, "SELECT People FROM Item WHERE Kind = 'Collection'")!);
        Assert.Equal(e1.Sha256, Scalar(c, "SELECT m.SourceSha256 FROM Media m JOIN Item i ON i.Id = m.ItemId WHERE i.Name = '试播集'"));
        Assert.Equal("Loose", Scalar(c, "SELECT i.Name FROM Item i JOIN Library l ON l.Id = i.LibraryId WHERE l.Name = '未分类'"));

        // Episode still 1920×1080 → 1280×720 JPEG; poster 600×900 kept as is; photo 3000×2000 → 2560 wide.
        Assert.Equal("image/jpeg|1280|720", Scalar(c, "SELECT Mime || '|' || Width || '|' || Height FROM Image g JOIN ItemImage ii ON ii.ImageId = g.Id WHERE ii.Type = 'Thumb'"));
        Assert.Equal("image/png|600|900", Scalar(c, "SELECT Mime || '|' || Width || '|' || Height FROM Image g JOIN ItemImage ii ON ii.ImageId = g.Id JOIN Item i ON i.Id = ii.ItemId WHERE i.Kind = 'Collection'"));
        Assert.Equal(2560L, Scalar(c, "SELECT g.Width FROM Image g JOIN ItemImage ii ON ii.ImageId = g.Id JOIN Item i ON i.Id = ii.ItemId WHERE i.Kind = 'Image'"));
        Assert.Null(Scalar(c, "PRAGMA foreign_key_check"));

        using var c2 = new SqliteConnection($"Data Source={path2};Mode=ReadOnly;Pooling=False");
        c2.Open();
        Assert.Equal(Scalar(c, "SELECT group_concat(Id) FROM (SELECT Id FROM Item ORDER BY Id)"), Scalar(c2, "SELECT group_concat(Id) FROM (SELECT Id FROM Item ORDER BY Id)"));
        Assert.Equal(Scalar(c, "SELECT group_concat(Id) FROM (SELECT Id FROM Image ORDER BY Id)"), Scalar(c2, "SELECT group_concat(Id) FROM (SELECT Id FROM Image ORDER BY Id)"));
    }

    [Fact]
    public void Scaler_keeps_small_images_and_shrinks_large_ones()
    {
        var small = Png(100, 50);
        Assert.Same(small, ImageScaler.Scale(small, 1280)!.Data);
        var large = ImageScaler.Scale(Png(4000, 1000), 1280)!;
        Assert.Equal(("image/jpeg", 1280, 320), (large.Mime, large.Width, large.Height));
        Assert.Null(ImageScaler.Scale([1, 2, 3], 1280));
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
