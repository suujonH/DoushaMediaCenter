using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Tests;

/// <summary>A file adopted into a real library leaves 未分类, whichever path adds it.</summary>
public sealed class LibraryAdoptTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly LibraryService _service;

    public LibraryAdoptTests()
    {
        _service = new LibraryService(_db.Database, new JsonSettings<PipelineSettings>($"test-pipeline-{Guid.NewGuid():N}.json"))
        {
            LocateLocal = _ => null,
        };
    }

    public void Dispose() => _db.Dispose();

    private string Unsorted(string sha)
    {
        _service.Store.CreateItems([(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Video, "散片") with { SortOrder = -1 }, sha)]);
        return sha;
    }

    private static MediaFile File(string sha) => new(sha, "a.mkv", "video/x-matroska");

    [Fact]
    public async Task AddWork_removes_the_unsorted_item()
    {
        var sha = Unsorted(_db.AddVideo());
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        await _service.AddWorkAsync(library.Id, null, new ScrapedMetadata("", "片"), [File(sha)]);

        Assert.Empty(_service.Store.ListItems(LibraryStore.UnsortedId));
        Assert.Equal(library.Id, Assert.Single(_service.Store.FindByFile(sha)).LibraryId);
    }

    [Fact]
    public async Task AddWork_collection_removes_unsorted_items_of_every_file()
    {
        var a = Unsorted(_db.AddVideo());
        var b = Unsorted(_db.AddVideo());
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        await _service.AddWorkAsync(library.Id, null, new ScrapedMetadata("", "合集"), [File(a), File(b)]);

        Assert.Empty(_service.Store.ListItems(LibraryStore.UnsortedId));
        Assert.Equal(3, _service.Store.ListItems(library.Id).Count);
    }

    [Fact]
    public async Task AddSeries_removes_the_unsorted_items()
    {
        var a = Unsorted(_db.AddVideo());
        var b = Unsorted(_db.AddVideo());
        var library = _service.Store.CreateLibrary("剧集", LibraryCategory.Video);
        await _service.AddSeriesAsync(library.Id, null, new ScrapedMetadata("", "某剧"), [new EpisodeFile(File(a), 1, 1), new EpisodeFile(File(b), 1, 2)]);

        Assert.Empty(_service.Store.ListItems(LibraryStore.UnsortedId));
        Assert.Equal(2, _service.Store.ListItems(library.Id).Count(i => i.Kind == ItemKind.Video));
    }

    [Fact]
    public async Task Files_without_an_unsorted_item_and_other_unsorted_items_are_untouched()
    {
        var other = Unsorted(_db.AddVideo());
        var fresh = _db.AddVideo();
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        await _service.AddWorkAsync(library.Id, null, new ScrapedMetadata("", "片"), [File(fresh)]);

        Assert.Equal(other, _service.Store.GetSource(Assert.Single(_service.Store.ListItems(LibraryStore.UnsortedId)).Id));
    }

    [Fact]
    public async Task Unsorted_files_do_not_count_as_filed()
    {
        string waiting = Unsorted(_db.AddVideo()), filed = Unsorted(_db.AddVideo());
        Assert.Empty(_service.Store.FiledFiles());
        var library = _service.Store.CreateLibrary("电影", LibraryCategory.Video);
        await _service.AddWorkAsync(library.Id, null, new ScrapedMetadata("", "片"), [File(filed)]);
        Assert.Equal([filed], _service.Store.FiledFiles());
        Assert.NotEqual(filed, waiting);
    }

    [Fact]
    public void Creating_an_item_in_unsorted_keeps_existing_unsorted_items()
    {
        var sha = Unsorted(_db.AddVideo());
        Unsorted(sha);
        Assert.Equal(2, _service.Store.ListItems(LibraryStore.UnsortedId).Count);
    }
}
