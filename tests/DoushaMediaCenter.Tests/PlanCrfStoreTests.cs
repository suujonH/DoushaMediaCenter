using System.Diagnostics;
using System.Security.Cryptography;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>Editing the CRF of a job's video rungs before it is confirmed (encode page).</summary>
[Collection(TranscodeStatics.Name)]
public sealed class PlanCrfStoreTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly JsonSettings<PipelineSettings> _settings;
    private readonly TranscodeService _service;
    private readonly string _sha;
    private readonly string _original;

    public PlanCrfStoreTests()
    {
        var bytes = RandomNumberGenerator.GetBytes(16 * 1024);
        _sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _original = Path.Combine(_db.Directory, "drop", "片段.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(_original)!);
        File.WriteAllBytes(_original, bytes);
        _db.AddVideo(_sha);
        _db.Execute("UPDATE File SET Size = $size WHERE Sha256 = $sha", ("$size", bytes.Length), ("$sha", _sha));

        _settings = new JsonSettings<PipelineSettings>($"plan-crf-test-{Guid.NewGuid():N}.json");
        _settings.Value.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _storages = new TestStorages(_db);
        _storages.AddLocalArchive();
        _storages.AddStreaming();
        var tasks = new TaskCenter();
        _service = new TranscodeService(_db.Database, _settings, tasks, new FileRegistry(_db.Database, tasks), _storages.Store)
        {
            StorageFactory = _storages.Create,
        };
    }

    public void Dispose() => _db.Dispose();

    private TranscodeStore Store => _service.Store;

    private string Add() => _service.AddRecorded(_sha, _original, _settings.Value.FindPreset(null), false);

    private IReadOnlyList<VideoRung> Rungs(string id) => PlanCrf.Read(Store.Get(id)!.Plan)!.Video;

    [Fact]
    public void An_unconfirmed_plan_can_be_replaced_without_touching_the_preset()
    {
        var id = Add();
        var before = Store.Get(id)!;
        var plan = PlanCrf.Apply(before.Plan, new Dictionary<string, double> { [Rungs(id)[0].Id] = 19.5 });
        Assert.NotEqual(before.Plan, plan);

        Assert.True(Store.SetUnconfirmedPlan(id, plan));
        var after = Store.Get(id)!;
        Assert.Equal(plan, after.Plan);
        Assert.Equal(before.Preset, after.Preset);
    }

    [Fact]
    public void A_confirmed_job_keeps_its_plan()
    {
        var id = Add();
        var before = Store.Get(id)!.Plan;
        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        var plan = PlanCrf.Apply(before, new Dictionary<string, double> { [Rungs(id)[0].Id] = 19.5 });

        Assert.False(Store.SetUnconfirmedPlan(id, plan));
        Assert.Equal(before, Store.Get(id)!.Plan);
    }

    [Fact]
    public void A_queued_job_keeps_its_plan()
    {
        var id = Add();
        var before = Store.Get(id)!.Plan;
        Store.SetState(id, JobState.Queued);
        var plan = PlanCrf.Apply(before, new Dictionary<string, double> { [Rungs(id)[0].Id] = 19.5 });

        Assert.False(Store.SetUnconfirmedPlan(id, plan));
        Assert.Equal(before, Store.Get(id)!.Plan);
    }

    [Fact]
    public void SetVideoCrfs_changes_only_the_named_rung()
    {
        var id = Add();
        var before = Rungs(id);
        Assert.NotEmpty(before);
        var first = before[0];
        var target = first.Crf == 19.5 ? 20.5 : 19.5;

        Assert.True(_service.SetVideoCrfs(id, new Dictionary<string, double> { [first.Id] = target }));
        var after = Rungs(id);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(target, after[0].Crf);
        Assert.Equal(first with { Crf = target }, after[0]);
        Assert.Equal(before.Skip(1), after.Skip(1));
    }

    [Fact]
    public void Setting_the_same_value_again_succeeds()
    {
        var id = Add();
        var crfs = new Dictionary<string, double> { [Rungs(id)[0].Id] = 19.5 };
        Assert.True(_service.SetVideoCrfs(id, crfs));
        Assert.True(_service.SetVideoCrfs(id, crfs));
        Assert.Equal(19.5, Rungs(id)[0].Crf);
    }

    [Fact]
    public void SetVideoCrfs_is_refused_after_confirming_for_unknown_jobs_and_for_empty_input()
    {
        var id = Add();
        var first = Rungs(id)[0];
        var before = Store.Get(id)!.Plan;

        Assert.False(_service.SetVideoCrfs("no-such-job", new Dictionary<string, double> { [first.Id] = 19.5 }));
        Assert.False(_service.SetVideoCrfs(id, new Dictionary<string, double>()));
        Assert.Equal(before, Store.Get(id)!.Plan);

        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        Assert.False(_service.SetVideoCrfs(id, new Dictionary<string, double> { [first.Id] = 19.5 }));
        Assert.Equal(before, Store.Get(id)!.Plan);
    }

    [Fact]
    public void CanEditPlan_follows_state_and_confirmation()
    {
        var id = Add();
        Assert.True(TranscodeService.CanEditPlan(Store.Get(id)!));

        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        Assert.False(TranscodeService.CanEditPlan(Store.Get(id)!));

        // Canceling puts the Confirm stage back to not started.
        Store.SetState(id, JobState.Canceled);
        Assert.True(TranscodeService.CanEditPlan(Store.Get(id)!));
    }

    [Fact]
    public void Changing_the_preset_resets_the_manual_crfs()
    {
        var id = Add();
        var original = Rungs(id);
        var first = original[0];
        Assert.True(_service.SetVideoCrfs(id, new Dictionary<string, double> { [first.Id] = first.Crf == 19.5 ? 20.5 : 19.5 }));
        Assert.NotEqual(first.Crf, Rungs(id)[0].Crf);

        _service.ChangePreset(id, _settings.Value.FindPreset(null));
        Assert.Equal(original, Rungs(id));
    }

    [Fact]
    public async Task A_manual_crf_survives_replacing_the_file()
    {
        var drop = Path.Combine(_db.Directory, "clips");
        Directory.CreateDirectory(drop);
        var clip = Path.Combine(drop, "clip.ts");
        var trial = Path.Combine(_db.Directory, "trial-1.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", clip)
            || !await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "smptebars=size=320x240:rate=25:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", trial))
            return;  // no ffmpeg on this machine

        var sha = await Archive.HashAsync(clip, (_, _, _) => { }, CancellationToken.None);
        var probe = await Ffprobe.ProbeAsync(clip, CancellationToken.None);
        Assert.NotNull(probe?.Video);
        _db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/mp2t', 1)",
            ("$sha", sha), ("$size", new FileInfo(clip).Length));
        new MediaInfoStore(_db.Database).Replace(sha, probe! with
        {
            Video = probe.Video! with { BitRate = 1_234_000, Rotation = 0, IsVariableFrameRate = false, IsInterlaced = false },
        });
        LocalPaths.Remember(sha, clip);

        var preset = _settings.Value.FindPreset(null);
        Store.Add("job", sha, "clip.ts", clip, preset.Name, _service.CreatePlan(sha, preset), JobState.Pending);
        var rungs = Rungs("job");
        Assert.NotEmpty(rungs);
        var target = rungs[0].Crf == 17.5 ? 18.5 : 17.5;
        Assert.True(_service.SetVideoCrfs("job", new Dictionary<string, double> { [rungs[0].Id] = target }));

        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        string newSha;
        try
        {
            newSha = await _service.ReplaceWithFileAsync(sha, trial, remeasure: false);
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        var job = Store.Get("job")!;
        Assert.Equal(newSha, job.Sha256);
        var after = PlanCrf.Read(job.Plan)!.Video;
        Assert.Equal(rungs.Select(r => r.Id), after.Select(r => r.Id));
        Assert.Equal(target, after[0].Crf);
        Assert.Equal(rungs.Skip(1).Select(r => r.Crf), after.Skip(1).Select(r => r.Crf));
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
