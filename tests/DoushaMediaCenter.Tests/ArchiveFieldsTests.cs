using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Tests;

public sealed class ArchiveFieldsTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly LibraryStore _library;
    private readonly ScrapeStore _scrapes;
    private readonly LibraryRecord _lib;

    public ArchiveFieldsTests()
    {
        (_library, _scrapes) = (new LibraryStore(_db.Database), new ScrapeStore(_db.Database));
        _lib = _library.CreateLibrary("资源", LibraryCategory.Video);
    }

    public void Dispose() => _db.Dispose();

    private ItemRecord Add(ItemKind kind, string name, string? parent = null, string? library = null, params (string Field, string Value)[] fields)
    {
        var item = _library.CreateItem(ItemRecord.New(library ?? _lib.Id, parent, kind, name) with { SortOrder = -1, Year = 2024 });
        _scrapes.SetFields(item.Id, fields.Select(f => new ItemFieldRecord(f.Field, f.Value, null)));
        return item;
    }

    private string PathOf(params ItemRecord[] chain) =>
        ArchiveNaming.RelativePath("u", ".mp4", chain, _library.PositionOf(chain[0]), _library.VideoCount(chain[0]), ArchiveFields.Names(_library, _scrapes));

    private IReadOnlyDictionary<string, string> Missing() => ArchiveFields.Missing(_library.ListLibraries(), _library.ListAllItems(), _scrapes);

    [Fact]
    public void The_library_chooses_the_field()
    {
        var media = Add(ItemKind.Collection, "标题", null, null, (MetaFields.Number, "ABC-1"), (MetaFields.OriginalTitle, "Original"));
        var video = Add(ItemKind.Video, "v", media.Id);
        // The title unless another one is chosen.
        Assert.Equal((MetaFields.Title, MetaFields.Title), (_lib.ArchiveField, _library.GetLibrary(_lib.Id)!.ArchiveField));
        Assert.Equal("标题 (2024)/标题 (2024).mp4", PathOf(video, media));
        _library.SetArchiveField(_lib.Id, MetaFields.Number);
        Assert.Equal("ABC-1/ABC-1.mp4", PathOf(video, media));

        _library.SetArchiveField(_lib.Id, MetaFields.OriginalTitle);
        Assert.Equal(MetaFields.OriginalTitle, _library.GetLibrary(_lib.Id)!.ArchiveField);
        Assert.Equal("Original/Original.mp4", PathOf(video, media));
        _library.SetArchiveField(_lib.Id, MetaFields.Title);
        Assert.Equal("标题 (2024)/标题 (2024).mp4", PathOf(video, media));
        // Kept in the item's own row.
        _library.SetArchiveField(_lib.Id, MetaFields.Year);
        Assert.Equal("2024/2024.mp4", PathOf(video, media));
        Assert.Throws<InvalidOperationException>(() => _library.SetArchiveField(LibraryStore.UnsortedId, MetaFields.Title));
    }

    [Fact]
    public void Episodes_stay_numbered_whatever_the_field()
    {
        var media = Add(ItemKind.Collection, "剧", null, null, (MetaFields.OriginalTitle, "Show"));
        var season = Add(ItemKind.Session, "第 1 季", media.Id);
        var first = Add(ItemKind.Video, "一", season.Id, null, (MetaFields.OriginalTitle, "Pilot"));
        _library.SetArchiveField(_lib.Id, MetaFields.OriginalTitle);
        Assert.Equal("Show/Season 01/Show - S01E01.mp4", PathOf(first, season, media));
        var second = Add(ItemKind.Video, "二", season.Id, null, (MetaFields.OriginalTitle, "Second"));
        Assert.Equal("Show/Season 01/Show - S01E02.mp4", PathOf(second, season, media));
    }

    [Fact]
    public void What_lacks_the_chosen_field_is_told()
    {
        var with = Add(ItemKind.Collection, "有", null, null, (MetaFields.Number, "ABC-1"));
        var without = Add(ItemKind.Collection, "没有", null, null, (MetaFields.Number, " "));
        Add(ItemKind.Video, "v", without.Id);
        // The number of a movie may be the one of its video.
        var movie = Add(ItemKind.Collection, "电影");
        Add(ItemKind.Video, "v", movie.Id, null, (MetaFields.Number, "ABC-2"));
        var unsorted = Add(ItemKind.Video, "x", null, LibraryStore.UnsortedId);
        Assert.Empty(Missing());
        _library.SetArchiveField(_lib.Id, MetaFields.Number);
        Assert.Equal([new KeyValuePair<string, string>(without.Id, "番号")], Missing());
        _library.SetArchiveField(_lib.Id, MetaFields.Title);
        Assert.Empty(Missing());
    }

    [Fact]
    public void The_library_chooses_what_its_media_are_shown_as()
    {
        IReadOnlyDictionary<string, string> Shown() => ArchiveFields.Shown(_library.ListLibraries(), _library.ListAllItems(), _scrapes);
        var with = Add(ItemKind.Collection, "有", null, null, (MetaFields.Number, "ABC-1"), (MetaFields.Overview, "一\n二"));
        Add(ItemKind.Collection, "没有");
        var movie = Add(ItemKind.Collection, "电影");
        Add(ItemKind.Video, "v", movie.Id, null, (MetaFields.Number, "ABC-2"));
        Assert.Equal(MetaFields.Title, _library.GetLibrary(_lib.Id)!.NameField);
        Assert.Empty(Shown());
        _library.SetNameField(_lib.Id, MetaFields.Number);
        Assert.Equal(new Dictionary<string, string> { [with.Id] = "ABC-1", [movie.Id] = "ABC-2" }, Shown());
        Assert.Equal(MetaFields.Title, _library.GetLibrary(_lib.Id)!.ArchiveField);
        _library.SetNameField(_lib.Id, MetaFields.Overview);
        Assert.Equal("一 二", Assert.Single(Shown()).Value);
    }

    [Fact]
    public void The_fields_of_the_librarys_own_media_come_first()
    {
        var other = _library.CreateLibrary("别的", LibraryCategory.Video);
        Add(ItemKind.Collection, "a", null, other.Id, (MetaFields.OriginalTitle, "A"));
        Assert.Equal([MetaFields.Title], ArchiveFields.Choices(_lib, [], _scrapes).Select(f => f.Key));
        string[] Keys(LibraryRecord l) => ArchiveFields.Choices(l, _library.ListAllItems(), _scrapes).Select(f => f.Key).ToArray();
        // Without media of its own: those of all libraries.
        Assert.Equal([MetaFields.Title, MetaFields.OriginalTitle, MetaFields.Year], Keys(_lib));
        Add(ItemKind.Collection, "b", null, null, (MetaFields.Number, "ABC-1"));
        Assert.Equal([MetaFields.Title, MetaFields.Number, MetaFields.Year, MetaFields.OriginalTitle], Keys(_lib));
        Assert.Equal([MetaFields.Title, MetaFields.OriginalTitle, MetaFields.Year, MetaFields.Number], Keys(other));
        Assert.Contains(MetaFields.Runtime, Keys(_lib with { ArchiveField = MetaFields.Runtime }));
    }
}
