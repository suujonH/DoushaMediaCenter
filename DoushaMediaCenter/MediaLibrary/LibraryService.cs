using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>A recorded file to put into a library; its MIME type decides Video, Image or Audio.</summary>
public sealed record MediaFile(string Sha256, string Name, string Mime)
{
    public ItemKind Kind => KindOf(Mime);

    public static ItemKind KindOf(string mime) =>
        mime.StartsWith("image/", StringComparison.Ordinal) ? ItemKind.Image
        : mime.StartsWith("audio/", StringComparison.Ordinal) ? ItemKind.Audio
        : ItemKind.Video;
}

/// <summary>The files under a library or item; those of 未分类 are the ones no other library has, filed or not.</summary>
public sealed record LibraryScope(IReadOnlySet<string> Files, bool AllBut = false)
{
    public bool Contains(string sha256) => Files.Contains(sha256) != AllBut;

    /// <param name="itemIds">The item chosen and everything under it; ignored for 未分类 as a whole.</param>
    public static LibraryScope Of(LibraryStore store, bool unsorted, IReadOnlySet<string> itemIds)
    {
        if (!unsorted)
            return new LibraryScope(store.ListFiles().Where(f => itemIds.Contains(f.ItemId)).Select(f => f.Sha256).ToHashSet());
        var filed = store.ListAllItems().Where(i => i.LibraryId != LibraryStore.UnsortedId).Select(i => i.Id).ToHashSet();
        return new LibraryScope(store.ListFiles().Where(f => filed.Contains(f.ItemId)).Select(f => f.Sha256).ToHashSet(), AllBut: true);
    }
}

/// <summary>A file of a series with the episode it is.</summary>
public sealed record EpisodeFile(MediaFile File, int Season, int Episode);

/// <summary>How the files of one work are stored.</summary>
public enum WorkShape
{
    /// <summary>One file: the item itself; several files: a Collection holding them.</summary>
    Auto,
    Collection,
    Session,
}

/// <param name="Root">The item that carries the metadata (the work, or the series).</param>
/// <param name="Warnings">Images that could not be downloaded and similar non-fatal problems.</param>
public sealed record AddResult(ItemRecord Root, IReadOnlyList<ItemRecord> Created, IReadOnlyList<string> Warnings);

/// <summary>What an item to be made gets, as shown to the user, instead of the sources' defaults.</summary>
/// <param name="Images">See <see cref="LibraryService.SetImagesAsync"/>.</param>
/// <param name="Edited">Changed by the user: an episode that only waited for its file takes it too.</param>
/// <param name="Extras">See <see cref="LibraryService.SetImagesAsync"/>.</param>
public sealed record ItemChoice(IReadOnlyList<ItemScrape> Sources, IReadOnlyDictionary<string, ItemFieldRecord> Fields,
    IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Images, bool Edited = false, ImageExtras? Extras = null);

/// <summary>
/// Libraries and scraping: the metadata providers, and turning scraped (or hand-entered) metadata plus files into
/// items with downloaded images. Used by the 媒体库 panel, 添加媒体 and other callers (MCP).
/// </summary>
public sealed class LibraryService
{
    private static readonly HttpClient Http = CreateHttp(TimeSpan.FromSeconds(30));

    /// <summary>A search on all MetaTube sites takes as long as the slowest of them.</summary>
    private static readonly HttpClient SlowHttp = CreateHttp(TimeSpan.FromSeconds(100));

    private readonly ResourceDatabase _database;
    private readonly JsonSettings<PipelineSettings> _settings;
    private readonly MetaTubeClient _metaTube;
    private readonly MetaTubeClient _metaTubeSearch;
    private readonly MetaTubeServer? _metaTubeServer;
    private readonly Lock _peopleLock = new();
    private readonly IReadOnlyList<IMetadataProvider> _builtIn;
    private IReadOnlyList<IMetadataProvider>? _metaTubeProviders;

    public LibraryService(ResourceDatabase database, JsonSettings<PipelineSettings> settings, HttpClient? http = null,
        MetaTubeServer? metaTube = null)
    {
        _database = database;
        _settings = settings;
        var slow = http ?? SlowHttp;
        http ??= Http;
        Store = new LibraryStore(database);
        Files = new FileStore(database);
        Scrapes = new ScrapeStore(database);
        Images = new ImageImporter(database, http);
        ScrapedImages = new ScrapedImages(Scrapes, Images, CurrentAddressAsync);
        _metaTubeServer = metaTube;
        var tmdb = new TmdbClient(http, () => settings.Value.Scraping);
        _metaTube = new MetaTubeClient(http, () => settings.Value.Scraping, metaTube);
        _metaTubeSearch = new MetaTubeClient(slow, () => settings.Value.Scraping, metaTube);
        PersonProviders = new Dictionary<string, IPersonProvider>
        {
            [TmdbPersonProvider.Provider] = new TmdbPersonProvider(tmdb),
            [MetaTubePersonProvider.Provider] = new MetaTubePersonProvider(_metaTube),
        };
        _builtIn = [new TmdbMovieProvider(tmdb), new TmdbSeriesProvider(tmdb)];
    }

    public LibraryStore Store { get; }

    public FileStore Files { get; }

    public ScrapeStore Scrapes { get; }

    public ImageImporter Images { get; }

    public ScrapedImages ScrapedImages { get; }

    /// <summary>By site, as in <see cref="PersonInfo.Ids"/>.</summary>
    internal IReadOnlyDictionary<string, IPersonProvider> PersonProviders { get; }

    /// <summary>Done when the people of all items saved so far are recorded.</summary>
    internal Task PeopleSaved { get; private set; } = Task.CompletedTask;

    /// <summary>Records the people of the sources in the background, one item after the other: most are the same in all episodes.</summary>
    internal void QueuePeople(IReadOnlyList<ItemScrape> sources)
    {
        lock (_peopleLock)
            PeopleSaved = SaveAsync(PeopleSaved);

        async Task SaveAsync(Task before)
        {
            await before;
            try
            {
                await Task.Run(() => new ItemMetadataService(this).SavePeopleAsync(sources, CancellationToken.None));
            }
            catch (Exception e)
            {
                Log.Warning("Scrape", $"People not saved: {e.Message}");
            }
        }
    }

    /// <summary>All MetaTube sites in one request.</summary>
    internal Task<IReadOnlyList<MetaTubeHit>> SearchMetaTubeAsync(string query, CancellationToken cancellationToken) =>
        _metaTubeSearch.SearchAllAsync(query, cancellationToken);

    /// <summary>What <see cref="ScrapeSearcher"/> found since the app started, by provider, words and language.</summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<(string Provider, string Query, string Language), List<SourceHit>> SearchResults { get; } = new();

    public ScrapeSettings Settings => _settings.Value.Scraping;

    /// <summary>TMDb providers and the MetaTube providers loaded so far (see <see cref="LoadProvidersAsync"/>).</summary>
    public IReadOnlyList<IMetadataProvider> Providers => [.. _builtIn, .. _metaTubeProviders ?? []];

    /// <summary>
    /// All providers, asking the MetaTube server for its provider list once (again after <see cref="ResetProviders"/>).
    /// A MetaTube server that is not set or not reachable just contributes nothing; the error is logged.
    /// </summary>
    public async Task<IReadOnlyList<IMetadataProvider>> LoadProvidersAsync(CancellationToken cancellationToken = default)
    {
        if (_metaTubeProviders == null && _metaTube.HasServer)
        {
            try
            {
                // The sites of the app's own server are known; it only starts for a request.
                var names = _metaTube.UsesLocal ? MetaTubeSites.All.Select(s => s.Name).ToList()
                    : await _metaTube.ListMovieProvidersAsync(cancellationToken);
                var wanted = Settings.MetaTubeProviders;
                _metaTubeProviders = names.Where(n => wanted.Count == 0 || wanted.Contains(n, StringComparer.OrdinalIgnoreCase))
                    .Select(n => (IMetadataProvider)new MetaTubeProvider(_metaTube, n)).ToList();
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
            {
                Log.Warning("Scrape", $"MetaTube provider list unavailable: {e.Message}");
            }
        }
        return Providers;
    }

    /// <summary>Forgets the MetaTube provider list, e.g. after the server setting changed.</summary>
    public void ResetProviders()
    {
        _metaTubeProviders = null;
        SearchResults.Clear();
    }

    /// <summary>Where a recorded picture is now; starts the app's own MetaTube server for one of its.</summary>
    private async Task<string> CurrentAddressAsync(string url, CancellationToken cancellationToken)
    {
        if (!url.StartsWith(ScrapedImages.MetaTubeScheme, StringComparison.Ordinal))
            return url;
        var server = Settings.MetaTubeUrl?.Trim().TrimEnd('/') is { Length: > 0 } set ? set
            : _metaTubeServer is { IsAvailable: true } own ? await own.EnsureStartedAsync(cancellationToken)
            : throw new InvalidOperationException("没有可用的 MetaTube");
        return server + url[ScrapedImages.MetaTubeScheme.Length..];
    }

    /// <summary>Names of the MetaTube server's movie providers (for settings).</summary>
    public Task<IReadOnlyList<string>> ListMetaTubeProvidersAsync(CancellationToken cancellationToken = default) =>
        _metaTube.ListMovieProvidersAsync(cancellationToken);

    /// <summary>A provider by key: "TmdbMovie", "TmdbSeries", "MetaTube:&lt;name&gt;" (works before loading the list).</summary>
    public IMetadataProvider? FindProvider(string key)
    {
        if (Providers.FirstOrDefault(p => p.Key == key) is { } known)
            return known;
        return key.StartsWith("MetaTube:", StringComparison.Ordinal) && key.Length > 9 ? new MetaTubeProvider(_metaTube, key[9..]) : null;
    }

    /// <summary>
    /// Adds one work (a movie, a video, a set of pictures…). With <see cref="WorkShape.Auto"/> a single file becomes
    /// one item carrying the metadata; several files go into a Collection that carries it, children named after
    /// their files.
    /// </summary>
    /// <param name="sources">Where the metadata came from; recorded with the item that carries it.</param>
    /// <param name="images">The pictures the user chose; null: the first of each type the metadata has.</param>
    public async Task<AddResult> AddWorkAsync(string libraryId, string? parentId, ScrapedMetadata metadata, IReadOnlyList<MediaFile> files,
        WorkShape shape = WorkShape.Auto, IProgress<string>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyList<FetchedSource>? sources = null, IReadOnlyList<ScrapedImage>? images = null)
    {
        var rows = new List<(ItemRecord, string?)>();
        ItemRecord root;
        // At the top of a library every work is a media; one holding a video directly is a movie.
        var bare = parentId != null || files[0].Kind != ItemKind.Video;
        if (shape == WorkShape.Auto && files.Count == 1 && !bare)
        {
            root = Apply(ItemRecord.New(libraryId, parentId, ItemKind.Collection, metadata.Title), metadata) with { SortOrder = -1 };
            rows.Add((root, null));
            rows.Add((ItemRecord.New(libraryId, root.Id, ItemKind.Video, metadata.Title), files[0].Sha256));
        }
        else if (shape == WorkShape.Auto && files.Count == 1)
        {
            root = Apply(ItemRecord.New(libraryId, parentId, files[0].Kind, metadata.Title), metadata) with { SortOrder = -1 };
            rows.Add((root, files[0].Sha256));
        }
        else
        {
            var kind = shape == WorkShape.Session ? ItemKind.Session : ItemKind.Collection;
            root = Apply(ItemRecord.New(libraryId, parentId, kind, metadata.Title), metadata) with { SortOrder = -1 };
            rows.Add((root, null));
            var order = 0;
            foreach (var file in files)
                rows.Add((ItemRecord.New(libraryId, root.Id, file.Kind, Path.GetFileNameWithoutExtension(file.Name)) with { SortOrder = order++ }, file.Sha256));
        }
        var created = Store.CreateItems(rows).ToList();
        created[0] = Record(created[0], (sources ?? []).Select(s => s.Scrape), metadata);
        var warnings = (await DownloadImagesAsync(created[0].Id, images ?? DefaultImages(metadata.ImageList), progress, cancellationToken)).ToList();
        await AddFrameImagesAsync(created, progress, cancellationToken);
        return new AddResult(created[0], created, warnings);
    }

    /// <summary>
    /// Adds episodes of a series: Collection (series) › Session (season, sort order = season number) › Video
    /// (episode, sort order = episode number). A series or season added before (same TMDb or other provider id) is
    /// reused, so later episodes join it. Released episodes without a file are added too and get theirs when it comes.
    /// Pictures and music among the files go into the series itself.
    /// </summary>
    /// <param name="sources">Where the metadata came from; recorded with every item made here, seasons and episodes with their part.</param>
    /// <param name="images">The pictures the user chose for the series; null: the first of each type the metadata has.</param>
    public async Task<AddResult> AddSeriesAsync(string libraryId, string? parentId, ScrapedMetadata series, IReadOnlyList<EpisodeFile> files,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default, IReadOnlyList<FetchedSource>? sources = null,
        IReadOnlyList<ScrapedImage>? images = null)
    {
        if (libraryId == LibraryStore.UnsortedId)
            throw new InvalidOperationException("「未分类」里不能有分组");
        // Only a collection that already holds seasons (or nothing) is a series; TMDb movie and TV ids overlap.
        var collection = FindSeries(libraryId, series);
        if (collection != null)
            return await AddEpisodesAsync(collection, series, files, [], [], progress, cancellationToken, sources);
        collection = Store.CreateItem(Apply(ItemRecord.New(libraryId, parentId, ItemKind.Collection, series.Title), series) with { SortOrder = -1 });
        collection = Record(collection, (sources ?? []).Select(s => s.Scrape), series);
        var warnings = await DownloadImagesAsync(collection.Id, images ?? DefaultImages(series.ImageList), progress, cancellationToken);
        return await AddEpisodesAsync(collection, series, files, [collection], [.. warnings], progress, cancellationToken, sources);
    }

    /// <summary>The series as a library already has it. Only a collection that holds seasons (or nothing) is one; TMDb movie and TV ids overlap.</summary>
    internal ItemRecord? FindSeries(string libraryId, ScrapedMetadata series) =>
        FindExisting(libraryId, series.ProviderIdMap, ItemKind.Collection, null,
            c => Store.ListChildren(libraryId, c.Id).All(child => child.Kind != ItemKind.Video));

    /// <summary>The season among the groups of a media: by the season's own provider id, its name, else its number; sort orders change when the user reorders.</summary>
    internal static ItemRecord? FindSeason(IEnumerable<ItemRecord> siblings, int number, ScrapedSeason? scraped)
    {
        var sessions = siblings.Where(i => i.Kind == ItemKind.Session).ToList();
        var name = NameOfSeason(number, scraped);
        return sessions.FirstOrDefault(i => scraped != null && SameIds(i, scraped.Metadata))
               ?? sessions.FirstOrDefault(i => i.Name == name)
               ?? sessions.FirstOrDefault(i => i.Number == number && (scraped == null || !scraped.Metadata.ProviderIdMap.Keys.Any(i.ProviderIds.ContainsKey)));
    }

    private static string NameOfSeason(int number, ScrapedSeason? scraped) =>
        string.IsNullOrWhiteSpace(scraped?.Metadata.Title) ? SeasonName(number) : scraped.Metadata.Title;

    /// <summary>The item takes what was chosen for it; returns it as it is then. Pictures that failed are added to the warnings.</summary>
    internal async Task<ItemRecord> TakeAsync(ItemRecord item, ItemChoice choice, List<string> warnings, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        new ItemMetadataService(this).Save(item.Id, choice.Sources, choice.Fields);
        warnings.AddRange(await SetImagesAsync(item.Id, choice.Images, progress, cancellationToken, choice.Extras));
        return Store.GetItem(item.Id) ?? item;
    }

    /// <summary>Records where a new item's metadata came from; returns the item as it is then.</summary>
    private ItemRecord Record(ItemRecord item, IEnumerable<ItemScrape?> sources, ScrapedMetadata? metadata)
    {
        var scrapes = sources.OfType<ItemScrape>().ToList();
        if (scrapes.Count == 0)
            return item;
        var service = new ItemMetadataService(this);
        service.Save(item.Id, scrapes, service.FieldsOf(MetaFields.LevelOf(item.Kind), scrapes, metadata));
        return Store.GetItem(item.Id) ?? item;
    }

    /// <summary>
    /// 更新分集: asks TMDb for the series' episodes again and adds the missing ones. Files in 未分类 named after the series
    /// and an episode that has none go to that episode.
    /// </summary>
    public async Task<AddResult> UpdateEpisodesAsync(ItemRecord series, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!series.ProviderIds.TryGetValue("Tmdb", out var id) || FindProvider("TmdbSeries") is not { } provider)
            throw new InvalidOperationException("这个媒体没有 TMDb 编号");
        progress?.Report($"正在从 {provider.Name} 获取…");
        var metadata = await provider.GetByIdAsync(id, cancellationToken);
        return await UpdateEpisodesAsync(series, metadata, progress, cancellationToken, [ScrapeSearcher.ToSource(provider.Key, metadata)]);
    }

    internal async Task<AddResult> UpdateEpisodesAsync(ItemRecord series, ScrapedMetadata metadata, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, IReadOnlyList<FetchedSource>? sources = null)
    {
        var titles = new[] { series.Name, metadata.Title, metadata.OriginalTitle }.OfType<string>()
            .Where(t => t.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var held = Store.ListFiles().Where(f => f.Role == LibraryStore.SourceRole).ToDictionary(f => f.ItemId, f => f.Sha256);
        var filled = Store.ListItems(series.LibraryId).Where(i => held.ContainsKey(i.Id)).ToList();
        var files = new List<EpisodeFile>();
        foreach (var item in Store.ListChildren(LibraryStore.UnsortedId, null))
        {
            // The name has lost its extension; the parser would take the part behind the last dot for one.
            var name = item.Name + ".mkv";
            var parsed = MediaNameParser.Parse(name);
            if (!held.TryGetValue(item.Id, out var sha) || !titles.Contains(parsed.Title) || parsed.Episode is not { } number)
                continue;
            var episode = metadata.Seasons?.FirstOrDefault(s => s.Number == (parsed.Season ?? 1))?.Episodes.FirstOrDefault(e => e.Number == number);
            if (episode == null || filled.Any(i => SameIds(i, episode.Metadata)) || files.Any(f => (f.Season, f.Episode) == (episode.Season, number)))
                continue;
            files.Add(new EpisodeFile(new MediaFile(sha, name, "video/x-matroska"), parsed.Season ?? 1, number));
        }
        return await AddEpisodesAsync(series, metadata, files, [], [], progress, cancellationToken, sources);
    }

    /// <summary>
    /// Episodes shown although there is no file: those released so far. Specials (season 0) only come with their files.
    /// </summary>
    public static IReadOnlyList<ScrapedEpisode> Released(ScrapedMetadata series)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var seasons = (series.Seasons ?? []).Where(s => s.Number > 0).ToList();
        // An episode without a date is one merely announced, unless the source knows no dates at all.
        var dated = seasons.Any(s => s.Episodes.Any(e => e.Metadata.PremiereDate != null));
        return seasons.SelectMany(s => s.Episodes
            .Where(e => e.Metadata.PremiereDate is { } date ? date <= today
                : !dated || s.Episodes.Any(o => o.Metadata.PremiereDate <= today))
            .Select(e => e with { Season = s.Number })).ToList();
    }

    /// <summary>A site both have an id of says so, and none says otherwise; either may know more sites than the other.</summary>
    internal static bool SameIds(ItemRecord item, ScrapedMetadata metadata)
    {
        var shared = metadata.ProviderIdMap.Where(p => item.ProviderIds.ContainsKey(p.Key)).ToList();
        return shared.Count > 0 && shared.All(p => item.ProviderIds[p.Key] == p.Value);
    }

    /// <param name="choose">What the user set for a season (no episode), episode (no file) or file (by its hash); null for the defaults.</param>
    /// <param name="into">All files go right into this item, whatever their season, and episodes without a file are left out.</param>
    internal async Task<AddResult> AddEpisodesAsync(ItemRecord collection, ScrapedMetadata series, IReadOnlyList<EpisodeFile> files,
        List<ItemRecord> created, List<string> warnings, IProgress<string>? progress, CancellationToken cancellationToken,
        IReadOnlyList<FetchedSource>? sources, Func<int, int?, string?, ItemChoice?>? choose = null, ItemRecord? into = null)
    {
        sources ??= [];
        var libraryId = collection.LibraryId;
        var existing = Store.ListItems(libraryId);
        var wanted = files.Where(f => f.File.Kind == ItemKind.Video).Select(f => (f.Season, f.Episode, File: (MediaFile?)f.File)).ToList();
        if (into == null)
            wanted.AddRange(Released(series).Where(e => !wanted.Any(w => (w.Season, w.Episode) == (e.Season, e.Number)))
                .Select(e => (e.Season, e.Number, (MediaFile?)null)).ToList());
        foreach (var group in wanted.GroupBy(f => f.Season).OrderBy(g => g.Key))
        {
            var seasonData = series.Seasons?.FirstOrDefault(s => s.Number == group.Key);
            var session = into ?? FindSeason(existing.Where(i => i.ParentId == collection.Id), group.Key, seasonData);
            if (session == null)
            {
                var meta = seasonData?.Metadata ?? new ScrapedMetadata("", SeasonName(group.Key));
                session = Store.CreateItem(Apply(ItemRecord.New(libraryId, collection.Id, ItemKind.Session, NameOfSeason(group.Key, seasonData)), meta)
                    with { SortOrder = group.Key, Number = group.Key });
                if (choose?.Invoke(group.Key, null, null) is { } chosen)
                {
                    session = await TakeAsync(session, chosen, warnings, progress, cancellationToken);
                }
                else
                {
                    session = Record(session, sources.Select(s => ScrapeSearcher.SeasonOf(s, group.Key)), seasonData?.Metadata);
                    warnings.AddRange(await DownloadImagesAsync(session.Id, DefaultImages(meta.ImageList), progress, cancellationToken));
                }
                created.Add(session);
            }
            var children = Store.ListChildren(libraryId, session.Id).ToList();
            foreach (var file in group.OrderBy(f => f.Episode))
            {
                var choice = choose?.Invoke(group.Key, file.Episode, file.File?.Sha256);
                var scraped = seasonData?.Episodes.FirstOrDefault(e => e.Number == file.Episode)?.Metadata;
                var episode = scraped ?? new ScrapedMetadata("", $"第 {file.Episode} 集");
                var name = string.IsNullOrWhiteSpace(episode.Title) ? $"第 {file.Episode} 集" : episode.Title;
                var known = children.Where(c => c.Kind == ItemKind.Video).ToList();
                known = known.Where(c => SameIds(c, episode)).ToList() is { Count: > 0 } same ? same : known.Where(c => c.Name == name).ToList();
                if (file.File == null && known.Count > 0)
                    continue;
                if (file.File != null && known.FirstOrDefault(c => Store.GetSource(c.Id) == null) is { } waiting)
                {
                    Store.AttachSource(waiting.Id, file.File.Sha256);
                    if (choice is { Edited: true })
                        await TakeAsync(waiting, choice, warnings, progress, cancellationToken);
                    await AddFrameImagesAsync([waiting], progress, cancellationToken);
                    continue;
                }
                var item = Create([(Apply(ItemRecord.New(libraryId, session.Id, ItemKind.Video, name), episode) with { SortOrder = file.Episode }, file.File?.Sha256)])[0];
                item = choice != null ? await TakeAsync(item, choice, warnings, progress, cancellationToken)
                    : Record(item, sources.Select(s => ScrapeSearcher.EpisodeOf(s, group.Key, file.Episode)), scraped);
                created.Add(item);
                // Behind the last episode with a lower number; the others keep the order the user gave them.
                var before = into is { Kind: ItemKind.Collection } ? children.Count - 1 : children.FindLastIndex(c => NumberOf(c) is { } n && n <= file.Episode);
                children.Insert(before >= 0 ? before + 1
                    : children.FindIndex(c => NumberOf(c) > file.Episode) is >= 0 and var after ? after : children.Count, item);
                progress?.Report($"已添加 {name}");
                if (choice == null)
                    warnings.AddRange(await DownloadImagesAsync(item.Id, DefaultImages(episode.ImageList), progress, cancellationToken));
            }
            var order = children.Select(c => c.Id).ToList();
            if (!Store.ListChildren(libraryId, session.Id).Select(c => c.Id).SequenceEqual(order))
                Store.ReorderItems(order);

            int? NumberOf(ItemRecord item) =>
                seasonData?.Episodes.FirstOrDefault(e => SameIds(item, e.Metadata))?.Number
                ?? group.FirstOrDefault(g => item.Name == $"第 {g.Episode} 集", (0, 0, null)) switch { (_, > 0 and var n, _) => n, _ => null };
        }
        foreach (var other in files.Where(f => f.File.Kind != ItemKind.Video))
        {
            var item = Create([(ItemRecord.New(libraryId, (into ?? collection).Id, other.File.Kind,
                Path.GetFileNameWithoutExtension(other.File.Name)) with { SortOrder = -1 }, other.File.Sha256)])[0];
            created.Add(choose?.Invoke(other.Season, other.Episode, other.File.Sha256) is { } choice
                ? await TakeAsync(item, choice, warnings, progress, cancellationToken) : item);
        }
        await AddFrameImagesAsync(created, progress, cancellationToken);
        return new AddResult(collection, created, warnings);
    }

    /// <summary>Like <see cref="LibraryStore.CreateItems"/>; in 未分类 too a file leaves the place it had there.</summary>
    internal IReadOnlyList<ItemRecord> Create(IReadOnlyList<(ItemRecord Item, string? Sha256)> rows)
    {
        var items = Store.CreateItems(rows);
        foreach (var (item, sha) in rows.Where(r => r.Item.LibraryId == LibraryStore.UnsortedId))
            if (sha != null)
                Store.AttachSource(item.Id, sha);
        return items;
    }

    /// <summary>
    /// Pictures embedded in the item's video (its cover first), which the user may pick as images. They are referenced
    /// as they are; a picture the user uploads instead is not linked to the video.
    /// </summary>
    public IReadOnlyList<string> VideoPictures(string itemId) => Store.GetSource(itemId) is { } sha ? PicturesIn(sha) : [];

    /// <summary>Those of a recorded file.</summary>
    internal IReadOnlyList<string> PicturesIn(string sha)
    {
        var media = new MediaInfoStore(_database);
        var files = new FileStore(_database);
        var cover = media.CoverSha(sha);
        return new[] { cover }.Concat(files.ListChildren(sha, DerivationKind.Extract))
            .OfType<string>().Distinct().Where(p => Images.PathOf(p) is { } path && File.Exists(path)).ToList();
    }

    /// <summary>
    /// Gives each video without a Primary image its embedded cover, else its first frame (read from the local copy or
    /// the NAS archive). Best effort: a missing file or ffmpeg error only logs. The user can change it later.
    /// </summary>
    public async Task AddFrameImagesAsync(IEnumerable<ItemRecord> items, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        foreach (var item in items.Where(i => i.Kind == ItemKind.Video))
        {
            if (Store.ListImages(item.Id).Any(i => i.Type == ImageType.Primary) || Store.GetSource(item.Id) is not { } sha)
                continue;
            if (VideoPictures(item.Id) is [var cover, ..])
            {
                Store.SetImage(item.Id, ImageType.Primary, 0, cover);
                continue;
            }
            var (path, _) = LocateVideo(sha);
            if (path == null)
                continue;
            var output = Path.Combine(Path.GetTempPath(), $"dmc-frame-{Guid.NewGuid():N}.jpg");
            try
            {
                progress?.Report($"截取画面：{item.Name}");
                await Library.Ffmpeg.GrabFrameAsync(path, 0, output, cancellationToken);
                var image = Images.Import(await File.ReadAllBytesAsync(output, cancellationToken), imported: false, output);
                Store.SetImage(item.Id, ImageType.Primary, 0, image);
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or System.ComponentModel.Win32Exception)
            {
                Log.Warning("Library", $"No frame image for {item.Name}: {e.Message}");
            }
            finally
            {
                File.Delete(output);
            }
        }
    }

    /// <summary>
    /// The 未分类 video made for a file that is in no item (added, or its transcode completed) gets its default poster like
    /// any video added to a library. Best effort; never throws.
    /// </summary>
    public async Task AddUnsortedImagesAsync(string sha256)
    {
        try
        {
            await AddFrameImagesAsync(Store.FindByFile(sha256).Where(i => i.LibraryId == LibraryStore.UnsortedId));
        }
        catch (Exception e)
        {
            Log.Warning("Library", $"No default image for {sha256[..Math.Min(12, sha256.Length)]}: {e.Message}");
        }
    }

    /// <summary>Finds a readable local copy of a recorded file; replaceable so callers (tests) can supply paths.</summary>
    public Func<string, string?> LocateLocal { get; set; } = Library.LocalPaths.Find;

    /// <summary>The local path of the recorded video (null when there is none) and its duration in ms.</summary>
    private (string? Path, long DurationMs) LocateVideo(string sha256)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT Duration FROM MediaInfo WHERE Sha256 = $sha)";
        command.Parameters.AddWithValue("$sha", sha256);
        using var reader = command.ExecuteReader();
        reader.Read();
        var duration = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
        return (LocateLocal(sha256), duration);
    }

    /// <summary>The pictures an item gets when nobody chose: the first of each type. The sources list hundreds.</summary>
    public static IReadOnlyList<ScrapedImage> DefaultImages(IReadOnlyList<ScrapedImage> images) =>
        images.DistinctBy(i => i.Type).ToList();

    /// <summary>Downloads the images and links them to the item (replacing those of the same type and ordinal).</summary>
    public async Task<IReadOnlyList<string>> DownloadImagesAsync(string itemId, IReadOnlyList<ScrapedImage> images, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        foreach (var group in images.GroupBy(i => i.Type))
        {
            var ordinal = 0;
            foreach (var image in group)
            {
                try
                {
                    progress?.Report($"下载图片 {image.Type}…");
                    await ScrapedImages.GetAsync(image.Url, cancellationToken);
                    Store.SetImage(itemId, image.Type, ordinal++, ScrapedImages.Use(image.Url));
                }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException or InvalidDataException or IOException
                                              || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    warnings.Add($"图片下载失败：{image.Url}（{e.Message}）");
                    Log.Warning("Scrape", $"Image download failed for {image.Url}: {e.Message}");
                }
            }
        }
        return warnings;
    }

    internal (int Width, int Height)? ImageSize(string sha256) => new MediaInfoStore(_database).GetImageSize(sha256);

    /// <summary>Marks a picture of the user's own among the keys of <see cref="SetImagesAsync"/>; its path follows.</summary>
    internal const string FilePrefix = "file:";

    /// <summary>
    /// The item has exactly these pictures. Each is named by its address (downloaded if needed), by "file:" and a path, or by
    /// the SHA-256 of a recorded one. Returns one line per picture that could not be had.
    /// </summary>
    /// <param name="extras">Null leaves the item's uploads, and the sizes of pictures it keeps, as they are.</param>
    public async Task<IReadOnlyList<string>> SetImagesAsync(string itemId, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default, ImageExtras? extras = null)
    {
        var warnings = new List<string>();
        var now = Store.ListImages(itemId).ToLookup(i => i.Type);
        foreach (var type in Enum.GetValues<ImageType>())
        {
            var wanted = new List<(string Sha256, int? Side)>();
            var old = now[type].OrderBy(i => i.Ordinal).ToList();
            foreach (var key in images.GetValueOrDefault(type) ?? [])
            {
                if (await RecordAsync(key) is { } sha && wanted.All(w => w.Sha256 != sha))
                    wanted.Add((sha, extras == null ? old.FirstOrDefault(o => o.Sha256 == sha)?.Side : extras.Sides.TryGetValue((type, key), out var side) ? side : null));
            }
            // A picture that failed does not take away the one there.
            if (wanted.Count == 0 && images.GetValueOrDefault(type) is { Count: > 0 })
                continue;
            if (old.Select(i => (i.Sha256, i.Side)).SequenceEqual(wanted))
                continue;
            // Gaps in the numbering: start over.
            var keep = old.Select((image, i) => image.Ordinal == i).All(ok => ok) ? wanted.Count : 0;
            foreach (var image in old.Skip(keep).Reverse())
                Store.RemoveImage(itemId, type, image.Ordinal);
            for (var i = 0; i < wanted.Count; i++)
                Store.SetImage(itemId, type, i, wanted[i].Sha256, wanted[i].Side);
        }
        if (extras != null)
        {
            var uploads = new List<(ImageType, string)>();
            foreach (var (type, keys) in extras.Uploads)
                foreach (var key in keys)
                    if (await RecordAsync(key) is { } sha)
                        uploads.Add((type, sha));
            Store.SetUploads(itemId, uploads);
        }
        return warnings;

        async Task<string?> RecordAsync(string key)
        {
            try
            {
                return await RecordImageAsync(key, progress, cancellationToken);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException
                                          || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                var warning = $"图片没有保存：{key}（{e.Message}）";
                if (!warnings.Contains(warning))
                    warnings.Add(warning);
                Log.Warning("Scrape", $"Image {key} not saved: {e.Message}");
                return null;
            }
        }
    }

    /// <summary>The sizes and uploads of an item as they are stored. A picture of the user's own that is in use counts as uploaded.</summary>
    internal ImageExtras ExtrasOf(string itemId)
    {
        var images = Store.ListImages(itemId);
        var own = VideoPictures(itemId);
        return new ImageExtras(images.Where(i => i.Side != null).DistinctBy(i => (i.Type, i.Sha256)).ToDictionary(i => (i.Type, i.Sha256), i => i.Side!.Value),
            Store.ListUploads(itemId).Concat(images.Where(i => Files.IsImported(i.Sha256) && !own.Contains(i.Sha256)).Select(i => (i.Type, i.Sha256))).Distinct()
                .GroupBy(u => u.Item1).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(u => u.Item2).ToList()));
    }

    private async Task<string> RecordImageAsync(string key, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (key.StartsWith(FilePrefix, StringComparison.Ordinal))
            return await Images.ImportFileAsync(key[FilePrefix.Length..], cancellationToken);
        if (!key.Contains(':'))
            return key;
        progress?.Report("下载图片…");
        await ScrapedImages.GetAsync(key, cancellationToken);
        return ScrapedImages.Use(key);
    }

    /// <summary>The item with the scraped metadata's fields (name included); library, parent and order stay.</summary>
    public static ItemRecord Apply(ItemRecord item, ScrapedMetadata m) => item with
    {
        Name = string.IsNullOrWhiteSpace(m.Title) ? item.Name : m.Title.Trim(),
        Overview = m.Overview,
        Year = m.Year ?? m.PremiereDate?.Year,
        PremiereDate = m.PremiereDate is { } date ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
        OfficialRating = m.OfficialRating,
        CommunityRating = m.CommunityRating,
        Genres = m.GenreList,
        Studios = m.StudioList,
        People = m.PeopleList,
        ProviderIds = m.ProviderIdMap,
    };

    /// <summary>The item's metadata as editable scraped metadata (no images).</summary>
    public static ScrapedMetadata ToMetadata(ItemRecord item) => new(item.Id, item.Name, null, item.Overview, item.Year,
        item.PremiereDate is { } p ? DateOnly.FromDateTime(p.UtcDateTime) : null, item.OfficialRating, item.CommunityRating,
        item.Genres, item.Studios, item.People, item.ProviderIds);

    public static string SeasonName(int season) => season == 0 ? "特别篇" : $"第 {season} 季";

    private ItemRecord? FindExisting(string libraryId, IReadOnlyDictionary<string, string> providerIds, ItemKind kind, string? parentId,
        Func<ItemRecord, bool> accept)
    {
        foreach (var (provider, id) in providerIds)
        {
            var match = Store.FindByProviderId(provider, id)
                .FirstOrDefault(i => i.LibraryId == libraryId && i.Kind == kind && (parentId == null || i.ParentId == parentId) && accept(i));
            if (match != null)
                return match;
        }
        return null;
    }

    private static HttpClient CreateHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DoushaMediaCenter/1.0");
        return http;
    }
}
