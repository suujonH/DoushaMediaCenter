using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Tests;

/// <summary>PendingPurge queue (PurgeStore) and the PurgeService that works through it.</summary>
public sealed class PurgeTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly StorageRecord _streaming;
    private readonly PurgeStore _purge;

    public PurgeTests()
    {
        _storages = new TestStorages(_db);
        _storages.AddLocalArchive();
        _streaming = _storages.AddStreaming();
        _purge = new PurgeStore(_db.Database);
    }

    public void Dispose() => _db.Dispose();

    private PurgeService Service(Func<StorageRecord, IStorageClient>? factory = null) => new(_purge, _storages.Store, factory ?? _storages.Create);

    private long Number(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static readonly DateTimeOffset Past = DateTimeOffset.UtcNow.AddMinutes(-1);

    [Fact]
    public void Rows_are_due_only_once_their_time_has_come()
    {
        _purge.Add(_streaming.Id, "media/a/", true, "retired", DateTimeOffset.UtcNow.AddHours(1));
        _purge.Add(_streaming.Id, "media/b/", true, "partial", Past);
        var due = Assert.Single(_purge.Due(DateTimeOffset.UtcNow));
        Assert.Equal(("media/b/", true, "partial", 0), (due.Target, due.IsPrefix, due.Reason, due.Attempts));
        Assert.Equal(2, _purge.Due(DateTimeOffset.UtcNow.AddHours(2)).Count);
    }

    [Fact]
    public async Task Due_rows_are_deleted_and_removed_and_future_rows_are_left_alone()
    {
        _storages.Fake.Seed("media/old/video.mp4", [1]);
        _storages.Fake.Seed("media/keep/video.mp4", [2]);
        _storages.Fake.Seed(".trash/file.mkv", [3]);
        _purge.Add(_streaming.Id, "media/old/", true, "retired", Past);
        _purge.Add(_streaming.Id, ".trash/file.mkv", false, "trash", Past);
        _purge.Add(_streaming.Id, "media/keep/", true, "retired", DateTimeOffset.UtcNow.AddHours(1));

        await Service().RunOnceAsync(CancellationToken.None);

        Assert.Equal(["media/keep/video.mp4"], _storages.Fake.Keys);
        Assert.Contains("DeletePrefixAsync media/old/", _storages.Fake.Calls);
        Assert.Contains("DeleteAsync .trash/file.mkv", _storages.Fake.Calls);
        Assert.Equal(1, Number("SELECT count(*) FROM PendingPurge"));
        Assert.Equal(1, Number("SELECT count(*) FROM PendingPurge WHERE Target = 'media/keep/'"));
    }

    [Fact]
    public async Task A_row_held_for_a_new_output_is_not_purged_until_it_is_released()
    {
        var sha = new string('a', 64);
        _storages.Fake.Seed(".replaced/x.ts", [1]);
        _purge.Add(_streaming.Id, ".replaced/x.ts", false, "trash", DateTimeOffset.UtcNow.AddDays(30), afterOutputOf: sha);
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.True(_storages.Fake.Has(".replaced/x.ts"));

        using (var connection = _db.Database.Open())
            PurgeStore.ReleaseAfterOutput(connection, sha, DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds());
        Assert.Equal(0, Number("SELECT count(*) FROM PendingPurge WHERE AfterOutputOf IS NOT NULL"));
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.False(_storages.Fake.Has(".replaced/x.ts"));
        Assert.Equal(0, Number("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public async Task A_failed_delete_stays_queued_and_backs_off_exponentially_up_to_an_hour()
    {
        _purge.Add(_streaming.Id, "media/a/", true, "partial", Past);
        _storages.Fake.ThrowOn.Add("DeletePrefixAsync");

        var before = DateTimeOffset.UtcNow;
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, Number("SELECT Attempts FROM PendingPurge"));
        Assert.Contains("DeletePrefixAsync", Assert.IsType<string>(ReadError()));
        var first = DateTimeOffset.FromUnixTimeMilliseconds(Number("SELECT NotBefore FROM PendingPurge")) - before;
        Assert.InRange(first.TotalMinutes, 1.9, 2.1);
        Assert.Empty(_purge.Due(DateTimeOffset.UtcNow));

        // Second failure: 4 minutes.
        _db.Execute("UPDATE PendingPurge SET NotBefore = 0");
        before = DateTimeOffset.UtcNow;
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, Number("SELECT Attempts FROM PendingPurge"));
        Assert.InRange((DateTimeOffset.FromUnixTimeMilliseconds(Number("SELECT NotBefore FROM PendingPurge")) - before).TotalMinutes, 3.9, 4.1);

        // Many failures: capped at 60 minutes.
        _db.Execute("UPDATE PendingPurge SET NotBefore = 0, Attempts = 12");
        before = DateTimeOffset.UtcNow;
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.Equal(13, Number("SELECT Attempts FROM PendingPurge"));
        Assert.InRange((DateTimeOffset.FromUnixTimeMilliseconds(Number("SELECT NotBefore FROM PendingPurge")) - before).TotalMinutes, 59.9, 60.1);

        // The storage recovers: the next pass deletes it.
        _storages.Fake.ThrowOn.Clear();
        _db.Execute("UPDATE PendingPurge SET NotBefore = 0");
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, Number("SELECT count(*) FROM PendingPurge"));
    }

    private string? ReadError()
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT LastError FROM PendingPurge";
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task A_failure_does_not_stop_the_other_rows()
    {
        _storages.Fake.Seed("media/ok/x", [1]);
        _purge.Add(_streaming.Id, "media/bad", false, "partial", Past);
        _purge.Add(_streaming.Id, "media/ok/", true, "partial", Past.AddSeconds(1));
        _storages.Fake.ThrowOn.Add("DeleteAsync");
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.False(_storages.Fake.Has("media/ok/x"));
        Assert.Equal(1, Number("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public async Task Rows_of_a_deleted_storage_are_dropped_without_touching_any_client()
    {
        _purge.Add("gone-storage", "media/x/", true, "retired", Past);
        var service = Service(_ => throw new InvalidOperationException("no client expected"));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, Number("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public async Task Purging_a_local_archive_folder_removes_the_file()
    {
        var archive = _storages.Store.Archive!;
        var path = Path.Combine(_storages.ArchiveRoot, ".replaced", "old.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        _purge.Add(archive.Id, ".replaced/old.ts", false, "trash", Past);
        await Service().RunOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(path));
        Assert.Equal(0, Number("SELECT count(*) FROM PendingPurge"));
    }
}
