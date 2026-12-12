using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>Per-attempt outputs: ids and prefixes, retiring the old output, the 未分类 item and releasing held purges.</summary>
public sealed class OutputLifecycleTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TranscodeStore _store;
    private readonly string _sha;

    public OutputLifecycleTests()
    {
        _store = new TranscodeStore(_db.Database);
        _sha = _db.AddVideo();
    }

    public void Dispose() => _db.Dispose();

    private string Text(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    private void Claim(string id, string fileName = "Movie One.mkv", string? storage = "st")
    {
        if (_store.Get(id) == null)
            _store.Add(id, _sha, fileName, null, "p", "{}", JobState.Queued);
        else
            _db.Execute("UPDATE TranscodeJob SET State = 'Queued' WHERE Id = $id", ("$id", id));
        _db.Execute("UPDATE TranscodeJob SET OutputStorageId = $s WHERE Id = $id", ("$s", storage), ("$id", id));
        Assert.Equal(id, _store.TryClaim("w")?.Id);
    }

    [Fact]
    public void Completion_records_the_output_of_this_attempt()
    {
        Claim("job");
        Assert.True(_store.Complete("job", "w", "{\"a\":1}"));
        Assert.Equal("job-1|job|st|media/job-1/", Text("SELECT Id || '|' || JobId || '|' || StorageId || '|' || Prefix FROM TranscodeOutput"));
        Assert.Equal("job-1", Text($"SELECT OutputId FROM File WHERE Sha256 = '{_sha}'"));
        Assert.Equal("media/job-1/", Assert.Single(_store.ListOutputs()).Prefix);
    }

    [Fact]
    public void Progress_reports_refresh_lists_but_do_not_count_as_content_changes()
    {
        Claim("job");
        int changed = 0, content = 0;
        _store.Changed += () => changed++;
        _store.ContentChanged += () => content++;

        Assert.True(_store.ReportProgress("job", "w", "Transcoding", 40, 1.5));
        Assert.True(_store.ReportProgress("job", "w", "Uploading", 90, null));
        _store.BeginProcessing("job", "w");
        Assert.Equal((3, 0), (changed, content));

        Assert.True(_store.Complete("job", "w", "{}"));
        Assert.Equal((4, 1), (changed, content));
    }

    [Fact]
    public void Each_attempt_gets_its_own_prefix_and_the_older_one_is_retired_and_purged_in_an_hour()
    {
        Claim("job");
        _store.Complete("job", "w", "{}");
        Claim("job");  // claimed again: attempt 2
        _store.Complete("job", "w", "{}");

        Assert.Equal("job-2", Text($"SELECT OutputId FROM File WHERE Sha256 = '{_sha}'"));
        Assert.Equal("1", Text("SELECT Retired FROM TranscodeOutput WHERE Id = 'job-1'"));
        Assert.Equal("0", Text("SELECT Retired FROM TranscodeOutput WHERE Id = 'job-2'"));
        Assert.Equal("media/job-2/", Assert.Single(_store.ListOutputs()).Prefix);

        var purge = Assert.Single(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddHours(2)));
        Assert.Equal(("st", "media/job-1/", true, "retired"), (purge.StorageId, purge.Target, purge.IsPrefix, purge.Reason));
        // Not before an hour has passed (the old stream may still be playing).
        Assert.Empty(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddMinutes(55)));
        Assert.NotEmpty(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddMinutes(65)));
    }

    [Fact]
    public void An_output_without_a_storage_is_retired_without_a_purge_row()
    {
        Claim("job", storage: null);
        _store.Complete("job", "w", "{}");
        Claim("job", storage: null);
        _store.Complete("job", "w", "{}");
        Assert.Equal("1", Text("SELECT Retired FROM TranscodeOutput WHERE Id = 'job-1'"));
        Assert.Equal("0", Text("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public void A_finished_video_in_no_library_gets_an_item_in_the_unsorted_library()
    {
        Claim("job", "Movie One.mkv");
        _store.Complete("job", "w", "{}");

        var items = new LibraryStore(_db.Database).ListItems(LibraryStore.UnsortedId);
        var item = Assert.Single(items);
        Assert.True(Guid.TryParse(item.Id, out _));
        Assert.Equal((ItemKind.Video, "Movie One", (string?)null), (item.Kind, item.Name, item.ParentId));
        Assert.Equal(_sha, new LibraryStore(_db.Database).GetSource(item.Id));

        // The id is not derived from the hash: it is kept when the file is replaced (rekeyed).
        var newSha = new string('f', 64);
        FileRekey.Run(_db.Database, _sha, new FileRecord(newSha, 5, DateTimeOffset.UnixEpoch, "video/x-matroska"), null, "x.mkv", []);
        Assert.Equal(newSha, new LibraryStore(_db.Database).GetSource(item.Id));
    }

    [Fact]
    public void The_unsorted_item_is_named_after_the_file_title_when_one_is_set()
    {
        _db.Execute("INSERT INTO MediaEdit (Sha256, Stream, TrackIndex, Field, Value) VALUES ($sha, 'file', 0, 'title', '自定义标题')", ("$sha", _sha));
        Claim("job");
        _store.Complete("job", "w", "{}");
        Assert.Equal("自定义标题", Assert.Single(new LibraryStore(_db.Database).ListItems(LibraryStore.UnsortedId)).Name);
    }

    [Fact]
    public void A_second_completion_or_a_filed_video_adds_no_unsorted_item()
    {
        var library = new LibraryStore(_db.Database).CreateLibrary("电影", LibraryCategory.Video);
        var item = new LibraryStore(_db.Database).CreateItems([(ItemRecord.New(library.Id, null, ItemKind.Video, "已归类") with { SortOrder = -1 }, _sha)]);
        Claim("job");
        _store.Complete("job", "w", "{}");
        Assert.Empty(new LibraryStore(_db.Database).ListItems(LibraryStore.UnsortedId));
        Assert.Single(item);

        // Unfiled and completed twice: still a single unsorted item.
        var other = _db.AddVideo();
        _store.Add("j2", other, "b.mkv", null, "p", "{}", JobState.Queued);
        Assert.Equal("j2", _store.TryClaim("w")?.Id);
        _store.Complete("j2", "w", "{}");
        _db.Execute("UPDATE TranscodeJob SET State = 'Queued' WHERE Id = 'j2'");
        _store.TryClaim("w");
        _store.Complete("j2", "w", "{}");
        Assert.Single(new LibraryStore(_db.Database).ListItems(LibraryStore.UnsortedId));
    }

    [Fact]
    public void A_new_output_releases_the_purges_waiting_for_this_file()
    {
        var purge = new PurgeStore(_db.Database);
        purge.Add("arc", ".replaced/old.ts", false, "trash", DateTimeOffset.UtcNow.AddDays(30), afterOutputOf: _sha);
        purge.Add("arc", ".replaced/other.ts", false, "trash", DateTimeOffset.UtcNow.AddDays(30), afterOutputOf: new string('9', 64));
        Assert.Empty(purge.Due(DateTimeOffset.UtcNow));

        Claim("job");
        _store.Complete("job", "w", "{}");

        var due = Assert.Single(purge.Due(DateTimeOffset.UtcNow));
        Assert.Equal(".replaced/old.ts", due.Target);
        Assert.Equal(1, Convert.ToInt32(Text("SELECT count(*) FROM PendingPurge WHERE AfterOutputOf IS NOT NULL")));
    }

    [Fact]
    public void Failing_or_losing_a_job_does_not_create_an_output_or_retire_the_old_one()
    {
        Claim("job");
        _store.Complete("job", "w", "{}");
        Claim("job");
        Assert.True(_store.Fail("job", "w", "boom", null));
        Assert.Equal("job-1", Text($"SELECT OutputId FROM File WHERE Sha256 = '{_sha}'"));
        Assert.Equal("0", Text("SELECT Retired FROM TranscodeOutput WHERE Id = 'job-1'"));
        Assert.Equal("1", Text("SELECT count(*) FROM TranscodeOutput"));
    }
}
