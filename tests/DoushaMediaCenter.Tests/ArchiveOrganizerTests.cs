using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>ArchiveOrganizer: renames archived files inside the archive storage after the library tree, DB first, never overwriting.</summary>
public sealed class ArchiveOrganizerTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly StorageRecord _archive;
    private readonly LibraryStore _library;
    private readonly FileStore _files;
    private readonly ArchiveOrganizer _organizer;
    private readonly LibraryRecord _lib;

    public ArchiveOrganizerTests()
    {
        _storages = new TestStorages(_db);
        _archive = _storages.AddLocalArchive();
        _library = new LibraryStore(_db.Database);
        _files = new FileStore(_db.Database);
        _organizer = new ArchiveOrganizer(_db.Database, _storages.Store, _storages.Create, new TaskCenter());
        _lib = _library.CreateLibrary("剧集", LibraryCategory.Video);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Asks for one organizing pass. Each pass gets its own organizer: a task's Completion is posted to the UI thread, which
    /// does not run in tests, so a shared organizer would never see its first pass end.
    /// </summary>
    private void Pass() => new ArchiveOrganizer(_db.Database, _storages.Store, _storages.Create, new TaskCenter()).RequestAll();

    private sealed record Archived(string Sha, string Uid, byte[] Bytes);

    private string PathOf(string key) => Path.Combine(_storages.ArchiveRoot, key.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A recorded file with a real archived copy at 未分类/&lt;Uid&gt;.mkv.</summary>
    private Archived AddFile(bool onDisk = true)
    {
        var sha = _db.AddVideo();
        var uid = _files.GetUid(sha)!;
        var bytes = Guid.NewGuid().ToByteArray();
        var key = $"未分类/{uid}.mkv";
        if (onDisk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(key))!);
            File.WriteAllBytes(PathOf(key), bytes);
        }
        _files.SetArchive(sha, _archive.Id, key);
        return new Archived(sha, uid, bytes);
    }

    private ItemRecord Video(string name, string? parent, Archived file, string? library = null, int? year = null) =>
        _library.CreateItems([(ItemRecord.New(library ?? _lib.Id, parent, ItemKind.Video, name) with { SortOrder = -1, Year = year }, file.Sha)])[0];

    private string? KeyOf(Archived file) => _files.GetArchive(file.Sha)?.Key;

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 600; i++)
        {
            if (condition())
                return;
            await Task.Delay(25);
        }
        Assert.Fail("Timed out waiting for " + what);
    }

    /// <summary>Adds a film whose rename shows that a pass has run (a pass handles all files together).</summary>
    private async Task RunPassAsync()
    {
        var marker = AddFile();
        Video("标记", null, marker);
        Pass();
        await Eventually(() => KeyOf(marker) == "标记/标记.mkv", "the organizer pass");
    }

    [Fact]
    public async Task Files_dragged_into_a_media_group_move_to_the_season_layout_and_the_db_follows()
    {
        var media = _library.CreateItem(ItemRecord.New(_lib.Id, null, ItemKind.Collection, "绝命毒师") with { SortOrder = -1 });
        var season = _library.CreateItem(ItemRecord.New(_lib.Id, media.Id, ItemKind.Session, "第 1 季") with { SortOrder = -1 });
        var a = AddFile();
        var b = AddFile();
        Video("试播集", season.Id, a);
        Video("猫在袋子里", season.Id, b);

        Assert.Equal("绝命毒师/Season 01/绝命毒师 - S01E01.mkv", _organizer.TargetKey(a.Sha));
        Assert.Equal("绝命毒师/Season 01/绝命毒师 - S01E02.mkv", _organizer.TargetKey(b.Sha));

        Pass();
        await Eventually(() => KeyOf(a) == "绝命毒师/Season 01/绝命毒师 - S01E01.mkv" && KeyOf(b) == "绝命毒师/Season 01/绝命毒师 - S01E02.mkv", "the move");
        Assert.Equal(a.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(a)!)));
        Assert.Equal(b.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(b)!)));
        Assert.False(File.Exists(PathOf($"未分类/{a.Uid}.mkv")));
        Assert.Equal(_organizer.TargetKey(a.Sha), KeyOf(a));
    }

    [Fact]
    public async Task A_file_is_renamed_to_its_work_number_once_it_has_one()
    {
        var file = AddFile();
        var item = Video("很长的标题", null, file, year: 2024);
        _library.SetArchiveField(_lib.Id, Scraping.MetaFields.Number);
        Pass();
        await Eventually(() => KeyOf(file) == "很长的标题 (2024)/很长的标题 (2024).mkv", "the title");
        var scrapes = new ScrapeStore(_db.Database);
        scrapes.SetFields(item.Id, [new(Scraping.MetaFields.Number, "ABC-123", null, Removed: true)]);
        Assert.Equal(KeyOf(file), _organizer.TargetKey(file.Sha));
        scrapes.SetFields(item.Id, [new(Scraping.MetaFields.Number, "ABC-123", null)]);
        Pass();
        await Eventually(() => KeyOf(file) == "ABC-123/ABC-123.mkv", "the number");
        Assert.Equal(file.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(file)!)));
        Assert.False(Directory.Exists(PathOf("很长的标题 (2024)")));
    }

    [Fact]
    public async Task A_file_moved_back_to_the_unsorted_library_returns_to_its_uid_name()
    {
        var file = AddFile();
        var item = Video("某电影", null, file, year: 2001);
        Pass();
        await Eventually(() => KeyOf(file) == "某电影 (2001)/某电影 (2001).mkv", "the film move");

        _library.MoveItem(item.Id, LibraryStore.UnsortedId, null, 0);
        Pass();
        await Eventually(() => KeyOf(file) == $"未分类/{file.Uid}.mkv", "the move back");
        Assert.Equal(file.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(file)!)));
    }

    [Fact]
    public async Task A_file_whose_item_is_deleted_returns_to_the_unsorted_folder()
    {
        var media = _library.CreateItem(ItemRecord.New(_lib.Id, null, ItemKind.Collection, "系列") with { SortOrder = -1 });
        var file = AddFile();
        Video("第一集", media.Id, file);
        _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, Prefix, Manifest, CompletedAt) VALUES ('o', $sha, 'j', 'media/o/', '{}', 1)", ("$sha", file.Sha));
        _db.Execute("UPDATE File SET OutputId = 'o' WHERE Sha256 = $sha", ("$sha", file.Sha));
        Pass();
        await Eventually(() => KeyOf(file) == "系列/系列.mkv", "the filing");

        _library.DeleteItem(media.Id);
        Pass();
        await Eventually(() => KeyOf(file) == $"未分类/{file.Uid}.mkv", "the move back");
        Assert.True(File.Exists(PathOf(KeyOf(file)!)));
    }

    [Fact]
    public async Task Two_files_wanting_the_same_name_get_a_numbered_suffix_and_none_is_lost()
    {
        var a = AddFile();
        var b = AddFile();
        Video("片", null, a);
        Video("片", null, b);
        Pass();
        await Eventually(() => KeyOf(a) != $"未分类/{a.Uid}.mkv" && KeyOf(b) != $"未分类/{b.Uid}.mkv", "both moves");

        Assert.Equal(["片/片 (2).mkv", "片/片.mkv"], new[] { KeyOf(a)!, KeyOf(b)! }.Order(StringComparer.Ordinal));
        Assert.Equal(a.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(a)!)));
        Assert.Equal(b.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(b)!)));
    }

    [Fact]
    public async Task An_existing_target_in_the_storage_is_never_overwritten()
    {
        var file = AddFile();
        Video("片", null, file);
        // A file nobody knows about sits at the target already.
        Directory.CreateDirectory(PathOf("片"));
        await File.WriteAllBytesAsync(PathOf("片/片.mkv"), [9, 9, 9]);

        await RunPassAsync();

        Assert.Equal([9, 9, 9], await File.ReadAllBytesAsync(PathOf("片/片.mkv")));
        Assert.Equal($"未分类/{file.Uid}.mkv", KeyOf(file));
        Assert.Equal(file.Bytes, await File.ReadAllBytesAsync(PathOf(KeyOf(file)!)));
    }

    [Fact]
    public async Task A_failed_move_leaves_the_db_unchanged_and_the_other_files_still_move()
    {
        var missing = AddFile(onDisk: false);  // the db says it is archived, the storage has nothing: the move throws
        Video("丢失的片", null, missing);

        await RunPassAsync();

        Assert.Equal($"未分类/{missing.Uid}.mkv", KeyOf(missing));
        Assert.False(File.Exists(PathOf("丢失的片/丢失的片.mkv")));
    }

    [Fact]
    public async Task A_file_whose_archive_stage_is_running_is_skipped()
    {
        var busy = AddFile();
        Video("忙碌的片", null, busy);
        var store = new TranscodeStore(_db.Database);
        store.Add("job", busy.Sha, "busy.mkv", null, "p", "{}", JobState.Pending);
        store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Running, 10));

        await RunPassAsync();
        Assert.Equal($"未分类/{busy.Uid}.mkv", KeyOf(busy));
        Assert.True(File.Exists(PathOf(KeyOf(busy)!)));

        // Once the stage is no longer running, the next pass moves it.
        store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Done, 100));
        Pass();
        await Eventually(() => KeyOf(busy) == "忙碌的片/忙碌的片.mkv", "the move after the stage ended");
    }

    [Fact]
    public async Task Files_not_archived_in_the_archive_storage_are_left_alone()
    {
        var other = _storages.Store.Add(StorageRecord.New(StorageKind.Local) with { Path = Path.Combine(_db.Directory, "elsewhere") });
        var file = AddFile();
        _files.SetArchive(file.Sha, other.Id, $"未分类/{file.Uid}.mkv");
        Video("别处的片", null, file);
        Assert.Null(_organizer.TargetKey(file.Sha));

        await RunPassAsync();
        Assert.Equal(new FileArchive(other.Id, $"未分类/{file.Uid}.mkv"), _files.GetArchive(file.Sha));
        Assert.True(File.Exists(PathOf($"未分类/{file.Uid}.mkv")));
    }

    [Fact]
    public void TargetKey_is_null_without_an_archive_record_and_the_current_key_for_unsorted_files()
    {
        var file = AddFile();
        Assert.Equal($"未分类/{file.Uid}.mkv", _organizer.TargetKey(file.Sha));
        var unknown = _db.AddVideo();
        Assert.Null(_organizer.TargetKey(unknown));
    }

    [Fact]
    public async Task Episodes_moving_up_by_one_take_over_each_others_names()
    {
        var media = _library.CreateItem(ItemRecord.New(_lib.Id, null, ItemKind.Collection, "剧") with { SortOrder = -1 });
        var season = _library.CreateItem(ItemRecord.New(_lib.Id, media.Id, ItemKind.Session, "第一季") with { SortOrder = -1, Number = 1 });
        var files = Enumerable.Range(0, 4).Select(_ => AddFile()).ToList();
        foreach (var file in files)
            Video("集", season.Id, file);
        string Name(int n) => $"剧/Season 01/剧 - S01E0{n}.mkv";
        Pass();
        await Eventually(() => files.Select((f, i) => KeyOf(f) == Name(i + 1)).All(x => x), "the first names");

        var first = _library.CreateItem(ItemRecord.New(_lib.Id, season.Id, ItemKind.Video, "无文件") with { SortOrder = -1 });
        _library.MoveItem(first.Id, _lib.Id, season.Id, 0);
        Pass();
        await Eventually(() => files.Select((f, i) => KeyOf(f) == Name(i + 2)).All(x => x), "the shifted names");
        Assert.All(files, f => Assert.Equal(f.Bytes, File.ReadAllBytes(PathOf(KeyOf(f)!))));
    }

    [Fact]
    public async Task A_chosen_folder_takes_the_files_and_the_default_brings_them_back()
    {
        var media = _library.CreateItem(ItemRecord.New(_lib.Id, null, ItemKind.Collection, "剧") with { SortOrder = -1, Year = 2023 });
        var season = _library.CreateItem(ItemRecord.New(_lib.Id, media.Id, ItemKind.Session, "第一季") with { SortOrder = -1, Number = 1 });
        var file = AddFile();
        Video("一", season.Id, file);
        Pass();
        await Eventually(() => KeyOf(file) == "剧 (2023)/Season 01/剧 (2023) - S01E01.mkv", "the default folder");

        Assert.Equal("剧 (2023)", ArchiveNaming.FolderOf(_library.GetItem(media.Id)!, null, new Dictionary<string, string>()));
        _library.SetArchiveFolder(media.Id, "美剧/波西");
        // Saving the metadata keeps it.
        _library.UpdateItem(_library.GetItem(media.Id)! with { Overview = "x" });
        Pass();
        await Eventually(() => KeyOf(file) == "美剧/波西/Season 01/剧 (2023) - S01E01.mkv", "the chosen folder");
        Assert.Equal(file.Bytes, File.ReadAllBytes(PathOf(KeyOf(file)!)));
        Assert.False(Directory.Exists(PathOf("剧 (2023)")));

        _library.SetArchiveFolder(media.Id, null);
        Pass();
        await Eventually(() => KeyOf(file) == "剧 (2023)/Season 01/剧 (2023) - S01E01.mkv", "the way back");
    }

    [Theory]
    [InlineData(@"\\nas\Media\美剧\波西", "美剧/波西")]
    [InlineData(@"\\NAS\media\美剧\", "美剧")]
    [InlineData("美剧/波西", "美剧/波西")]
    [InlineData(@"美剧\..\电影", "电影")]
    [InlineData(@"\\nas\Media", null)]
    [InlineData("", null)]
    [InlineData(@"..\别处", "别处")]  // Windows does not go above a share
    [InlineData(@"\\nas\MediaOther\x", null)]
    [InlineData(@"D:\x", null)]
    [InlineData("a:b", null)]
    [InlineData("a?b", null)]
    [InlineData(".replaced/x", null)]
    public void A_typed_folder_must_be_inside_the_archive(string text, string? expected)
    {
        Assert.Equal(expected, ArchiveFolder.Parse(@"\\nas\Media", text, out var error));
        Assert.Equal(expected == null, error != null);
        Assert.Null(ArchiveFolder.Parse(@"D:\Media", @"..\别处", out _));
    }
}
