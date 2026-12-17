using System.Net;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Tests;

/// <summary>添加媒体 without its window: steps, seasons and episodes of the files, and what is saved.</summary>
public sealed class AddPlanTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly LibraryService _service;
    private readonly LibraryRecord _library;

    public AddPlanTests()
    {
        _service = new LibraryService(_db.Database, new JsonSettings<PipelineSettings>($"test-pipeline-{Guid.NewGuid():N}.json"), new HttpClient(new Pictures()))
        {
            LocateLocal = _ => null,
        };
        _library = _service.Store.CreateLibrary("库", LibraryCategory.Video);
    }

    public void Dispose()
    {
        _service.PeopleSaved.Wait();
        _db.Dispose();
    }

    private sealed class Pictures : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.Contains("missing") ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(LibraryTests.Png(20 + request.RequestUri.AbsolutePath.Length, 30)) });
    }

    private AddFile File(string path, string mime = "video/x-matroska") => new(Path.GetFileName(path), path, mime, Task.FromResult<string?>(_db.AddVideo()));

    private static FetchedSource Film(string id, string title, params string[] pictures)
    {
        var metadata = new ScrapedMetadata(id, title, ProviderIds: new Dictionary<string, string> { ["Tmdb"] = id },
            Images: pictures.Select(p => new ScrapedImage(ImageType.Primary, $"https://x.test/{p}.png")).ToList());
        return new FetchedSource(new ItemScrape("TmdbMovie", id, null, DateTimeOffset.UnixEpoch, MetaFields.Values(metadata), metadata.ImageList, null), metadata);
    }

    private static FetchedSource Show(string id, params (int Season, int Episode)[] episodes)
    {
        var metadata = new ScrapedMetadata(id, "剧" + id, ProviderIds: new Dictionary<string, string> { ["Tmdb"] = id },
            Seasons: episodes.GroupBy(e => e.Season).Select(g => new ScrapedSeason(g.Key, new ScrapedMetadata("", $"季{g.Key}"),
                g.Select(e => new ScrapedEpisode(e.Season, e.Episode, new ScrapedMetadata("", $"集{e.Season}-{e.Episode}", PremiereDate: new DateOnly(2020, 1, 1)))).ToList())).ToList());
        return new FetchedSource(new ItemScrape("TmdbSeries", id, null, DateTimeOffset.UnixEpoch, MetaFields.Values(metadata), [], null), metadata);
    }

    private AddPlan Scraped(bool series, string? parentId = null, string? libraryId = null, params FetchedSource[] sources)
    {
        var plan = new AddPlan(_service, libraryId ?? _library.Id, parentId, scraped: true);
        plan.SetSources(sources, series);
        return plan;
    }

    private static Dictionary<string, ItemFieldRecord> With(AddNode node, string field, string value) =>
        new(node.Fields) { [field] = new ItemFieldRecord(field, value, ScrapeStore.Manual) };

    private IReadOnlyList<ItemRecord> Children(string? parentId, string? libraryId = null) => _service.Store.ListChildren(libraryId ?? _library.Id, parentId);

    [Fact]
    public async Task A_film_has_no_groups_and_takes_the_majority_the_edits_and_the_first_picture()
    {
        var plan = Scraped(false, sources: [Film("1", "甲", "a", "b"), Film("2", "乙", "c"), Film("3", "乙")]);
        Assert.Equal("请添加文件", plan.Problem);
        plan.AddFiles([File(@"D:\片\a.mkv")]);
        Assert.Null(plan.Problem);
        Assert.Equal([AddStep.Media, AddStep.Videos], plan.Steps);
        Assert.Equal("乙", plan.MediaNode!.Title);
        Assert.Equal(["https://x.test/a.png"], plan.MediaNode.Images[ImageType.Primary]);

        plan.Videos[0].SetFields(With(plan.Videos[0], MetaFields.Overview, "自己写的"));
        plan.MediaNode.SetImages(new Dictionary<ImageType, IReadOnlyList<string>> { [ImageType.Primary] = ["https://x.test/b.png"], [ImageType.Backdrop] = ["https://x.test/a.png", "https://x.test/missing.png"] });
        var result = await plan.SaveAsync(null, default);
        Assert.Single(result.Warnings);
        var media = Assert.Single(Children(null));
        Assert.Equal((ItemKind.Collection, "乙"), (media.Kind, media.Name));
        Assert.Equal(["TmdbMovie|1", "TmdbMovie|2", "TmdbMovie|3"], _service.Scrapes.ListScrapes(media.Id).Select(s => s.SourceKey));
        Assert.Equal([ImageType.Backdrop, ImageType.Primary], _service.Store.ListImages(media.Id).Select(i => i.Type));
        var video = Assert.Single(Children(media.Id));
        Assert.Equal(("乙", "自己写的"), (video.Name, video.Overview));
        Assert.Equal(plan.Files[0].Sha256, _service.Store.GetSource(video.Id));
    }

    [Fact]
    public void What_is_decided_for_a_film_holds_for_its_video_until_decided_there()
    {
        var plan = Scraped(false, sources: [Film("1", "甲", "a"), Film("2", "乙", "c")]);
        plan.AddFiles([File(@"D:\片\a.mkv")]);
        var (media, video) = (plan.MediaNode!, plan.Videos[0]);
        // The name, two numbers for one site, and the pictures.
        Assert.Equal((3, 3), (media.Conflicts, video.Conflicts));

        void Decide(AddNode node, string title, string source)
        {
            node.SetFields(new Dictionary<string, ItemFieldRecord>(node.Fields) { [MetaFields.Title] = new(MetaFields.Title, title, source) });
            node.Judged[MetaFields.Title] = FieldChoices.Tie(MetaFields.Find(MetaFields.Title)!, node.Sources.Select(s => s.Values).ToList())!;
        }
        Decide(media, "乙", "TmdbMovie|2");
        plan.CarryDecisions();
        Assert.Equal((2, 2, "乙"), (media.Conflicts, video.Conflicts, video.Title));
        Decide(media, "丙", ScrapeStore.Manual);
        plan.CarryDecisions();
        Assert.Equal("丙", video.Title);
        Decide(media, "丁", ScrapeStore.Manual);
        plan.CarryDecisions();
        Assert.Equal("丁", video.Title);
        Decide(video, "甲", "TmdbMovie|1");
        plan.CarryDecisions();
        Assert.Equal(("丁", "甲"), (media.Title, video.Title));
    }

    [Fact]
    public void Season_and_episode_come_from_the_name_the_folder_or_the_file_before()
    {
        var plan = Scraped(true, sources: [Show("7", (1, 1), (2, 1))]);
        plan.AddFiles([File(@"D:\剧\Season 2\03.mkv"), File(@"D:\剧\S03\剧 花絮.mkv"), File(@"D:\剧\剧.S01E04.mkv"), File(@"D:\剧\番外.mkv"), File(@"D:\剧\a.jpg", "image/jpeg")]);
        Assert.Equal([(2, 3), (3, 1), (1, 4), (1, 5), (1, 0)], plan.Files.Select(f => (f.Season, f.Episode)));
        Assert.Equal([4, 5, 3, 1, 0, 1, 1], plan.Videos.Select(v => v.Episode));  // by season; then the picture; then the episodes without a file
    }

    [Fact]
    public async Task A_series_goes_through_media_seasons_and_episodes_and_joins_the_one_there()
    {
        var plan = Scraped(true, sources: [Show("7", (1, 1), (1, 2), (2, 1)), Show("8", (1, 3))]);
        plan.AddFiles([File("剧.S01E02.mkv"), File("剧.S01E09.mkv")]);
        Assert.Equal([AddStep.Media, AddStep.Groups, AddStep.Videos], plan.Steps);
        Assert.Equal(["季1", "季2"], plan.Groups.Select(g => g.Title));
        Assert.Equal(["集1-2", "第 9 集", "集1-1", "集1-3", "集2-1"], plan.Videos.Select(v => v.Title));
        Assert.Equal(["7/S1E2"], plan.Videos[0].Sources.Select(s => s.ProviderId));

        // An edit stays with its file when that becomes another episode; what came from the source follows.
        plan.Videos[1].SetFields(With(plan.Videos[1], MetaFields.Overview, "记"));
        plan.Assign(plan.Files[1], 2, 1);
        Assert.Equal(["集1-2", "集2-1", "集1-1", "集1-3"], plan.Videos.Select(v => v.Title));
        Assert.Equal("记", plan.Videos[1].Fields[MetaFields.Overview].Value);
        Assert.Equal("2", plan.Videos[1].Fields[MetaFields.SeasonNumber].Value);
        plan.Groups[1].SetFields(With(plan.Groups[1], MetaFields.Title, "终季"));
        plan.Videos[3].SetFields(With(plan.Videos[3], MetaFields.Title, "改名"));

        await plan.SaveAsync(null, default);
        var media = Assert.Single(Children(null));
        var seasons = Children(media.Id);
        Assert.Equal([("季1", 1), ("终季", 2)], seasons.Select(s => (s.Name, s.Number!.Value)));
        Assert.Equal(["集1-1", "集1-2", "改名"], Children(seasons[0].Id).Select(e => e.Name));
        Assert.Equal((null, plan.Files[0].Sha256), (_service.Store.GetSource(Children(seasons[0].Id)[0].Id), _service.Store.GetSource(Children(seasons[0].Id)[1].Id)));
        Assert.Equal("记", Assert.Single(Children(seasons[1].Id)).Overview);
        Assert.Equal(["TmdbSeries|8/S1E3"], _service.Scrapes.ListScrapes(Children(seasons[0].Id)[2].Id).Select(s => s.SourceKey));

        // Later files of the series: nothing but the episode is left to do.
        var later = Scraped(true, sources: [Show("7", (1, 1), (1, 2), (2, 1))]);
        later.AddFiles([File("剧.S01E01.mkv")]);
        Assert.Equal(media.Id, later.Media!.Id);
        Assert.Equal([AddStep.Videos], later.Steps);
        later.Videos[0].SetFields(With(later.Videos[0], MetaFields.Overview, "补"));
        Assert.Single(later.Videos);
        await later.SaveAsync(null, default);
        var first = Children(seasons[0].Id)[0];
        Assert.Equal((later.Files[0].Sha256, "补"), (_service.Store.GetSource(first.Id), first.Overview));
        Assert.Equal(3, Children(seasons[0].Id).Count);
    }

    [Fact]
    public async Task Into_a_group_only_the_files_go_and_waiting_episodes_get_theirs()
    {
        var plan = Scraped(true, sources: [Show("7", (1, 1), (1, 2), (2, 1))]);
        await plan.SaveAsync(null, default);
        var media = Assert.Single(Children(null));
        var season = Children(media.Id)[1];
        var into = Scraped(true, season.Id, sources: [Show("7", (1, 1), (2, 1), (2, 2))]);
        into.AddFiles([File("2.mkv"), File("1.mkv")]);
        Assert.Equal([AddStep.Videos], into.Steps);
        Assert.Equal([(2, 1), (2, 2)], into.Videos.Select(v => (v.Season, v.Episode!.Value)));
        await into.SaveAsync(null, default);
        Assert.Equal(["集2-1", "集2-2"], Children(season.Id).Select(e => e.Name));
        Assert.All(Children(season.Id), e => Assert.NotNull(_service.Store.GetSource(e.Id)));
        Assert.Equal(2, Children(media.Id).Count);
    }

    [Fact]
    public async Task Unsorted_has_media_but_no_groups_and_a_file_is_there_once()
    {
        const string unsorted = LibraryStore.UnsortedId;
        var file = File("剧.S02E01.mkv");
        _service.Store.EnsureUnsorted(file.Sha256!, file.Name);
        var plan = Scraped(true, libraryId: unsorted, sources: [Show("7", (1, 1), (2, 1))]);
        plan.AddFiles([file, File("剧.S01E01.mkv")]);
        Assert.Equal([AddStep.Media, AddStep.Videos], plan.Steps);
        Assert.Equal(2, plan.Videos.Count);
        await plan.SaveAsync(null, default);
        var media = Assert.Single(Children(null, unsorted));
        var videos = Children(media.Id, unsorted);
        Assert.Equal(["集1-1", "集2-1"], videos.Select(e => e.Name));
        Assert.All(videos, v => Assert.Equal(ItemKind.Video, v.Kind));
        Assert.All(videos, v => Assert.Single(_service.Scrapes.ListScrapes(v.Id)));
        // The file is only there, no longer by itself.
        Assert.Equal(videos[1].Id, Assert.Single(_service.Store.FindByFile(file.Sha256!)).Id);
        Assert.Equal(3, _service.Store.ListItems(unsorted).Count);
        var later = Scraped(true, libraryId: unsorted, sources: [Show("7", (1, 1), (2, 1))]);
        Assert.Equal(media.Id, later.Media!.Id);
    }

    [Fact]
    public async Task Filing_takes_along_what_the_video_had_in_unsorted()
    {
        const string unsorted = LibraryStore.UnsortedId;
        var metadata = new ItemMetadataService(_service);
        var (bare, typed) = (File("甲.mkv"), File("乙.mkv"));
        _service.Store.EnsureUnsorted(bare.Sha256!, bare.Name);
        _service.Store.EnsureUnsorted(typed.Sha256!, typed.Name);
        var waiting = _service.Store.FindByFile(typed.Sha256!)[0];
        metadata.Save(waiting.Id, [Film("5", "旧来源").Scrape], metadata.Defaults(MetaLevel.Video, [Film("5", "旧来源").Scrape],
            new Dictionary<string, ItemFieldRecord> { [MetaFields.Overview] = new(MetaFields.Overview, "写过的", ScrapeStore.Manual) }, waiting));
        await _service.SetImagesAsync(waiting.Id, new Dictionary<ImageType, IReadOnlyList<string>> { [ImageType.Primary] = ["https://x.test/own.png"] });
        var own = _service.Store.ListImages(waiting.Id)[0].Sha256;

        // A name typed there gives way to the scraped one, but not to the file's.
        _service.Store.UpdateItem(_service.Store.GetItem(waiting.Id)! with { Name = "起的名字" });
        // The name a bare one has is only its file's.
        var first = Scraped(false, sources: [Film("1", "片一", "a")]);
        first.AddFiles([bare]);
        Assert.Equal(("片一", "片一"), (first.MediaNode!.Title, first.Videos[0].Title));
        await first.SaveAsync(null, default);

        var plan = Scraped(false, sources: [Film("2", "片二", "a")]);
        plan.AddFiles([typed]);
        Assert.Equal([own], plan.Videos[0].Images[ImageType.Primary]);
        Assert.Equal(("片二", "片二"), (plan.MediaNode!.Title, plan.Videos[0].Title));
        var byHand = new AddPlan(_service, _library.Id, null, scraped: false);
        byHand.AddFiles([typed]);
        Assert.Equal("起的名字", byHand.Videos[0].Title);
        await plan.SaveAsync(null, default);
        Assert.Empty(Children(null, unsorted));
        var media = Children(null)[1];
        var video = Assert.Single(Children(media.Id));
        Assert.Equal(("片二", "写过的", "写过的"), (media.Name, media.Overview, video.Overview));
        Assert.Equal(["2", "5"], _service.Scrapes.ListScrapes(video.Id).Select(s => s.ProviderId));
        Assert.Equal(own, Assert.Single(_service.Store.ListImages(video.Id)).Sha256);
    }

    [Fact]
    public async Task A_media_of_unsorted_is_filed_whole_and_leaves_nothing()
    {
        const string unsorted = LibraryStore.UnsortedId;
        var plan = new AddPlan(_service, unsorted, null, scraped: false);
        plan.AddFiles([File("甲.mkv"), File("乙.mkv")]);
        plan.MediaNode!.SetFields(With(plan.MediaNode, MetaFields.Title, "合辑"));
        await plan.SaveAsync(null, default);
        Assert.Single(Children(null, unsorted));
        var filing = new AddPlan(_service, _library.Id, null, scraped: false);
        filing.AddFiles(plan.Files);
        Assert.Equal("合辑", filing.MediaNode!.Title);
        await filing.SaveAsync(null, default);
        Assert.Empty(_service.Store.ListItems(unsorted));
        Assert.Equal(["甲", "乙"], Children(Assert.Single(Children(null)).Id).Select(v => v.Name));
    }

    [Fact]
    public async Task In_a_media_a_group_or_videos_can_be_asked_for()
    {
        var media = _service.Store.CreateItem(ItemRecord.New(_library.Id, null, ItemKind.Collection, "剧"));
        _service.Store.CreateItem(ItemRecord.New(_library.Id, media.Id, ItemKind.Session, "第 1 季") with { Number = 1 });
        AddPlan Plan(ItemKind add, bool scraped = false) => new(_service, _library.Id, media.Id, scraped, add: add);

        var group = Plan(ItemKind.Session);
        Assert.Equal([AddStep.Groups], group.Steps);
        group.AddFiles([File("花絮.mkv")]);
        Assert.Equal([AddStep.Groups, AddStep.Videos], group.Steps);
        Assert.Equal((AddStep.Groups, 2), (group.FirstStep, group.Groups[0].Season));

        var videos = Plan(ItemKind.Video);
        videos.AddFiles([File("剧.S01E05.mkv")]);
        Assert.Equal([AddStep.Videos], videos.Steps);
        await videos.SaveAsync(null, default);
        Assert.Equal(ItemKind.Video, Children(media.Id)[1].Kind);

        // Episodes of a season that is not there yet need it, but the videos come first.
        var series = Plan(ItemKind.Video, scraped: true);
        series.SetSources([Show("7", (3, 1))], true);
        series.AddFiles([File("剧.S03E01.mkv")]);
        Assert.Equal([AddStep.Groups, AddStep.Videos], series.Steps);
        Assert.Equal(AddStep.Videos, series.FirstStep);

        var film = Plan(ItemKind.Session, scraped: true);
        film.SetSources([Film("1", "剧场版")], false);
        film.AddFiles([File("剧场版.mkv")]);
        await film.SaveAsync(null, default);
        var made = Children(media.Id).Single(i => i.Name == "剧场版");
        Assert.Equal((ItemKind.Session, 2), (made.Kind, made.Number));
        Assert.Equal("剧场版", Assert.Single(Children(made.Id)).Name);
    }

    [Fact]
    public async Task By_hand_a_media_then_a_group_then_videos()
    {
        var plan = new AddPlan(_service, _library.Id, null, scraped: false);
        Assert.Equal([AddStep.Media], plan.Steps);
        Assert.Null(plan.Problem);
        Assert.Same(plan.MediaNode, plan.WithoutTitle);
        plan.AddFiles([File("相册.mkv")]);
        Assert.Equal([AddStep.Media, AddStep.Videos], plan.Steps);
        Assert.Equal(["相册", "相册"], [plan.MediaNode!.Title, plan.Videos[0].Title]);
        await plan.SaveAsync(null, default);
        var media = Assert.Single(Children(null));
        // It has no source; its values are nobody's until typed.
        Assert.Empty(_service.Scrapes.ListScrapes(media.Id));

        var group = new AddPlan(_service, _library.Id, media.Id, scraped: false);
        Assert.Equal([AddStep.Videos], group.Steps);
        Assert.NotNull(group.Problem);
        group.SetGrouped(true);
        Assert.Equal([AddStep.Groups], group.Steps);
        group.Groups[0].SetFields(With(group.Groups[0], MetaFields.Title, "花絮"));
        await group.SaveAsync(null, default);
        var made = Children(media.Id).Single(i => i.Kind == ItemKind.Session);
        Assert.Equal(("花絮", 1), (made.Name, made.Number));

        var videos = new AddPlan(_service, _library.Id, made.Id, scraped: false);
        Assert.False(videos.CanGroup);
        videos.AddFiles([File("甲.mkv"), File("乙.S01E01.mkv")]);
        Assert.Equal([AddStep.Videos], videos.Steps);
        await videos.SaveAsync(null, default);
        Assert.Equal(["甲", "乙.S01E01"], Children(made.Id).Select(v => v.Name));
    }

    [Fact]
    public async Task By_hand_files_with_episodes_are_grouped_by_season()
    {
        var plan = new AddPlan(_service, _library.Id, null, scraped: false);
        plan.AddFiles([File("剧.S01E01.mkv"), File("剧.S02E05.mkv")]);
        Assert.Equal([AddStep.Media, AddStep.Groups, AddStep.Videos], plan.Steps);
        Assert.Equal("剧", plan.MediaNode!.Title);
        await plan.SaveAsync(null, default);
        var media = Assert.Single(Children(null));
        Assert.Equal(["第 1 季", "第 2 季"], Children(media.Id).Select(s => s.Name));
        Assert.Equal("第 5 集", Assert.Single(Children(Children(media.Id)[1].Id)).Name);
        // The same season again is the group there.
        var more = new AddPlan(_service, _library.Id, media.Id, scraped: false);
        more.AddFiles([File("剧.S02E06.mkv")]);
        Assert.Equal([AddStep.Videos], more.Steps);
        await more.SaveAsync(null, default);
        Assert.Equal(["第 5 集", "第 6 集"], Children(Children(media.Id)[1].Id).Select(e => e.Name));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_stops_the_save_before_anything_is_made()
    {
        var plan = new AddPlan(_service, _library.Id, null, scraped: false);
        plan.AddFiles([new AddFile("a.mkv", "a.mkv", "video/x-matroska", Task.FromResult<string?>(null))]);
        Assert.Contains("a.mkv", plan.Problem);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.SaveAsync(null, default));
        Assert.Empty(Children(null));
    }

    [Fact]
    public async Task Setting_pictures_replaces_exactly_those_there()
    {
        var item = _service.Store.CreateItem(ItemRecord.New(_library.Id, null, ItemKind.Collection, "名"));
        Task Set(params (ImageType Type, string[] Keys)[] images) => _service.SetImagesAsync(item.Id, images.ToDictionary(i => i.Type, i => (IReadOnlyList<string>)i.Keys));
        string[] Now(ImageType type) => _service.Store.ListImages(item.Id).Where(i => i.Type == type).OrderBy(i => i.Ordinal).Select(i => i.Sha256).ToArray();
        var file = Path.Combine(_db.Directory, "own.png");
        System.IO.File.WriteAllBytes(file, LibraryTests.Png(7, 7));
        await Set((ImageType.Backdrop, ["https://x.test/a.png", "https://x.test/bb.png", "file:" + file]), (ImageType.Primary, ["https://x.test/a.png"]));
        var three = Now(ImageType.Backdrop);
        Assert.Equal(3, three.Length);
        await Set((ImageType.Backdrop, [three[2], three[0]]), (ImageType.Primary, ["https://x.test/missing.png"]));
        Assert.Equal([three[2], three[0]], Now(ImageType.Backdrop));
        Assert.Single(Now(ImageType.Primary));  // the new one failed: the old stays
        await Set();
        Assert.Empty(_service.Store.ListImages(item.Id));
    }

    [Fact]
    public async Task Sizes_and_uploads_are_kept_with_the_pictures()
    {
        var item = _service.Store.CreateItem(ItemRecord.New(_library.Id, null, ItemKind.Collection, "名"));
        var (one, two) = (Path.Combine(_db.Directory, "1.png"), Path.Combine(_db.Directory, "2.png"));
        System.IO.File.WriteAllBytes(one, LibraryTests.Png(7, 7));
        System.IO.File.WriteAllBytes(two, LibraryTests.Png(8, 8));
        var images = new Dictionary<ImageType, IReadOnlyList<string>> { [ImageType.Backdrop] = ["https://x.test/a.png", "file:" + two] };
        Assert.Empty(await _service.SetImagesAsync(item.Id, images, extras: new ImageExtras(
            new Dictionary<(ImageType, string), int> { [(ImageType.Backdrop, "file:" + two)] = 1920 },
            new Dictionary<ImageType, IReadOnlyList<string>> { [ImageType.Backdrop] = ["file:" + one, "file:" + two] })));
        var stored = _service.Store.ListImages(item.Id);
        Assert.Equal([null, 1920], stored.Select(i => i.Side));
        var extras = _service.ExtrasOf(item.Id);
        Assert.Equal(2, extras.Uploads[ImageType.Backdrop].Count);
        Assert.Equal(stored[1].Sha256, extras.Uploads[ImageType.Backdrop][1]);

        // The first one goes, the size stays with its picture; without extras nothing else changes.
        await _service.SetImagesAsync(item.Id, new Dictionary<ImageType, IReadOnlyList<string>> { [ImageType.Backdrop] = [stored[1].Sha256] });
        Assert.Equal((0, 1920), (_service.Store.ListImages(item.Id).Single().Ordinal, _service.Store.ListImages(item.Id).Single().Side));
        Assert.True(extras.Same(_service.ExtrasOf(item.Id)));
        await _service.SetImagesAsync(item.Id, new Dictionary<ImageType, IReadOnlyList<string>>(), extras: ImageExtras.None);
        Assert.True(ImageExtras.None.Same(_service.ExtrasOf(item.Id)));
    }

    [Fact]
    public void A_source_added_to_a_part_of_a_series_is_that_part()
    {
        var media = _service.Store.CreateItem(ItemRecord.New(_library.Id, null, ItemKind.Collection, "剧"));
        var group = _service.Store.CreateItem(ItemRecord.New(_library.Id, media.Id, ItemKind.Session, "季") with { Number = 2 });
        var video = _service.Store.CreateItem(ItemRecord.New(_library.Id, group.Id, ItemKind.Video, "剧 第 3 集"));
        var none = new Dictionary<string, ItemFieldRecord>();
        Assert.Equal((2, null), SourcePart.Of(_service.Store, group, [], none));
        Assert.Equal((2, 3), SourcePart.Of(_service.Store, video, [], none));
        Assert.Equal((2, 8), SourcePart.Of(_service.Store, video, [Film("7/S1E8", "x").Scrape], new Dictionary<string, ItemFieldRecord> { [MetaFields.SeasonNumber] = new(MetaFields.SeasonNumber, "2", null) }));
        var show = Show("7", (2, 3));
        Assert.Equal("7", SourcePart.For(show, ItemKind.Collection, null, null)!.ProviderId);
        Assert.Equal("7/S2", SourcePart.For(show, ItemKind.Session, 2, null)!.ProviderId);
        Assert.Equal("7/S2E3", SourcePart.For(show, ItemKind.Video, 2, 3)!.ProviderId);
        Assert.Null(SourcePart.For(show, ItemKind.Video, 2, 4));
        Assert.Equal("1", SourcePart.For(Film("1", "片"), ItemKind.Video, 2, 4)!.ProviderId);
    }
}
