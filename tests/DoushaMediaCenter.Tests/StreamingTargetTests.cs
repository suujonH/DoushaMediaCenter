using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Tests;

public sealed class StreamingTargetTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly LibraryStore _library;

    public StreamingTargetTests()
    {
        _storages = new TestStorages(_db);
        _library = new LibraryStore(_db.Database);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void The_media_comes_before_its_library_and_the_library_before_the_default()
    {
        var def = _storages.AddStreaming();
        var lib = _storages.AddStreaming(makeDefault: false, bucket: "lib");
        var own = _storages.AddStreaming(makeDefault: false, bucket: "own");
        var library = _library.CreateLibrary("剧集", LibraryCategory.Video);
        var media = _library.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Collection, "剧"));
        var sha = _db.AddVideo();
        _library.CreateItems([(ItemRecord.New(library.Id, media.Id, ItemKind.Video, "1"), sha)]);
        string? Target() => StreamingTarget.Resolve(_storages.Store, _library, sha)?.Id;

        Assert.Equal(def.Id, Target());
        _library.SetLocations(library.Id, new LibraryLocations(Streaming: lib.Id));
        Assert.Equal(lib.Id, Target());
        _library.SetStreamingStorage(media.Id, own.Id);
        Assert.Equal(own.Id, Target());

        // A location that cannot be used is not replaced by the default; a deleted one is.
        _library.SetStreamingStorage(media.Id, null);
        _storages.Store.SetAccess(lib.Id, AccessMode.None, null, null, null);
        Assert.Null(Target());
        _storages.Store.Delete(lib.Id);
        Assert.Equal(def.Id, Target());
    }

    [Fact]
    public void Nothing_in_no_library_has_a_target_whatever_is_set()
    {
        var def = _storages.AddStreaming();
        var sha = _db.AddVideo();
        string? Target() => StreamingTarget.Resolve(_storages.Store, _library, sha)?.Id;
        Assert.Null(Target());

        _library.SetLibraryStreamingStorage(LibraryStore.UnsortedId, def.Id);
        var media = _library.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Collection, "剧") with { StreamingStorageId = def.Id });
        _library.CreateItems([(ItemRecord.New(LibraryStore.UnsortedId, media.Id, ItemKind.Video, "1"), sha)]);
        Assert.Null(Target());

        _library.MoveItem(media.Id, _library.CreateLibrary("剧集", LibraryCategory.Video).Id, null, 0);
        Assert.Equal(def.Id, Target());
    }

    [Fact]
    public void Defaults_start_as_the_only_usable_storage_and_stay_when_another_one_is_added()
    {
        _storages.AddLocalArchive();
        Assert.Equal(new LibraryLocations(), _storages.Settings.DefaultLocations);
        var first = _storages.AddStreaming(makeDefault: false);
        var filled = new LibraryLocations(first.Id, first.Id, first.Id, first.Id);
        Assert.Equal(filled, _storages.Settings.DefaultLocations);
        Assert.False(StreamingTarget.FillDefaults(_storages.Store, _storages.Settings));

        var second = _storages.AddStreaming(makeDefault: false, bucket: "second");
        Assert.Equal(filled, _storages.Settings.DefaultLocations);
        _storages.Store.SetImageStorage(second.Id);
        Assert.Equal(filled with { Image = second.Id }, _storages.Settings.DefaultLocations);

        // A deleted storage leaves the only other one.
        _storages.Store.Delete(first.Id);
        Assert.Equal(new LibraryLocations(second.Id, second.Id, second.Id, second.Id), _storages.Settings.DefaultLocations);
    }

    [Fact]
    public void Defaults_stay_empty_when_several_storages_could_be_meant()
    {
        _storages.AddStreaming(makeDefault: false);
        _storages.AddStreaming(makeDefault: false, bucket: "second");
        _storages.Settings.DefaultLocations = new();
        StreamingTarget.FillDefaults(_storages.Store, _storages.Settings);
        Assert.Equal((null, _storages.Store.ImageStorage!.Id), (_storages.Settings.DefaultLocations.Streaming, _storages.Settings.DefaultLocations.Image));
    }
}
