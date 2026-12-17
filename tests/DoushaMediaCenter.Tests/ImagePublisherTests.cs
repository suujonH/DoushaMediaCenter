using System.Text.Json.Nodes;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Sync;
using SkiaSharp;

namespace DoushaMediaCenter.Tests;

public sealed class ImagePublisherTests : IDisposable
{
    const string Library = "plain";

    readonly TestDatabase _db = new();
    readonly TestStorages _storages;
    readonly Dictionary<string, byte[]> _cache = [];
    readonly ImagePublisher _publisher;

    public ImagePublisherTests()
    {
        _storages = new TestStorages(_db);
        _publisher = new ImagePublisher(_db.Database, _storages.Store, _storages.Create, sha => _cache.GetValueOrDefault(sha), Path.Combine(_db.Directory, "scaled"));
        _db.Execute("INSERT INTO Library (Id, Name, Category, SortOrder) VALUES ($id, 'L', 'Video', 5)", ("$id", Library));
    }

    public void Dispose() => _db.Dispose();

    static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    string AddCached(string sha, int width = 3000, int height = 2000)
    {
        _cache[sha] = Png(width, height);
        _db.Execute("INSERT INTO File (Sha256, Uid, Size, LastModified, Mime) VALUES ($s, $u, 1, 0, 'image/png')", ("$s", sha), ("$u", "u-" + sha));
        return sha;
    }

    void AddItem(string id, string kind) =>
        _db.Execute("INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified) VALUES ($id, $lib, $kind, 'N', 0, 0)",
            ("$id", id), ("$lib", Library), ("$kind", kind));

    static SyncChange Change(string table, string op, JsonObject row, params string[] key) =>
        new(table, new JsonArray(key.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()), op, op == "D" ? null : row);

    static SyncChange ItemImageChange(string sha, string op = "U") =>
        Change("ItemImage", op, new JsonObject { ["ItemId"] = "i1", ["Type"] = "Primary", ["Ordinal"] = 0, ["Sha256"] = sha }, "i1", "Primary", "0");

    [Fact]
    public async Task ItemImage_change_uploads_the_1280_copy_as_jpeg_with_cache_control()
    {
        var streaming = _storages.AddStreaming();
        AddCached("aa");

        await _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default);

        var key = ImagePublisher.Key("aa", 1280);
        Assert.Equal(["images/aa/1280"], _storages.Fake.Keys);
        Assert.Equal("image/jpeg", _storages.Fake.ContentTypes[key]);
        using var scaled = SKBitmap.Decode(_storages.Fake.Content(key)!);
        Assert.Equal(1280, scaled.Width);
        Assert.True(new ImageUploadStore(_db.Database).Has("aa", 1280, streaming.Id));
    }

    [Fact]
    public async Task Deleted_ItemImage_uploads_nothing()
    {
        _storages.AddStreaming();
        AddCached("aa");

        await _publisher.EnsureForChangesAsync([ItemImageChange("aa", "D")], default);

        Assert.Empty(_storages.Fake.Keys);
    }

    [Fact]
    public async Task Source_of_an_Image_item_uploads_1280_and_2560()
    {
        _storages.AddStreaming();
        AddCached("pp", 4000, 3000);
        AddItem("i1", "Image");
        var link = Change("ItemFile", "U", new JsonObject { ["ItemId"] = "i1", ["Role"] = "Source", ["Sha256"] = "pp" }, "i1", "Source");

        await _publisher.EnsureForChangesAsync([link], default);

        Assert.Equal(["images/pp/1280", "images/pp/2560"], _storages.Fake.Keys);
    }

    [Fact]
    public async Task Source_of_a_video_item_is_not_published()
    {
        _storages.AddStreaming();
        AddCached("vv");
        AddItem("i1", "Video");
        var link = Change("ItemFile", "U", new JsonObject { ["ItemId"] = "i1", ["Role"] = "Source", ["Sha256"] = "vv" }, "i1", "Source");

        await _publisher.EnsureForChangesAsync([link], default);

        Assert.Empty(_storages.Fake.Keys);
    }

    [Fact]
    public async Task Image_item_row_looks_up_its_source_locally()
    {
        _storages.AddStreaming();
        AddCached("pp", 4000, 3000);
        AddItem("i1", "Image");
        _db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('i1', 'Source', 'pp')");
        var row = new JsonObject { ["Id"] = "i1", ["Kind"] = "Image" };

        await _publisher.EnsureForRowsAsync("Item", [row], default);

        Assert.Equal(["images/pp/1280", "images/pp/2560"], _storages.Fake.Keys);
    }

    [Fact]
    public async Task Other_tables_are_ignored()
    {
        _storages.AddStreaming();

        await _publisher.EnsureForRowsAsync("File", [new JsonObject { ["Sha256"] = "aa" }], default);

        Assert.Empty(_storages.Fake.Calls);
    }

    [Fact]
    public async Task An_image_already_uploaded_to_the_same_storage_is_not_uploaded_again()
    {
        _storages.AddStreaming();
        AddCached("aa");

        await _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default);
        await _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default);

        Assert.Equal(1, _storages.Fake.CallCount("PutBytesAsync"));
    }

    [Fact]
    public async Task EnsureAll_uploads_everything_again_after_the_default_streaming_storage_changed()
    {
        var first = _storages.AddStreaming();
        AddCached("aa");
        AddCached("pp", 4000, 3000);
        AddItem("i1", "Image");
        _db.Execute("INSERT INTO ImageInfo (Sha256, Format, Width, Height, BitDepth, HasAlpha, FrameCount, Orientation) VALUES ('aa', 'png', 3000, 2000, 8, 0, 1, 1)");
        _db.Execute("INSERT INTO ItemImage (ItemId, Type, Ordinal, Sha256) VALUES ('i1', 'Primary', 0, 'aa')");
        _db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('i1', 'Source', 'pp')");

        await _publisher.EnsureAllAsync(default);
        Assert.Equal(["images/aa/1280", "images/pp/1280", "images/pp/2560"], _storages.Fake.Keys);
        Assert.Equal(3, _storages.Fake.CallCount("PutBytesAsync"));

        await _publisher.EnsureAllAsync(default);
        Assert.Equal(3, _storages.Fake.CallCount("PutBytesAsync"));

        var second = _storages.AddStreaming(bucket: "other");
        Assert.NotEqual(first.Id, second.Id);
        await _publisher.EnsureAllAsync(default);
        Assert.Equal(6, _storages.Fake.CallCount("PutBytesAsync"));
    }

    [Fact]
    public async Task Without_a_default_streaming_storage_nothing_is_uploaded_and_nothing_throws()
    {
        AddCached("aa");

        await _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default);

        Assert.Empty(_storages.Fake.Calls);
    }

    [Fact]
    public async Task A_picture_missing_from_the_cache_is_skipped_and_the_rest_is_uploaded()
    {
        var streaming = _storages.AddStreaming();
        AddCached("bb");

        await _publisher.EnsureForChangesAsync([ItemImageChange("missing"), ItemImageChange("bb")], default);

        Assert.Equal(["images/bb/1280"], _storages.Fake.Keys);
        Assert.False(new ImageUploadStore(_db.Database).Has("missing", 1280, streaming.Id));
    }

    void AddItemImage(string item, string sha)
    {
        ImageInfo(sha);
        _db.Execute("INSERT INTO ItemImage (ItemId, Type, Ordinal, Sha256) VALUES ($i, 'Primary', 0, $s)", ("$i", item), ("$s", sha));
    }

    void ImageInfo(string sha) =>
        _db.Execute("INSERT OR IGNORE INTO ImageInfo (Sha256, Format, Width, Height, BitDepth, HasAlpha, FrameCount, Orientation) " +
                    "VALUES ($s, 'png', 3000, 2000, 8, 0, 1, 1)", ("$s", sha));

    [Fact]
    public async Task Pictures_of_unsorted_items_are_uploaded_once_the_item_is_in_a_library()
    {
        _storages.AddStreaming();
        var store = new LibraryStore(_db.Database);
        AddCached("aa");
        var item = store.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Video, "A"));
        AddItemImage(item.Id, "aa");
        await _publisher.EnsureAllAsync(default);
        Assert.Empty(_storages.Fake.Keys);

        var reader = new ChangeReader(_db.Database);
        var seen = reader.LastSeq();
        store.MoveItem(item.Id, Library, null, 0);
        await _publisher.EnsureForChangesAsync(reader.Read(seen).Changes, default);
        Assert.Equal(["images/aa/1280"], _storages.Fake.Keys);
    }

    static SyncChange LibraryChange(string id) => Change("Library", "U", new JsonObject { ["Id"] = id }, id);

    [Fact]
    public async Task Pictures_go_to_the_image_location_of_their_library_and_to_both_when_two_use_them()
    {
        var first = _storages.AddStreaming();
        var second = _storages.AddStreaming(makeDefault: false, bucket: "other");
        var store = new LibraryStore(_db.Database);
        var library = store.CreateLibrary("图", LibraryCategory.Video);
        store.SetLocations(library.Id, new LibraryLocations(Image: second.Id));
        AddCached("aa");
        AddCached("bb");
        AddItem("i1", "Video");
        AddItemImage("i1", "aa");
        var own = store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Video, "A"));
        AddItemImage(own.Id, "aa");
        _db.Execute("INSERT INTO ItemImage (ItemId, Type, Ordinal, Sha256) SELECT $i, 'Backdrop', 0, 'aa'", ("$i", own.Id));
        ImageInfo("bb");
        store.SetLibraryImage(library.Id, "bb");

        await _publisher.EnsureAllAsync(default);

        var uploads = new ImageUploadStore(_db.Database);
        Assert.Equal([(true, true), (false, true)],
            new[] { "aa", "bb" }.Select(s => (uploads.Has(s, 1280, first.Id), uploads.Has(s, 1280, second.Id))));
        // A backdrop in its highest size, too, until a lower one is chosen.
        Assert.True(uploads.Has("aa", 2560, second.Id));
        Assert.Equal(4, _storages.Fake.CallCount("PutBytesAsync"));
        var reader = new ChangeReader(_db.Database);
        var seen = reader.LastSeq();
        store.SetImage(own.Id, ImageType.Backdrop, 0, "aa", 1920);
        await _publisher.EnsureForChangesAsync(reader.Read(seen).Changes, default);
        Assert.True(uploads.Has("aa", 1920, second.Id));
        Assert.Equal(5, _storages.Fake.CallCount("PutBytesAsync"));
    }

    [Fact]
    public async Task Another_image_location_sends_the_pictures_and_the_cover_again_with_the_next_change()
    {
        _storages.AddStreaming();
        var second = _storages.AddStreaming(makeDefault: false, bucket: "other");
        var store = new LibraryStore(_db.Database);
        var library = store.CreateLibrary("图", LibraryCategory.Video);
        AddCached("aa");
        AddCached("bb");
        ImageInfo("bb");
        var item = store.CreateItem(ItemRecord.New(library.Id, null, ItemKind.Video, "A"));
        AddItemImage(item.Id, "aa");
        var reader = new ChangeReader(_db.Database);
        var seen = reader.LastSeq();
        store.SetLibraryImage(library.Id, "bb");
        await _publisher.EnsureForChangesAsync(reader.Read(seen).Changes, default);
        Assert.Equal(["images/aa/1280", "images/bb/1280"], _storages.Fake.Keys);

        seen = reader.LastSeq();
        store.SetLocations(library.Id, new LibraryLocations(Image: second.Id));
        await _publisher.EnsureForChangesAsync(reader.Read(seen).Changes, default);

        var uploads = new ImageUploadStore(_db.Database);
        Assert.True(uploads.Has("aa", 1280, second.Id) && uploads.Has("bb", 1280, second.Id));
        Assert.Equal(0, _storages.Fake.CallCount("DeleteAsync"));
    }

    [Fact]
    public async Task A_scaled_copy_is_kept_and_used_again_without_the_original()
    {
        _storages.AddStreaming();
        AddCached("aa");
        AddCached("small", 100, 80);
        await _publisher.EnsureForChangesAsync([ItemImageChange("aa"), ItemImageChange("small")], default);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_db.Directory, "scaled"), "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(_db.Directory, "scaled", "aa", "aa-1280.jpg"), file);
        Assert.Equal(_storages.Fake.Content("images/aa/1280"), File.ReadAllBytes(file));

        _cache.Clear();
        _storages.AddStreaming(bucket: "other");
        await _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default);
        Assert.Equal(3, _storages.Fake.CallCount("PutBytesAsync"));
    }

    [Fact]
    public async Task Upload_failure_propagates_and_is_not_marked()
    {
        var streaming = _storages.AddStreaming();
        AddCached("aa");
        _storages.Fake.ThrowOn.Add("PutBytesAsync");

        await Assert.ThrowsAsync<IOException>(() => _publisher.EnsureForChangesAsync([ItemImageChange("aa")], default));

        Assert.False(new ImageUploadStore(_db.Database).Has("aa", 1280, streaming.Id));
    }
}
