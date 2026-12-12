using System.Diagnostics;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class ReplaceWithFileTests
{
    private const string Guard = "文件正在归档、上传或转码，请先取消或等待结束";

    private sealed record Fixture(TestDatabase Db, TranscodeService Service, string Sha, string Clip, string Trial, string ArchiveRoot);

    /// <summary>A pending job on a generated clip, plus a different generated "trial" file; null without ffmpeg.</summary>
    private static async Task<Fixture?> CreateAsync()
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
        storages.AddLocalArchive();
        var tasks = new TaskCenter();
        var service = new TranscodeService(db.Database, pipeline, tasks, new FileRegistry(db.Database, tasks), storages.Store)
        {
            StorageFactory = storages.Create,
        };
        service.Store.Add("job", sha, "clip.ts", clip, pipeline.Value.FindPreset(null).Name, "{}", JobState.Pending);
        return new Fixture(db, service, sha, clip, trial, storages.ArchiveRoot);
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

    [Theory]
    [InlineData("job")]
    [InlineData("archive")]
    public async Task Running_job_blocks_the_replacement_without_changing_anything(string how)
    {
        var f = await CreateAsync();
        if (f == null)
            return;
        using var _ = f.Db;
        if (how == "job")
            f.Db.Execute("UPDATE TranscodeJob SET State = 'Running' WHERE Id = 'job'");
        else
            f.Service.Store.SetStage("job", new StageRecord(JobStage.Archive, StageState.Running, 0));

        Assert.Equal(Guard, f.Service.ReplaceBlockedReason(f.Sha));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ReplaceWithFileAsync(f.Sha, f.Trial, remeasure: false));
        Assert.Equal(Guard, e.Message);

        Assert.True(File.Exists(f.Clip));
        Assert.True(File.Exists(f.Trial));
        Assert.Equal(1, Count(f.Db, $"SELECT count(*) FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Equal(1, Count(f.Db, "SELECT count(*) FROM File"));
        Assert.Equal(f.Sha, f.Service.Store.Get("job")!.Sha256);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(f.Clip)!, "*.part"));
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
