using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views.Scrape;

internal enum AddStep
{
    Media,
    Groups,
    Videos,
}

/// <summary>What an item of 未分类 that is being filed has already; the item made instead of it takes it along.</summary>
/// <param name="Fields">Typed and chosen ones; what merely follows a source is worked out again.</param>
/// <param name="ImagesChosen">Its pictures go before those of new sources.</param>
internal sealed record Waiting(string Key, string ItemId, IReadOnlyList<ItemScrape> Sources, IReadOnlyList<ItemFieldRecord> Fields,
    IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Images, bool ImagesChosen, ImageExtras Extras)
{
    public static Waiting Of(LibraryService service, ItemRecord item, string? fileName)
    {
        var (level, sources, stored) = (MetaFields.LevelOf(item.Kind), service.Scrapes.ListScrapes(item.Id), service.Scrapes.ListFields(item.Id));
        var metadata = new ItemMetadataService(service);
        var follows = metadata.Defaults(level, sources, null, null);
        // Until somebody names it, it is called like its file.
        var bare = stored.Count == 0 && (item.Name == fileName || item.Name == Path.GetFileNameWithoutExtension(fileName));
        var fields = metadata.Defaults(level, sources, stored, item).Values
            .Where(f => follows.GetValueOrDefault(f.Field) != f && (f.Source != null || f.Removed) && !(bare && f.Field == MetaFields.Title)).ToList();
        var images = service.Store.ListImages(item.Id);
        return new Waiting($"{item.Id} {item.DateModified.Ticks} {string.Join(' ', images.Select(i => i.Sha256))}", item.Id, sources, fields,
            images.GroupBy(i => i.Type).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(i => i.Ordinal).Select(i => i.Sha256).ToList()),
            sources.Count > 0 || stored.Count > 0, service.ExtrasOf(item.Id));
    }
}

/// <summary>
/// One item 添加媒体 makes: what the sources say about it and the fields and pictures it gets. Both are worked out when first
/// asked for; a series may have a thousand episodes.
/// </summary>
internal sealed class AddNode(LibraryService service, MetaLevel level, int season, int? episode, AddFile? file)
{
    private string? _key;
    private Func<IReadOnlyList<ItemScrape>> _find = () => [];
    private IReadOnlyList<ItemFieldRecord> _own = [];
    private Waiting? _waiting;
    private IReadOnlyList<ItemScrape>? _found, _sources;
    private IReadOnlyDictionary<string, ItemFieldRecord>? _fields;
    private IReadOnlyDictionary<string, ItemFieldRecord>? _edited;
    private IReadOnlyDictionary<ImageType, IReadOnlyList<string>>? _images, _suggested;
    private ImageExtras? _extras;

    private readonly Dictionary<string, ItemFieldRecord> _carried = [];
    private bool _carriedImages;

    public MetaLevel Level { get; } = level;

    /// <summary>What the user decided about the sources' conflicts (<see cref="MetadataFormModel"/>).</summary>
    public Dictionary<string, string> Judged { get; } = [];

    public int Conflicts => ItemPane.CountConflicts(Level, Sources, Fields, Judged);

    /// <summary>Of a group or an episode without a file; those of a file can be changed.</summary>
    public int Season => File?.Season ?? season;

    public int? Episode => File?.Episode ?? episode;

    public AddFile? File { get; } = file;

    /// <summary>Another number: the sources or makeshift values are different, and the fields with them.</summary>
    public int Version { get; private set; }

    public bool IsEdited => _edited != null || _images != null;

    /// <summary>The item of 未分类 this one replaces.</summary>
    public string? WaitingId => _waiting?.ItemId;

    /// <summary>Those scraped now.</summary>
    private IReadOnlyList<ItemScrape> Found => _found ??= _find();

    public IReadOnlyList<ItemScrape> Sources => _sources ??= Found.Concat(_waiting?.Sources ?? []).DistinctBy(s => s.SourceKey).ToList();

    public string Title => Fields.GetValueOrDefault(MetaFields.Title)?.Value ?? "";

    public IReadOnlyDictionary<string, ItemFieldRecord> Fields
    {
        get
        {
            if (_fields != null)
                return _fields;
            // Without a source: a makeshift value, which the next sources or file may replace.
            var kept = (_waiting?.Fields ?? []).Where(f => MetaFields.Find(f.Field) is { } known && (known.Levels & Level) != 0).ToDictionary(f => f.Field);
            foreach (var (key, edited) in _edited ?? new Dictionary<string, ItemFieldRecord>())
                if (edited.Source != null || edited.Removed)
                    kept[key] = edited;
            var metadata = new ItemMetadataService(service);
            var fields = metadata.Defaults(Level, Sources, kept, null).ToDictionary();
            // The name that is scraped goes before any the video had in 未分类.
            if (_edited?.GetValueOrDefault(MetaFields.Title)?.Source == null && metadata.Defaults(Level, Found, null, null).GetValueOrDefault(MetaFields.Title) is { } scraped)
                fields[MetaFields.Title] = scraped;
            foreach (var own in _own)
                fields.TryAdd(own.Field, own);
            return _fields = fields;
        }
    }

    /// <summary>Addresses, "file:" paths or hashes; the first picture of each type until others are chosen.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Images
    {
        get
        {
            if ((_images ?? _suggested) is { } known)
                return known;
            var images = LibraryService.DefaultImages(Sources.SelectMany(s => s.Images).ToList()).ToDictionary(i => i.Type, i => (IReadOnlyList<string>)[i.Url]);
            foreach (var (type, own) in _waiting?.Images ?? new Dictionary<ImageType, IReadOnlyList<string>>())
                if (_waiting!.ImagesChosen || !images.ContainsKey(type))
                    images[type] = own;
            return images;
        }
    }

    public void SetFields(IReadOnlyDictionary<string, ItemFieldRecord> fields) => _fields = _edited = fields;

    public void SetImages(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images, ImageExtras? extras = null) => (_images, _extras) = (images, extras ?? _extras);

    /// <summary>Better versions of the pictures it gets when nobody chooses.</summary>
    public void Suggest(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images) => _suggested = images;

    public bool ImagesChosen => _images != null || _waiting is { ImagesChosen: true };

    /// <summary>The sizes and uploads that go with <see cref="Images"/>.</summary>
    public ImageExtras Extras => _extras ?? _waiting?.Extras ?? ImageExtras.None;

    /// <summary>Takes over what was decided about the same sources for another item, except what was decided here.</summary>
    public void Carry(AddNode from)
    {
        if (!from.Sources.Select(s => s.SourceKey).SequenceEqual(Sources.Select(s => s.SourceKey)))
            return;
        var fields = Fields.ToDictionary();
        var changed = false;
        foreach (var (key, tie) in from.Judged)
        {
            if (MetaFields.Find(key) is not { } field || (field.Levels & Level) == 0
                || fields.GetValueOrDefault(key) is not { } own || from.Fields.GetValueOrDefault(key) is not { } decided
                || _carried.GetValueOrDefault(key) != own && (own.Source == ScrapeStore.Manual || Judged.ContainsKey(key)))
                continue;
            changed |= own != decided;
            fields[key] = _carried[key] = decided;
            Judged[key] = tie;
        }
        if (changed)
            SetFields(fields);
        if (from.Judged.TryGetValue(ItemPane.PicturesKey, out var pictures) && (!Judged.ContainsKey(ItemPane.PicturesKey) || _carriedImages))
        {
            Judged[ItemPane.PicturesKey] = pictures;
            _carriedImages = true;
            if (from._images != null)
                (_images, _extras) = (from._images, from._extras);
            _suggested ??= from._suggested;
        }
    }

    public ItemChoice Choice => new(Sources, Fields, Images, IsEdited || _waiting is { } w && (w.ImagesChosen || w.Fields.Count > 0), Extras);

    /// <param name="key">Says whether anything is different from last time.</param>
    /// <param name="own">Values for what no source says.</param>
    internal void Update(string key, Func<IReadOnlyList<ItemScrape>> find, IReadOnlyList<ItemFieldRecord> own, Waiting? waiting = null)
    {
        key += "\n" + waiting?.Key + "\n" + string.Join("\n", own);
        if (key == _key)
            return;
        (_key, _find, _own, _waiting, _found, _sources, _fields, _suggested) = (key, find, own, waiting, null, null, null, null);
        Version++;
    }
}

/// <summary>
/// What 添加媒体 is about to make: from the place, the sources and the files follow the media, its groups and videos,
/// and the steps the user goes through. Edits stay with their item whatever else changes.
/// </summary>
internal sealed class AddPlan
{
    private readonly LibraryService _service;
    private readonly Dictionary<(MetaLevel, int, int?, AddFile?), AddNode> _nodes = [];
    private readonly List<AddFile> _files = [];
    private ScrapedMetadata _series = new("", "");
    private IReadOnlyList<ScrapedEpisode> _released = [];
    private HashSet<(int, int)> _present = [];
    private int _sourcesVersion;
    private bool _userGrouped;
    private bool? _groupedChoice;
    private readonly Dictionary<string, (Waiting Item, string? MediaId)?> _waiting = [];

    /// <param name="add">分组: the videos go into groups, a new one unless their names say otherwise. 视频: right into the place. Null: by the files.</param>
    /// <param name="guess">The likeliest search word, a name for a media when its first file has none.</param>
    public AddPlan(LibraryService service, string libraryId, string? parentId, bool scraped, string guess = "", ItemKind? add = null)
    {
        _service = service;
        IsScraped = scraped;
        Guess = guess;
        Add = add;
        SetTarget(libraryId, parentId);
    }

    public bool IsScraped { get; }

    public string Guess { get; }

    public ItemKind? Add { get; }

    public IReadOnlyList<FetchedSource> Sources { get; private set; } = [];

    public bool IsSeries { get; private set; }

    /// <summary>All sources' seasons and episodes together.</summary>
    public ScrapedMetadata Series => _series;

    public IReadOnlyList<AddFile> Files => _files;

    // Place

    public string LibraryId { get; private set; } = "";

    public ItemRecord? Parent { get; private set; }

    /// <summary>The media the groups and videos go into; null while it is to be made.</summary>
    public ItemRecord? Media { get; private set; }

    public bool IsUnsorted => LibraryId == LibraryStore.UnsortedId;

    /// <summary>There are no groups in 未分类, nor in a group.</summary>
    public bool CanGroup => !IsUnsorted && Parent?.Kind != ItemKind.Session;

    /// <summary>The videos are put into groups by season: always for a series, otherwise as the user wants.</summary>
    public bool IsGrouped => CanGroup && (Add == ItemKind.Session || (IsScraped ? IsSeries : _userGrouped));

    /// <summary>Season and episode of the files matter.</summary>
    public bool HasEpisodes => IsGrouped || IsScraped && IsSeries;

    public void SetTarget(string libraryId, string? parentId)
    {
        LibraryId = libraryId;
        Parent = parentId == null ? null : _service.Store.GetItem(parentId);
        Refresh();
    }

    public void SetGrouped(bool grouped)
    {
        _groupedChoice = grouped;
        Refresh();
    }

    /// <summary>A film and its video have the same sources: what was decided for one need not be asked again.</summary>
    public void CarryDecisions()
    {
        if (MediaNode == null || HasEpisodes)
            return;
        foreach (var video in Videos.Where(v => v.File?.Kind == ItemKind.Video))
            video.Carry(MediaNode);
    }

    // Sources

    public void SetSources(IReadOnlyList<FetchedSource> sources, bool series)
    {
        Sources = sources;
        IsSeries = series;
        _sourcesVersion++;
        _series = Merge(sources);
        _released = series ? LibraryService.Released(_series) : [];
        Refresh();
    }

    /// <summary>The first source with the seasons and episodes any of them has.</summary>
    private static ScrapedMetadata Merge(IReadOnlyList<FetchedSource> sources)
    {
        if (sources.Count == 0)
            return new ScrapedMetadata("", "");
        var seasons = sources.SelectMany(s => s.Metadata.Seasons ?? []).GroupBy(s => s.Number).OrderBy(g => g.Key)
            .Select(g => g.First() with { Episodes = g.SelectMany(s => s.Episodes).GroupBy(e => e.Number).OrderBy(e => e.Key).Select(e => e.First()).ToList() }).ToList();
        return sources[0].Metadata with { Seasons = seasons };
    }

    // Files

    public void AddFiles(IEnumerable<AddFile> files)
    {
        var added = files.Where(f => _files.All(o => f.Path == null ? o.Sha256 != f.Sha256 : !string.Equals(o.Path, f.Path, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var file in added)
            file.Season = file.Parsed.Season ?? (Parent is { Kind: ItemKind.Session, Number: { } number } ? number : Add == ItemKind.Session ? NextSeason : 1);
        // Files without an episode follow the highest one of their season.
        foreach (var season in added.GroupBy(f => f.Season))
        {
            var last = _files.Where(f => f.Season == season.Key).Select(f => f.Episode).Concat(season.Select(f => f.Parsed.Episode ?? 0)).Max();
            foreach (var file in season)
                file.Episode = file.Parsed.Episode ?? (file.Kind == ItemKind.Video ? ++last : 0);
        }
        _files.AddRange(added);
        Refresh();
    }

    public void Remove(AddFile file)
    {
        _files.Remove(file);
        Refresh();
    }

    public void Assign(AddFile file, int season, int episode)
    {
        (file.Season, file.Episode) = (season, episode);
        Refresh();
    }

    // What is made

    /// <summary>Null when the parts go into a media that is there already.</summary>
    public AddNode? MediaNode { get; private set; }

    public IReadOnlyList<AddNode> Groups { get; private set; } = [];

    /// <summary>The files by season and episode, then the episodes out so far that have none.</summary>
    public IReadOnlyList<AddNode> Videos { get; private set; } = [];

    public IReadOnlyList<AddStep> Steps { get; private set; } = [];

    /// <summary>Why it cannot be saved yet.</summary>
    public string? Problem =>
        _files.FirstOrDefault(f => f.IsUnreadable) is { } bad ? "无法读取：" + bad.Name
        : _files.Count == 0 && !(IsSeries ? IsGrouped && _released.Count > 0 : !IsScraped && MediaNode != null || Groups.Count > 0) ? "请添加文件"
        : null;

    public bool IsEdited => _nodes.Values.Any(n => n.IsEdited);

    /// <summary>The first step; 添加视频 does not begin with the groups its episodes may need.</summary>
    public AddStep FirstStep => Add == ItemKind.Video && Steps.Contains(AddStep.Videos) ? AddStep.Videos : Steps[0];

    private int NextSeason => Media == null ? 1 : _service.Store.ListChildren(LibraryId, Media.Id).Where(i => i.Kind == ItemKind.Session).Max(i => i.Number) + 1 ?? 1;

    public AddNode? WithoutTitle => new[] { MediaNode }.Concat(Groups).Concat(Videos).OfType<AddNode>()
        .FirstOrDefault(n => (n.File != null || n.IsEdited || n.Level != MetaLevel.Video) && string.IsNullOrWhiteSpace(n.Title));

    /// <summary>Works everything out again; also to be called when a file has been read.</summary>
    public void Refresh()
    {
        _userGrouped = _groupedChoice ?? Add != ItemKind.Video && _files.Any(f => f is { Kind: ItemKind.Video, Parsed: { Season: not null } or { Episode: not null } });
        Media = Parent switch
        {
            { Kind: ItemKind.Session, ParentId: { } media } => _service.Store.GetItem(media),
            not null => Parent,
            null => IsScraped && IsSeries ? Existing() : null,
        };
        var siblings = Media == null ? [] : _service.Store.ListChildren(LibraryId, Media.Id);
        var scraped = (_series.Seasons ?? []).ToDictionary(s => s.Number);
        _present = IsGrouped ? Present(siblings, scraped) : [];

        var videos = _files.Where(f => f.Kind == ItemKind.Video).ToList();
        var first = _files.FirstOrDefault(f => f.Kind == ItemKind.Video) ?? _files.FirstOrDefault();
        MediaNode = null;
        if (Media == null && Parent == null)
        {
            MediaNode = Node(MetaLevel.Media, 0, null, null);
            MediaNode.Update($"{_sourcesVersion}", () => Sources.Select(s => s.Scrape).ToList(), IsScraped || first == null ? Own(Guess)
                : [.. Own(NameOf(first)), .. first.Parsed.Year is { } year ? [Number(MetaFields.Year, year)] : Array.Empty<ItemFieldRecord>()], WaitingMedia(videos));
        }

        var seasons = !IsGrouped ? []
            : videos.Select(f => f.Season).Concat(IsScraped ? _released.Select(e => e.Season) : []).Distinct().Order().ToList();
        if (IsGrouped && !IsSeries && seasons.Count == 0)
            seasons.Add(NextSeason);
        Groups = seasons.Where(s => LibraryService.FindSeason(siblings, s, scraped.GetValueOrDefault(s)) == null).Select(season =>
        {
            var node = Node(MetaLevel.Group, season, null, null);
            node.Update($"{_sourcesVersion}", () => Sources.Select(s => IsSeries ? ScrapeSearcher.SeasonOf(s, season) : s.Scrape).OfType<ItemScrape>().ToList(),
                [.. Own(LibraryService.SeasonName(season)), Number(MetaFields.SeasonNumber, season)]);
            return node;
        }).ToList();

        var taken = videos.Select(f => (f.Season, f.Episode)).ToHashSet();
        Videos = _files.OrderBy(f => f.Kind == ItemKind.Video ? 0 : 1).ThenBy(f => HasEpisodes ? f.Season : 0).ThenBy(f => HasEpisodes ? f.Episode : 0).Select(FileNode)
            .Concat(IsGrouped && IsScraped ? _released.Where(e => !taken.Contains((e.Season, e.Number)) && !_present.Contains((e.Season, e.Number)))
                .Select(e => EpisodeNode(Node(MetaLevel.Video, e.Season, e.Number, null), e.Season, e.Number)) : []).ToList();

        Steps = new[] { (AddStep.Media, MediaNode != null), (AddStep.Groups, Groups.Count > 0), (AddStep.Videos, Videos.Count > 0 || MediaNode == null && Groups.Count == 0) }
            .Where(s => s.Item2).Select(s => s.Item1).ToList();

        AddNode FileNode(AddFile file)
        {
            var node = Node(MetaLevel.Video, 0, null, file);
            var waiting = WaitingOf(file)?.Item;
            if (file.Kind != ItemKind.Video)
                node.Update("", () => [], Own(Path.GetFileNameWithoutExtension(file.Name)), waiting);
            else if (HasEpisodes && (IsSeries || !IsScraped))
                EpisodeNode(node, file.Season, file.Episode, waiting);
            else if (IsScraped)
                node.Update($"{_sourcesVersion}", () => Sources.Select(s => s.Scrape).ToList(),
                    Own(videos.Count == 1 ? Guess : Path.GetFileNameWithoutExtension(file.Name)), waiting);
            else
                node.Update("", () => [], Own(videos.Count == 1 ? NameOf(file) : Path.GetFileNameWithoutExtension(file.Name)), waiting);
            return node;
        }

        AddNode EpisodeNode(AddNode node, int season, int episode, Waiting? waiting = null)
        {
            node.Update($"{_sourcesVersion} {season} {episode}", () => Sources.Select(s => ScrapeSearcher.EpisodeOf(s, season, episode)).OfType<ItemScrape>().ToList(),
                [.. Own($"第 {episode} 集"), Number(MetaFields.SeasonNumber, season), Number(MetaFields.EpisodeNumber, episode)], waiting);
            return node;
        }
    }

    /// <summary>The file's video in 未分类 and the media there it is in.</summary>
    private (Waiting Item, string? MediaId)? WaitingOf(AddFile file)
    {
        if (file.Sha256 is not { } sha)
            return null;
        if (!_waiting.TryGetValue(sha, out var found))
        {
            var item = _service.Store.FindByFile(sha).FirstOrDefault(i => i.LibraryId == LibraryStore.UnsortedId && _service.Store.GetSource(i.Id) == sha);
            _waiting[sha] = found = item == null ? null : (Waiting.Of(_service, item, file.Name), item.ParentId);
        }
        return found;
    }

    /// <summary>What the new media takes along: the media of 未分类 all videos are in, else the only video's data.</summary>
    private Waiting? WaitingMedia(IReadOnlyList<AddFile> videos)
    {
        var found = videos.Select(WaitingOf).ToList();
        if (found.Count == 0 || found.Contains(null))
            return null;
        if (found.Select(f => f!.Value.MediaId).Distinct().ToList() is [{ } id])
        {
            if (!_waiting.TryGetValue(id, out var media))
                _waiting[id] = media = _service.Store.GetItem(id) is { } item ? (Waiting.Of(_service, item, null), null) : null;
            return media?.Item;
        }
        // An episode's data says nothing about the series.
        return found.Count == 1 && !HasEpisodes ? found[0]!.Value.Item : null;
    }

    private AddNode Node(MetaLevel level, int season, int? episode, AddFile? file)
    {
        if (!_nodes.TryGetValue((level, season, episode, file), out var node))
            _nodes[(level, season, episode, file)] = node = new AddNode(_service, level, season, episode, file);
        return node;
    }

    private static ItemFieldRecord[] Own(string title) => title.Length == 0 ? [] : [new ItemFieldRecord(MetaFields.Title, title, null)];

    private static ItemFieldRecord Number(string field, int number) => new(field, MetaFields.OfNumber(number), null);

    private string NameOf(AddFile file) =>
        file.Parsed.Code ?? (file.Parsed.Title.All(c => !char.IsLetter(c)) && Guess.Length > 0 ? Guess : file.Parsed.Title);

    /// <summary>The series as the library already has it.</summary>
    private ItemRecord? Existing()
    {
        if (Sources.Count == 0)
            return null;
        if (!IsUnsorted)
            return _service.FindSeries(LibraryId, _series);
        // Videos are right in a media of 未分类: only its recorded source tells a series from a film with the same number.
        return _service.Store.ListChildren(LibraryId, null).Where(i => i.Kind == ItemKind.Collection)
            .FirstOrDefault(i => _service.Scrapes.ListScrapes(i.Id).Any(s => Sources.Any(o => o.Scrape.SourceKey == s.SourceKey)));
    }

    /// <summary>The episodes the media already has, with a file or not.</summary>
    private HashSet<(int, int)> Present(IReadOnlyList<ItemRecord> siblings, Dictionary<int, ScrapedSeason> scraped)
    {
        var present = new HashSet<(int, int)>();
        foreach (var season in scraped.Values)
        {
            if (LibraryService.FindSeason(siblings, season.Number, season) is not { } group)
                continue;
            var items = _service.Store.ListChildren(LibraryId, group.Id).Where(i => i.Kind == ItemKind.Video).ToList();
            foreach (var episode in season.Episodes.Where(e => items.Any(i => LibraryService.SameIds(i, e.Metadata) || i.Name == e.Metadata.Title)))
                present.Add((season.Number, episode.Number));
        }
        return present;
    }

    // Saving

    /// <summary>Makes the items, with their sources, fields and pictures. Waits for files still being read.</summary>
    public async Task<AddResult> SaveAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var files = new List<(AddNode Node, MediaFile File)>();
        foreach (var file in _files.Where(f => !f.Recorded.IsCompleted))
        {
            progress?.Report($"正在读取 {file.Name}…");
            await file.Recorded.WaitAsync(ct);
        }
        // What is in 未分类 now.
        _waiting.Clear();
        Refresh();
        if (Problem is { } problem)
            throw new InvalidOperationException(problem);
        foreach (var node in Videos.Where(n => n.File != null))
        {
            var sha = node.File!.Sha256!;
            // Two copies of one file are one video.
            if (files.All(f => f.File.Sha256 != sha))
                files.Add((node, new MediaFile(sha, node.File.Name, node.File.Mime)));
        }

        var left = _waiting.Values.Select(w => w?.MediaId).OfType<string>().Distinct().ToList();
        var result = await MakeAsync(files, progress, ct);
        foreach (var id in left.Where(id => id != Media?.Id && _service.Store.ListChildren(LibraryStore.UnsortedId, id).Count == 0))
            _service.Store.DeleteItem(id);
        return result;
    }

    private async Task<AddResult> MakeAsync(List<(AddNode Node, MediaFile File)> files, IProgress<string>? progress, CancellationToken ct)
    {
        var created = new List<ItemRecord>();
        var warnings = new List<string>();
        var media = Media;
        if (MediaNode != null)
        {
            media = _service.Store.CreateItem(ItemRecord.New(LibraryId, null, ItemKind.Collection, MediaNode.Title) with { SortOrder = -1 });
            media = await _service.TakeAsync(media, MediaNode.Choice, warnings, progress, ct);
            created.Add(media);
        }
        var into = Parent ?? media!;
        if (HasEpisodes)
        {
            var bySha = files.ToDictionary(f => f.File.Sha256, f => f.Node);
            var result = await _service.AddEpisodesAsync(media ?? into, _series, files.Select(f => new EpisodeFile(f.File, f.Node.Season, f.Node.Episode ?? 0)).ToList(),
                created, warnings, progress, ct, Sources, Choose, IsGrouped ? null : into);
            if (IsGrouped && files.All(f => f.File.Kind != ItemKind.Video) && !IsSeries)
                foreach (var group in Groups)
                    created.Add(await _service.TakeAsync(_service.Store.CreateItem(ItemRecord.New(LibraryId, media!.Id, ItemKind.Session, group.Title)
                        with { SortOrder = -1, Number = group.Season }), group.Choice, warnings, progress, ct));
            return result with { Root = MediaNode != null ? media! : into };

            ItemChoice? Choose(int season, int? episode, string? sha) =>
                (sha != null ? bySha.GetValueOrDefault(sha)
                    : episode == null ? Groups.FirstOrDefault(g => g.Season == season)
                    // Most episodes without a file were never looked at.
                    : Videos.FirstOrDefault(v => v.File == null && v.IsEdited && (v.Season, v.Episode) == (season, episode)))?.Choice;
        }

        var items = files.Count == 0 ? [] : _service.Create(files
            .Select(f => (ItemRecord.New(LibraryId, into.Id, f.File.Kind, f.Node.Title) with { SortOrder = -1 }, (string?)f.File.Sha256)).ToList());
        for (var i = 0; i < items.Count; i++)
            created.Add(await _service.TakeAsync(items[i], files[i].Node.Choice, warnings, progress, ct));
        await _service.AddFrameImagesAsync(created, progress, ct);
        return new AddResult(MediaNode != null ? media! : into, created, warnings);
    }
}
