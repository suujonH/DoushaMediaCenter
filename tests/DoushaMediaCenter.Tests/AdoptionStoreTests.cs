using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>AdoptionStore, LibraryStore.EnsureUnsorted and the AdoptedEncode interplay with TranscodeStore / FileRekey.</summary>
public sealed class AdoptionStoreTests
{
    private static readonly VideoRung Rung = new("720p", "h264", 1280, 720, 22, 4000);

    private static AdoptionRecord Record(string sha, string id = "id1", string? job = "job1", bool auto = true,
        AdoptionState state = AdoptionState.Packaging) =>
        new(sha, id, job, auto, "q1", Rung, 4, 22.5, ProbeEncoder.Gpu, "enc.mp4", "pkg", state, null, null,
            DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_500));

    private static string Text(TestDatabase db, string sql)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    [Fact]
    public void Put_and_Get_round_trip_every_field()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var record = Record(sha);
        store.Put(record);

        Assert.Equal(record, store.Get(sha));
        Assert.Null(store.Get(new string('z', 64)));
    }

    [Fact]
    public void Put_overwrites_the_same_file_and_raises_Changed()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var changed = 0;
        store.Changed += () => changed++;
        store.Put(Record(sha));
        store.Put(Record(sha, id: "id2", job: null, auto: false) with { Crf = 30, Encoder = ProbeEncoder.Cpu });

        var got = Assert.Single(store.List());
        Assert.Equal(("id2", null, false, 30.0, ProbeEncoder.Cpu), (got.Id, got.JobId, got.AutoConfirm, got.Crf, got.Encoder));
        Assert.Equal(2, changed);
    }

    [Fact]
    public void SetState_needs_matching_Id_and_from_state()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(sha));
        var changed = 0;
        store.Changed += () => changed++;

        Assert.False(store.SetState(sha, "other", null, AdoptionState.Ready));
        Assert.False(store.SetState(sha, "id1", AdoptionState.Uploading, AdoptionState.Ready));
        Assert.Equal(0, changed);
        Assert.Equal(AdoptionState.Packaging, store.Get(sha)!.State);

        Assert.True(store.SetState(sha, "id1", AdoptionState.Packaging, AdoptionState.Failed, "boom"));
        Assert.Equal(1, changed);
        var got = store.Get(sha)!;
        Assert.Equal((AdoptionState.Failed, "boom"), (got.State, got.Error));

        Assert.True(store.SetState(sha, "id1", null, AdoptionState.Ready));
        Assert.Null(store.Get(sha)!.Error);
    }

    [Fact]
    public void ClearAutoConfirm_and_WaitingJobIds()
    {
        using var db = new TestDatabase();
        var a = db.AddVideo();
        var b = db.AddVideo();
        var c = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(a, "ia", "ja", auto: true));
        store.Put(Record(b, "ib", "jb", auto: false));
        store.Put(Record(c, "ic", null, auto: true));

        Assert.Equal(["ja"], store.WaitingJobIds());

        var changed = 0;
        store.Changed += () => changed++;
        Assert.False(store.ClearAutoConfirm(a, "wrong"));
        Assert.False(store.ClearAutoConfirm(b, "ib"));
        Assert.Equal(0, changed);
        Assert.True(store.ClearAutoConfirm(a, "ia"));
        Assert.False(store.ClearAutoConfirm(a, "ia"));
        Assert.Equal(1, changed);
        Assert.Empty(store.WaitingJobIds());
    }

    [Fact]
    public void ResetInterrupted_returns_packaging_and_puts_uploads_back_to_Ready()
    {
        using var db = new TestDatabase();
        var a = db.AddVideo();
        var b = db.AddVideo();
        var c = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(a, "ia", state: AdoptionState.Packaging));
        store.Put(Record(b, "ib", state: AdoptionState.Uploading));
        store.Put(Record(c, "ic", state: AdoptionState.Uploaded));

        var packaging = store.ResetInterrupted();

        Assert.Equal(a, Assert.Single(packaging).Sha256);
        Assert.Equal(AdoptionState.Ready, store.Get(b)!.State);
        Assert.Equal(AdoptionState.Uploaded, store.Get(c)!.State);
        Assert.Equal(AdoptionState.Packaging, store.Get(a)!.State);
    }

    [Fact]
    public void List_skips_a_row_with_a_broken_rung()
    {
        using var db = new TestDatabase();
        var a = db.AddVideo();
        var b = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(a, "ia"));
        store.Put(Record(b, "ib"));
        db.Execute("UPDATE AdoptedEncode SET Rung = 'not json' WHERE Sha256 = $sha", ("$sha", a));

        Assert.Equal(b, Assert.Single(store.List()).Sha256);
    }

    [Fact]
    public void CommitUpload_refuses_when_not_Uploading_or_replaced_and_writes_nothing()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        store.Put(Record(sha, state: AdoptionState.Ready));

        Assert.False(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "a.mkv", transcode));
        store.SetState(sha, "id1", null, AdoptionState.Uploading);
        Assert.False(store.CommitUpload(sha, "replaced", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "a.mkv", transcode));

        Assert.Equal("0", Text(db, "SELECT count(*) FROM TranscodeOutput"));
        Assert.Equal("", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal(AdoptionState.Uploading, store.Get(sha)!.State);
    }

    [Fact]
    public void CommitUpload_writes_the_output_and_marks_Uploaded()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        store.Put(Record(sha, state: AdoptionState.Uploading));
        var content = 0;
        var changed = 0;
        transcode.ContentChanged += () => content++;
        store.Changed += () => changed++;

        Assert.True(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{\"m\":1}", "a.mkv", transcode));

        Assert.Equal($"adopt-1|{sha}|job1|st|media/adopt-1/|{{\"m\":1}}|0",
            Text(db, "SELECT Id || '|' || Sha256 || '|' || JobId || '|' || StorageId || '|' || Prefix || '|' || Manifest || '|' || Retired FROM TranscodeOutput"));
        Assert.Equal("adopt-1", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        var got = store.Get(sha)!;
        Assert.Equal((AdoptionState.Uploaded, "adopt-1", null), (got.State, got.OutputId, got.Error));
        Assert.Equal(1, content);
        Assert.Equal(1, changed);
        Assert.Equal("adopt-1", transcode.CurrentOutput(sha)?.Id);
        // The file had no item: it is now reachable from 未分类.
        Assert.Equal("1", Text(db, $"SELECT count(*) FROM ItemFile WHERE Sha256 = '{sha}'"));
    }

    [Fact]
    public void A_worker_Complete_after_an_adopted_upload_retires_it_and_queues_its_purge()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        store.Put(Record(sha, state: AdoptionState.Uploading));
        transcode.Add("job1", sha, "movie.mkv", null, "p", "{}", JobState.Queued);
        db.Execute("UPDATE TranscodeJob SET OutputStorageId = 'st' WHERE Id = 'job1'");
        Assert.True(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "movie.mkv", transcode));

        Assert.Equal("job1", transcode.TryClaim("w")?.Id);
        Assert.True(transcode.Complete("job1", "w", "{\"v\":2}"));

        Assert.Equal("job1-1", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal("1", Text(db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'adopt-1'"));
        Assert.Equal("media/adopt-1/|retired",
            Text(db, "SELECT Target || '|' || Reason FROM PendingPurge WHERE StorageId = 'st' AND Target = 'media/adopt-1/'"));
        Assert.Equal("job1-1", transcode.CurrentOutput(sha)?.Id);
    }

    [Fact]
    public void CommitUpload_after_a_worker_output_is_Superseded_and_changes_nothing()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        transcode.Add("job1", sha, "movie.mkv", null, "p", "{}", JobState.Queued);
        db.Execute("UPDATE TranscodeJob SET OutputStorageId = 'st' WHERE Id = 'job1'");
        Assert.Equal("job1", transcode.TryClaim("w")?.Id);
        Assert.True(transcode.Complete("job1", "w", "{}"));
        // Even an output that completed long before the setting counts.
        db.Execute("UPDATE TranscodeOutput SET CompletedAt = 1");
        store.Put(Record(sha, state: AdoptionState.Uploading));
        store.HoldPartial("st", "media/adopt-1/");

        Assert.False(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "movie.mkv", transcode));

        Assert.Equal("job1-1", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal("0", Text(db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'job1-1'"));
        Assert.Equal("1", Text(db, "SELECT count(*) FROM TranscodeOutput"));
        Assert.Equal(AdoptionState.Superseded, store.Get(sha)!.State);
        // The held prefix is still there for the caller to release.
        Assert.Equal("1", Text(db, "SELECT count(*) FROM PendingPurge WHERE Target = 'media/adopt-1/'"));
    }

    [Fact]
    public void CommitUpload_for_a_completed_job_is_Superseded()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        transcode.Add("job1", sha, "movie.mkv", null, "p", "{}", JobState.Completed);
        store.Put(Record(sha, state: AdoptionState.Uploading));

        Assert.False(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "movie.mkv", transcode));

        Assert.Equal("", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal(AdoptionState.Superseded, store.Get(sha)!.State);
    }

    [Fact]
    public void CommitUpload_replaces_an_older_adopted_output_without_releasing_held_purges()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var transcode = new TranscodeStore(db.Database);
        var purge = new PurgeStore(db.Database);
        purge.Add("st", "archive/x", false, "trash", DateTimeOffset.UtcNow.AddDays(30), afterOutputOf: sha);
        store.Put(Record(sha, state: AdoptionState.Uploading));
        store.HoldPartial("st", "media/adopt-1/");
        Assert.True(store.CommitUpload(sha, "id1", "adopt-1", "job1", "st", "media/adopt-1/", "{}", "movie.mkv", transcode));
        store.SetState(sha, "id1", null, AdoptionState.Uploading);

        Assert.True(store.CommitUpload(sha, "id1", "adopt-2", "job1", "st", "media/adopt-2/", "{}", "movie.mkv", transcode));

        Assert.Equal("adopt-2", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        // Held rows of the sha's next (Worker) output stay held; the commit removed its own hold.
        Assert.Equal("1", Text(db, "SELECT count(*) FROM PendingPurge WHERE AfterOutputOf IS NOT NULL"));
        Assert.Equal("0", Text(db, "SELECT count(*) FROM PendingPurge WHERE Reason = 'partial'"));
    }

    [Fact]
    public void HoldPartial_is_far_in_the_future_until_released_or_recovered_after_a_restart()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        var purge = new PurgeStore(db.Database);
        store.HoldPartial("st", "media/adopt-a/");
        store.HoldPartial("st", "media/adopt-b/");
        Assert.Empty(purge.Due(DateTimeOffset.UtcNow.AddDays(365)));

        store.ReleasePartial("st", "media/adopt-a/");
        Assert.Equal("media/adopt-a/", Assert.Single(purge.Due(DateTimeOffset.UtcNow.AddHours(1))).Target);

        store.ResetInterrupted();
        Assert.Equal(2, purge.Due(DateTimeOffset.UtcNow.AddHours(1)).Count);
    }

    [Fact]
    public void FileRekey_moves_the_adoption_to_the_new_sha()
    {
        using var db = new TestDatabase();
        var old = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(old));

        var newSha = new string('b', 64);
        FileRekey.Run(db.Database, old, new FileRecord(newSha, 2000, DateTimeOffset.UnixEpoch, "video/x-matroska"), null, "a.mkv", []);

        Assert.Null(store.Get(old));
        Assert.Equal("id1", store.Get(newSha)?.Id);
        Assert.Equal("", Text(db, "PRAGMA foreign_key_check"));
    }

    [Fact]
    public void Deleting_the_file_row_deletes_its_adoption()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new AdoptionStore(db.Database);
        store.Put(Record(sha));

        db.Execute("DELETE FROM File WHERE Sha256 = $sha", ("$sha", sha));

        Assert.Null(store.Get(sha));
    }

    [Fact]
    public void EnsureUnsorted_creates_a_video_once_and_raises_Changed()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var library = new LibraryStore(db.Database);
        var changed = 0;
        library.Changed += () => changed++;

        Assert.True(library.EnsureUnsorted(sha, "My Movie.mkv"));
        Assert.Equal(1, changed);
        var item = Assert.Single(library.ListItems(LibraryStore.UnsortedId));
        Assert.Equal(("My Movie", ItemKind.Video), (item.Name, item.Kind));
        Assert.Equal(item.Id, Text(db, $"SELECT ItemId FROM ItemFile WHERE Sha256 = '{sha}'"));

        Assert.False(library.EnsureUnsorted(sha, "My Movie.mkv"));
        Assert.Equal(1, changed);
        Assert.Single(library.ListItems(LibraryStore.UnsortedId));
    }

    [Fact]
    public void EnsureUnsorted_leaves_a_file_that_is_already_in_a_real_library()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var library = new LibraryStore(db.Database);
        var lib = library.CreateLibrary("Movies", LibraryCategory.Video);
        library.CreateItems([(ItemRecord.New(lib.Id, null, ItemKind.Video, "X"), sha)]);
        var changed = 0;
        library.Changed += () => changed++;

        Assert.False(library.EnsureUnsorted(sha, "x.mkv"));

        Assert.Equal(0, changed);
        Assert.Empty(library.ListItems(LibraryStore.UnsortedId));
    }
}
