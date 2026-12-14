using System.Diagnostics;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

[Collection(TranscodeStatics.Name)]
public sealed class ReplaceWithFileTests
{
    private sealed record Fixture(TestDatabase Db, TranscodeService Service, string Sha, string Clip, string Trial, string ArchiveRoot,
        TestStorages Storages, StorageRecord Archive, StorageRecord Streaming)
    {
        public string Uid => new FileStore(Db.Database).GetUid(Sha)!;
    }

    /// <summary>A pending job on a generated clip, plus a different generated "trial" file; null without ffmpeg.</summary>
    private static async Task<Fixture?> CreateAsync(bool objectArchive = false)
    {
        var db = new TestDatabase();
        var drop = Path.Combine(db.Directory, "drop");
        Directory.CreateDirectory(drop);
        var clip = Path.Combine(drop, "clip.ts");
        var trial = Path.Combine(db.Directory, "trial-1.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", clip)
            || !await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "smptebars=size=320x240:rate=25:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", trial))
        {
            db.Dispose();
            return null;
        }

        var sha = await Archive.HashAsync(clip, (_, _, _) => { }, CancellationToken.None);
        var probe = await Ffprobe.ProbeAsync(clip, CancellationToken.None);
        Assert.NotNull(probe?.Video);
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/mp2t', 1)",
            ("$sha", sha), ("$size", new FileInfo(clip).Length));
        new MediaInfoStore(db.Database).Replace(sha, probe! with
        {
            Video = probe.Video! with { BitRate = 1_234_000, Rotation = 0, IsVariableFrameRate = false, IsInterlaced = false },
        });
        LocalPaths.Remember(sha, clip);

        var pipeline = new JsonSettings<PipelineSettings>($"replace-test-{Guid.NewGuid():N}.json");
        var storages = new TestStorages(db);
        var archive = objectArchive
            ? storages.Store.Add(StorageRecord.New(StorageKind.S3) with { Bucket = "arc", Endpoint = "s3.example", AccessKeyId = "AK", SecretAccessKey = "SK" })
            : storages.AddLocalArchive();
        var streaming = storages.AddStreaming();
        var tasks = new TaskCenter();
        var service = new TranscodeService(db.Database, pipeline, tasks, new FileRegistry(db.Database, tasks), storages.Store)
        {
            StorageFactory = storages.Create,
        };
        service.Store.Add("job", sha, "clip.ts", clip, pipeline.Value.FindPreset(null).Name, "{}", JobState.Pending);
        return new Fixture(db, service, sha, clip, trial, storages.ArchiveRoot, storages, archive, streaming);
    }

    private static long Count(TestDatabase db, string sql)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [Fact]
    public async Task Pending_job_is_replaced_by_a_copy_of_the_trial_file()
    {
        var f = await CreateAsync();
        if (f == null)
            return;  // no ffmpeg on this machine
        using var _ = f.Db;
        var trialBytes = await File.ReadAllBytesAsync(f.Trial);
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        string newSha;
        try
        {
            Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
            newSha = await f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false);
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        var local = Path.Combine(Path.GetDirectoryName(f.Clip)!, "clip.mkv");
        Assert.NotEqual(f.Sha, newSha);
        Assert.Equal(newSha, await Archive.HashAsync(f.Trial, (_, _, _) => { }, CancellationToken.None));
        Assert.True(File.Exists(f.Trial), "the trial file is copied, not moved");
        Assert.Equal(trialBytes, await File.ReadAllBytesAsync(local));
        Assert.False(File.Exists(f.Clip));
        Assert.False(File.Exists(local + ".part"));

        Assert.Equal(0, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Equal(1, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{newSha}'"));
        var job = f.Service.Store.Get("job")!;
        Assert.Equal((newSha, "clip.mkv", local, JobState.Pending), (job.Sha256, job.FileName, job.SourcePath, job.State));
        Assert.Equal(local, LocalPaths.Find(newSha));
    }

    [Fact]
    public async Task Missing_content_file_leaves_everything_as_it_was()
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        await Assert.ThrowsAnyAsync<IOException>(() =>
            f.Service.ReplaceWithFileAsync(f.Sha, Path.Combine(f.Db.Directory, "nope.mkv"), remeasure: false));
        Assert.True(File.Exists(f.Clip));
        Assert.Equal(1, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(f.Clip)!, "*.part"));
    }

    /// <summary>Puts the clip into the archive under its Uid and records it (a local folder or the fake object storage).</summary>
    private static string Archived(Fixture f)
    {
        var relative = $"未分类/{f.Uid}.ts";
        if (f.Archive.IsObject)
        {
            var key = ArchiveAccess.FullKey(f.Archive, relative);
            f.Storages.Fake.Seed(key, File.ReadAllBytes(f.Clip));
            new FileStore(f.Db.Database).SetArchive(f.Sha, f.Archive.Id, key);
            return key;
        }
        var path = Path.Combine(f.ArchiveRoot, "未分类", f.Uid + ".ts");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(f.Clip, path);
        new FileStore(f.Db.Database).SetArchive(f.Sha, f.Archive.Id, relative);
        return relative;
    }

    private static void GiveOutput(Fixture f, string jobState = "Completed")
    {
        f.Db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, StorageId, Prefix, Manifest, CompletedAt) " +
                     "VALUES ('job-1', $sha, 'job', $storage, 'media/job-1/', '{}', 1)", ("$sha", f.Sha), ("$storage", f.Streaming.Id));
        f.Db.Execute("UPDATE File SET OutputId = 'job-1' WHERE Sha256 = $sha", ("$sha", f.Sha));
        f.Db.Execute("UPDATE TranscodeJob SET State = $state, Attempts = 1 WHERE Id = 'job'", ("$state", jobState));
    }

    private static string Text(TestDatabase db, string sql)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    [Theory]
    [InlineData("job")]
    [InlineData("archive")]
    public async Task Running_work_does_not_block_the_replacement_it_is_stopped(string how)
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        if (how == "job")
        {
            f.Db.Execute("UPDATE TranscodeJob SET State = 'Running', WorkerId = 'w', Attempts = 2, OutputStorageId = $s WHERE Id = 'job'", ("$s", f.Streaming.Id));
        }
        else
            f.Service.Store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Running, 0));

        Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        string newSha;
        try
        {
            newSha = await f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false);
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        Assert.NotEqual(f.Sha, newSha);
        Assert.Equal(0, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{f.Sha}'"));
        var job = f.Service.Store.Get("job")!;
        Assert.Equal((newSha, JobState.Pending), (job.Sha256, job.State));
        Assert.Null(f.Service.ReplaceBlockedReason(newSha));
        if (how == "job")
        {
            // The worker's half-written output (attempt 2) is queued for deletion about 10 minutes from now.
            Assert.Equal(1, Count(f.Db, "SELECT count(*) FROM PendingPurge WHERE Reason = 'partial' AND IsPrefix = 1 AND Target = 'media/job-2/' " +
                                        $"AND StorageId = '{f.Streaming.Id}'"));
            var due = Count(f.Db, "SELECT NotBefore FROM PendingPurge WHERE Reason = 'partial'");
            var delay = DateTimeOffset.FromUnixTimeMilliseconds(due) - DateTimeOffset.UtcNow;
            Assert.InRange(delay.TotalMinutes, 8, 11);
        }
        else
        {
            Assert.NotEqual(StageState.Running, job.Stage(JobStage.Archive).State);
            Assert.Equal(0, Count(f.Db, "SELECT count(*) FROM PendingPurge"));
        }
    }

    [Fact]
    public async Task The_old_archive_goes_to_the_trash_folder_and_is_purged_30_days_after_the_new_output()
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        var oldKey = Archived(f);
        var uid = f.Uid;
        var oldBytes = await File.ReadAllBytesAsync(f.Clip);
        var trialBytes = await File.ReadAllBytesAsync(f.Trial);
        f.Db.Execute("INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified) VALUES ('item-1', $lib, 'Video', 'M', 0, 0)",
            ("$lib", LibraryStore.UnsortedId));
        f.Db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('item-1', 'Source', $sha)", ("$sha", f.Sha));
        GiveOutput(f);

        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        string newSha;
        try
        {
            newSha = await f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false);
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        // Old archive in .replaced/ (kept), new content at the same naming spot with the new extension.
        var trash = Path.Combine(f.ArchiveRoot, ".replaced", f.Sha + ".ts");
        Assert.False(File.Exists(Path.Combine(f.ArchiveRoot, oldKey)));
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(trash));
        Assert.Equal(trialBytes, await File.ReadAllBytesAsync(Path.Combine(f.ArchiveRoot, "未分类", uid + ".mkv")));
        Assert.Equal(new FileArchive(f.Archive.Id, $"未分类/{uid}.mkv"), new FileStore(f.Db.Database).GetArchive(newSha));

        // The item, the Uid and the old output follow the file.
        Assert.Equal(newSha, Text(f.Db, "SELECT Sha256 FROM ItemFile WHERE ItemId = 'item-1'"));
        Assert.Equal(uid, new FileStore(f.Db.Database).GetUid(newSha));
        Assert.Equal("job-1", Text(f.Db, $"SELECT OutputId FROM File WHERE Sha256 = '{newSha}'"));

        // Purge of the trash waits for the new file's output (30 days at most).
        Assert.Equal(1, Count(f.Db, $"SELECT count(*) FROM PendingPurge WHERE Reason = 'trash' AND IsPrefix = 0 AND AfterOutputOf = '{newSha}' " +
                                    $"AND Target = '.replaced/{f.Sha}.ts' AND StorageId = '{f.Archive.Id}'"));
        var wait = DateTimeOffset.FromUnixTimeMilliseconds(Count(f.Db, "SELECT NotBefore FROM PendingPurge WHERE Reason = 'trash'")) - DateTimeOffset.UtcNow;
        Assert.InRange(wait.TotalDays, 29.9, 30.1);

        // The old file had an output: the new content is queued again (awaiting confirmation) without another job having been needed.
        var jobs = f.Service.Store.List().Where(j => j.Sha256 == newSha).ToList();
        var fresh = Assert.Single(jobs, j => j.Id != "job");
        Assert.Equal(JobState.Pending, fresh.State);
        Assert.Equal(JobState.Completed, f.Service.Store.Get("job")!.State);
        Assert.Equal(StageState.NotStarted, fresh.Stage(JobStage.Confirm).State);

        // Confirmed (nothing leaves the computer before), then the new output arrives: the old one is retired (purged in
        // an hour) and the trash is released at once.
        f.Service.Confirm(fresh.Id);
        await Eventually(() => f.Service.Store.Get(fresh.Id)!.Stage(JobStage.Archive).State == StageState.Done);
        f.Db.Execute("UPDATE TranscodeJob SET State = 'Queued' WHERE Id = $id", ("$id", fresh.Id));
        Assert.NotNull(f.Service.Store.TryClaim("w"));
        Assert.True(f.Service.Store.Complete(fresh.Id, "w", "{}"));
        Assert.Equal(0, Count(f.Db, "SELECT count(*) FROM PendingPurge WHERE Reason = 'trash' AND AfterOutputOf IS NOT NULL"));
        var released = DateTimeOffset.FromUnixTimeMilliseconds(Count(f.Db, "SELECT NotBefore FROM PendingPurge WHERE Reason = 'trash'"));
        Assert.True(released <= DateTimeOffset.UtcNow);
        Assert.Equal("1", Text(f.Db, "SELECT Retired FROM TranscodeOutput WHERE Id = 'job-1'"));
        Assert.Equal(1, Count(f.Db, "SELECT count(*) FROM PendingPurge WHERE Reason = 'retired' AND Target = 'media/job-1/'"));
    }

    [Fact]
    public async Task A_file_that_never_had_an_output_gets_no_new_job_after_the_replacement()
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        f.Db.Execute("UPDATE TranscodeJob SET State = 'Completed' WHERE Id = 'job'");
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        try
        {
            var newSha = await f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false);
            Assert.Single(f.Service.Store.List(), j => j.Sha256 == newSha);
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }
    }

    [Fact]
    public async Task A_failed_archive_write_puts_the_old_archive_back_and_changes_nothing()
    {
        var f = await CreateAsync(objectArchive: true);
        if (f == null)
            return;
        using var _ = f.Db;
        var oldKey = Archived(f);
        var oldBytes = f.Storages.Fake.Content(oldKey)!;
        f.Storages.Fake.ThrowOn.Add("PutFileAsync");

        await Assert.ThrowsAnyAsync<IOException>(() => f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false));

        Assert.Equal(oldBytes, f.Storages.Fake.Content(oldKey));
        Assert.Equal([oldKey], f.Storages.Fake.Keys);
        Assert.Equal(1, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Equal(1, Count(f.Db, "SELECT count(*) FROM File"));
        Assert.Equal(new FileArchive(f.Archive.Id, oldKey), new FileStore(f.Db.Database).GetArchive(f.Sha));
        Assert.Equal(0, Count(f.Db, "SELECT count(*) FROM PendingPurge WHERE Reason = 'trash'"));
        Assert.True(File.Exists(f.Clip));
        Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
        // The old archive went to the trash first and was moved back.
        var moves = f.Storages.Fake.Calls.Where(c => c.StartsWith("MoveAsync ")).ToList();
        Assert.Equal(2, moves.Count);
        Assert.EndsWith($"-> {oldKey}", moves[1]);
    }

    [Fact]
    public async Task The_replace_block_reason_is_set_only_while_replacing()
    {
        var f = await CreateAsync(objectArchive: true);
        if (f == null)
            return;
        using var _ = f.Db;
        Archived(f);
        Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
        f.Storages.Fake.Gate = new TaskCompletionSource();
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        try
        {
            var replace = f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false);
            await Eventually(() => f.Storages.Fake.Waiting);
            Assert.Equal("正在替换这个文件", f.Service.ReplaceBlockedReason(f.Sha));
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false));
            f.Storages.Fake.Gate.SetResult();
            var newSha = await replace;
            Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
            Assert.Null(f.Service.ReplaceBlockedReason(newSha));
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition())
                return;
            await Task.Delay(25);
        }
        Assert.Fail("Timed out");
    }

    [Fact]
    public async Task Other_files_jobs_do_not_block()
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        f.Service.Store.Add("other", f.Db.AddVideo(), "o.ts", @"C:\x\o.ts", "p", "{}", JobState.Pending);
        f.Db.Execute("UPDATE TranscodeJob SET State = 'Running' WHERE Id = 'other'");
        Assert.Null(f.Service.ReplaceBlockedReason(f.Sha));
    }

    private static async Task<bool> TryRunFfmpeg(params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe")) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return false;
        }
    }
}
