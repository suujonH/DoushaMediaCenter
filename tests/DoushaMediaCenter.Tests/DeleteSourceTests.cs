using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

[Collection(TranscodeStatics.Name)]
public sealed class DeleteSourceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly TaskCenter _tasks = new();
    private readonly TranscodeService _service;
    private readonly JsonSettings<PipelineSettings> _settings;
    private readonly string _sha;
    private readonly string _source;
    private readonly string _archived;
    private readonly string _archiveId;
    private readonly List<string> _recycled = [];
    private readonly Action<string> _previous = TranscodeService.RecycleFile;

    public DeleteSourceTests()
    {
        TranscodeService.RecycleFile = path =>
        {
            _recycled.Add(path);
            File.Delete(path);
        };
        var bytes = RandomNumberGenerator.GetBytes(4096);
        _sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _source = Path.Combine(_db.Directory, "drop", "clip.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(_source)!);
        File.WriteAllBytes(_source, bytes);
        _db.AddVideo(_sha);
        _db.Execute("UPDATE File SET Size = 4096 WHERE Sha256 = $sha", ("$sha", _sha));
        _settings = new JsonSettings<PipelineSettings>($"delete-source-test-{Guid.NewGuid():N}.json");
        _settings.Value.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _storages = new TestStorages(_db);
        _archiveId = _storages.AddLocalArchive().Id;
        _storages.AddStreaming();
        _service = new TranscodeService(_db.Database, _settings, _tasks, new FileRegistry(_db.Database, _tasks), _storages.Store)
        {
            StorageFactory = _storages.Create, SourceDeleteRetry = TimeSpan.FromMilliseconds(50),
        };
        _archived = Path.Combine(_storages.ArchiveRoot, "clip.mkv");
        File.WriteAllBytes(_archived, bytes);
    }

    public void Dispose()
    {
        TranscodeService.RecycleFile = _previous;
        _db.Dispose();
    }

    private void Archived() => new FileStore(_db.Database).SetArchive(_sha, _archiveId, "clip.mkv");

    private void Uploaded()
    {
        _service.Store.Add("job", _sha, "clip.mkv", _source, "p", _service.CreatePlan(_sha, _settings.Value.FindPreset(null)), JobState.Queued);
        _db.Execute("UPDATE TranscodeJob SET OutputStorageId = 'st' WHERE Id = 'job'");
        Assert.Equal("job", _service.Store.TryClaim("w")?.Id);
        Assert.True(_service.Store.Complete("job", "w", "{}"));
    }

    [Fact]
    public async Task Archived_file_is_known_by_its_place_without_reading_it()
    {
        Archived();
        // Other bytes of another length: only the record can tell which file this is.
        File.WriteAllBytes(_archived, [1, 2, 3]);
        Assert.Equal(_sha, _service.Archives.ShaOf(_archived));
        Assert.Null(_service.Archives.ShaOf(_source));
        Assert.Null(_service.Archives.ShaOf(Path.Combine(_storages.ArchiveRoot, "other.mkv")));
        var files = new FileRegistry(_db.Database, _tasks) { ArchivedAs = _service.Archives.ShaOf };
        Assert.Equal(_sha, await files.EnsureRecordedAsync(_archived));
        // The job has no original on this computer: nothing may ever delete the archived copy as one.
        var id = _service.AddRecorded(_sha, _archived, _settings.Value.FindPreset(null), confirm: false);
        Assert.Null(_service.Store.Get(id)!.SourcePath);
    }

    [Fact]
    public void Archived_file_keeps_the_name_it_came_with()
    {
        Archived();
        Assert.Equal("clip.mkv", _service.FileNameOf(_archived));  // nothing better is known
        _service.Store.Add("job", _sha, "原名.mkv", null, "p", _service.CreatePlan(_sha, _settings.Value.FindPreset(null)), JobState.Completed);
        Assert.Equal("原名.mkv", _service.FileNameOf(_archived));
        Assert.Equal("clip.mkv", _service.FileNameOf(_source));  // a file of the user is called what it is called
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            await Task.Delay(25);
        Assert.True(done());
    }

    [Fact]
    public async Task The_source_goes_to_the_recycle_bin_once_uploaded_and_archived()
    {
        Archived();
        Uploaded();

        _service.DeleteLocalSource(_sha);

        await Until(() => !File.Exists(_source) && _recycled.Count == 1);
        Assert.Equal([_source], _recycled);
        Assert.True(File.Exists(_archived));
    }

    [Fact]
    public void The_source_stays_until_both_are_done_or_when_turned_off()
    {
        Assert.Null(_service.SourceToDelete(_sha));
        Uploaded();
        Assert.Null(_service.SourceToDelete(_sha)); // not archived
        Archived();
        Assert.NotNull(_service.SourceToDelete(_sha));

        _settings.Value.DeleteSource = false;
        _service.DeleteLocalSource(_sha);
        Assert.Empty(_tasks.Tasks);

        // A new job reads the file again.
        _service.Store.Add("again", _sha, "clip.mkv", _source, "p", "{}", JobState.Pending);
        Assert.Null(_service.SourceToDelete(_sha));
    }

    [Fact]
    public void An_archived_file_without_a_stream_stays()
    {
        Archived();
        Assert.Null(_service.SourceToDelete(_sha));
    }

    [Fact]
    public async Task A_source_edited_at_the_same_size_stays()
    {
        Archived();
        Uploaded();
        File.WriteAllBytes(_source, RandomNumberGenerator.GetBytes(4096));

        await Run();

        Assert.True(File.Exists(_source));
        Assert.Empty(_recycled);
    }

    [Fact]
    public async Task The_archived_file_itself_is_never_deleted()
    {
        Archived();
        Uploaded();
        _db.Execute("UPDATE TranscodeJob SET SourcePath = $p", ("$p", _archived));
        File.Delete(_source);

        await Run();

        Assert.True(File.Exists(_archived));
        Assert.Empty(_recycled);
    }

    [Fact]
    public async Task A_missing_archive_copy_keeps_the_source_until_it_is_back()
    {
        Archived();
        Uploaded();
        var aside = _archived + ".offline";
        File.Move(_archived, aside);

        _service.DeleteLocalSource(_sha);
        await Task.Delay(300);
        Assert.True(File.Exists(_source));

        File.Move(aside, _archived);
        await Until(() => !File.Exists(_source));
    }

    private async Task Run()
    {
        var (job, path) = _service.SourceToDelete(_sha)!.Value;
        var done = new TaskCompletionSource<bool>();
        _tasks.Enqueue(new DeleteSourceFileTask(_service, job, path, retry => done.TrySetResult(retry)));
        Assert.False(await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
