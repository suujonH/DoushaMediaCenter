using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

/// <summary>Per-attempt outputs (File.OutputId) and FileRekey carrying the v14 File columns.</summary>
public sealed class OutputAndRekeyTests
{
    private static string Text(TestDatabase db, string sql)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    private static string CompleteJob(TestDatabase db, TranscodeStore store, string id, string sha, string manifest, string storage = "st")
    {
        store.Add(id, sha, "movie.mkv", null, "p", "{}", JobState.Queued);
        db.Execute("UPDATE TranscodeJob SET OutputStorageId = $s WHERE Id = $id", ("$s", storage), ("$id", id));
        var claimed = store.TryClaim("w");
        Assert.Equal(id, claimed?.Id);
        Assert.True(store.Complete(id, "w", manifest));
        return id;
    }

    [Fact]
    public void Complete_records_a_per_job_output_and_points_the_file_at_it()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new TranscodeStore(db.Database);
        CompleteJob(db, store, "job1", sha, "{\"v\":1}");

        Assert.Equal("job1-1", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal($"job1-1|{sha}|st|media/job1-1/|0", Text(db, "SELECT Id || '|' || Sha256 || '|' || StorageId || '|' || Prefix || '|' || Retired FROM TranscodeOutput"));
        Assert.Equal("job1", Text(db, "SELECT JobId FROM TranscodeOutput"));
        var listed = Assert.Single(store.ListOutputs());
        Assert.Equal((sha, "media/job1-1/", "st"), (listed.Sha256, listed.Prefix, listed.StorageId));
    }

    [Fact]
    public void A_newer_completion_retires_the_older_output_and_keeps_both_rows()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new TranscodeStore(db.Database);
        CompleteJob(db, store, "job1", sha, "{\"v\":1}");
        CompleteJob(db, store, "job2", sha, "{\"v\":2}");

        Assert.Equal("job2-1", Text(db, $"SELECT OutputId FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal("2", Text(db, "SELECT count(*) FROM TranscodeOutput"));
        Assert.Equal("1", Text(db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'job1-1'"));
        Assert.Equal("0", Text(db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'job2-1'"));
        var listed = Assert.Single(store.ListOutputs());
        Assert.Equal(("job2", "{\"v\":2}"), (listed.JobId, listed.Manifest));
    }

    [Fact]
    public void Completing_the_same_job_twice_does_not_duplicate_the_output()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new TranscodeStore(db.Database);
        CompleteJob(db, store, "job1", sha, "{}");
        Assert.False(store.Complete("job1", "w", "{}")); // no longer running
        Assert.Equal("1", Text(db, "SELECT count(*) FROM TranscodeOutput"));
        Assert.Equal("0", Text(db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'job1-1'"));
    }

    [Fact]
    public void Rekey_carries_uid_archive_columns_and_output()
    {
        using var db = new TestDatabase();
        var old = db.AddVideo();
        var store = new TranscodeStore(db.Database);
        CompleteJob(db, store, "job1", old, "{}");
        db.Execute("UPDATE File SET Uid = 'uid-1', ArchiveStorageId = 'store', ArchivePath = '未分类/uid-1.mkv' WHERE Sha256 = $sha", ("$sha", old));

        var newSha = new string('b', 64);
        FileRekey.Run(db.Database, old, new FileRecord(newSha, 2000, DateTimeOffset.UnixEpoch, "video/x-matroska"), null, "a.mkv", []);

        Assert.Equal("0", Text(db, $"SELECT count(*) FROM File WHERE Sha256 = '{old}'"));
        Assert.Equal("uid-1|store|未分类/uid-1.mkv|job1-1",
            Text(db, $"SELECT Uid || '|' || ArchiveStorageId || '|' || ArchivePath || '|' || OutputId FROM File WHERE Sha256 = '{newSha}'"));
        Assert.Equal(newSha, Text(db, "SELECT Sha256 FROM TranscodeJob WHERE Id = 'job1'"));
        Assert.Equal("", Text(db, "PRAGMA foreign_key_check"));
    }

    [Fact]
    public void Rekey_can_replace_the_archive_path()
    {
        using var db = new TestDatabase();
        var old = db.AddVideo();
        db.Execute("UPDATE File SET Uid = 'uid-2', ArchiveStorageId = 'store', ArchivePath = 'x/old.mkv' WHERE Sha256 = $sha", ("$sha", old));
        var newSha = new string('c', 64);
        FileRekey.Run(db.Database, old, new FileRecord(newSha, 1, DateTimeOffset.UnixEpoch, "video/mp4"), null, "a.mp4", [], "x/new.mp4");
        Assert.Equal("uid-2|x/new.mp4", Text(db, $"SELECT Uid || '|' || ArchivePath FROM File WHERE Sha256 = '{newSha}'"));
    }

    [Fact]
    public void Rekey_of_an_unknown_file_throws()
    {
        using var db = new TestDatabase();
        Assert.Throws<InvalidOperationException>(() =>
            FileRekey.Run(db.Database, new string('d', 64), new FileRecord(new string('e', 64), 1, DateTimeOffset.UnixEpoch, "video/mp4"), null, "x", []));
    }
}
