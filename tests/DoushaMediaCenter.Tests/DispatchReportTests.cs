using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Dispatch;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Sync;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>DispatchService.ApplyReports: results a worker posted to the backend while the app was unreachable.</summary>
public sealed class DispatchReportTests : IDisposable
{
    private const string StorageId = "streaming-1";

    private readonly TestDatabase _db = new();
    private readonly FakeStorage _storage = new();
    private readonly TranscodeStore _store;
    private readonly PurgeStore _purge;
    private readonly DispatchService _service;
    private readonly WorkerRecord _worker;
    private readonly List<string> _completed = [];

    public DispatchReportTests()
    {
        _store = new TranscodeStore(_db.Database);
        var workers = new WorkerStore(_db.App);
        _purge = new PurgeStore(_db.Database);
        var settings = new DispatchSettings { JoinSecret = "s", MaxSlots = 2, CpuLimit = 80 };
        _service = new DispatchService(_store, workers, () => settings, _storage, _purge, () => "https://backend.example");
        _service.Completed += _completed.Add;
        var reg = _service.Register(new RegisterRequest("s", "w", null))!;
        _worker = _service.Authenticate(reg.Token)!;
    }

    public void Dispose() => _db.Dispose();

    private TranscodeJobRecord ClaimJob()
    {
        var sha = _db.AddVideo();
        var plan = JsonSerializer.Serialize(TranscodePlanner.Plan(new MediaInfoStore(_db.Database).LoadSource(sha)!, new TranscodePreset(),
            new AudioSettings()), ProtocolJson.Options);
        var id = Guid.NewGuid().ToString();
        _store.Add(id, sha, "movie.mkv", null, TranscodePreset.StandardName, plan, JobState.Queued);
        Assert.NotNull(_service.Claim(_worker, new ClaimRequest(1)));
        return _store.Get(id)!;
    }

    private JobReport Complete(TranscodeJobRecord job, string? workerId = null, string? prefix = null) =>
        new(job.Id, prefix ?? StorageKeys.OutputPrefix(job.Id, job.Attempts), workerId ?? _worker.Id, "complete",
            new JsonObject { ["jobId"] = job.Id, ["sourceSha256"] = job.Sha256, ["durationMs"] = 1000, ["video"] = new JsonArray() }, null, null);

    private JobReport Fail(TranscodeJobRecord job) =>
        new(job.Id, StorageKeys.OutputPrefix(job.Id, job.Attempts), _worker.Id, "fail", null, "ffmpeg exited 1", "tail");

    [Fact]
    public void Heartbeat_carries_the_report_url()
    {
        var response = _service.Heartbeat(_worker, new HeartbeatRequest(1, [], null, null));
        Assert.Equal("https://backend.example", response.Settings.ReportUrl);
    }

    [Fact]
    public void A_complete_report_for_a_running_job_completes_it()
    {
        var job = ClaimJob();
        _service.ApplyReports([Complete(job)]);
        Assert.Equal(JobState.Completed, _store.Get(job.Id)!.State);
        var output = Assert.Single(_store.ListOutputs());
        Assert.Equal((job.Sha256, job.Id, StorageKeys.OutputPrefix(job.Id, job.Attempts)), (output.Sha256, output.JobId, output.Prefix));
        Assert.Contains(job.Sha256, _storage.Deleted);
        Assert.Equal([job.Sha256], _completed);
    }

    [Fact]
    public void A_complete_report_for_a_job_failed_as_lost_revives_and_completes_it()
    {
        var job = ClaimJob();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds()), ("$id", job.Id));
        Assert.Equal(1, _service.ReclaimStale());
        Assert.Equal(JobState.Failed, _store.Get(job.Id)!.State);
        Assert.Single(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(11)));

        _service.ApplyReports([Complete(job)]);
        Assert.Equal(JobState.Completed, _store.Get(job.Id)!.State);
        Assert.Single(_store.ListOutputs());
        Assert.Empty(_purge.Due(DateTimeOffset.UtcNow.AddDays(1)));
        Assert.Equal([job.Sha256], _completed);
    }

    [Fact]
    public void A_lost_job_whose_cleanup_row_is_gone_is_not_revived()
    {
        var job = ClaimJob();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds()), ("$id", job.Id));
        _service.ReclaimStale();
        _db.Execute("DELETE FROM PendingPurge");
        _service.ApplyReports([Complete(job)]);
        Assert.Equal(JobState.Failed, _store.Get(job.Id)!.State);
        Assert.Empty(_store.ListOutputs());
    }

    [Fact]
    public void A_fail_report_fails_the_job_and_queues_the_partial_cleanup()
    {
        var job = ClaimJob();
        _service.ApplyReports([Fail(job)]);
        var after = _store.Get(job.Id)!;
        Assert.Equal((JobState.Failed, "ffmpeg exited 1"), (after.State, after.Error));
        Assert.Equal($"media/{job.Id}-1/", Assert.Single(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(11))).Target);
        Assert.Contains(job.Sha256, _storage.Deleted);
    }

    private void Reclaim(TranscodeJobRecord job)
    {
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds()), ("$id", job.Id));
        Assert.Equal(1, _service.ReclaimStale());
    }

    [Fact]
    public void A_fail_report_for_a_job_failed_as_lost_records_the_real_error_and_log()
    {
        var job = ClaimJob();
        Reclaim(job);
        _service.ApplyReports([Fail(job)]);
        var after = _store.Get(job.Id)!;
        Assert.Equal((JobState.Failed, "ffmpeg exited 1", "tail"), (after.State, after.Error, after.ErrorLog));
        Assert.Single(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(11)));
        // A second report no longer matches "Worker 失联" and changes nothing.
        _service.ApplyReports([new JobReport(job.Id, StorageKeys.OutputPrefix(job.Id, job.Attempts), _worker.Id, "fail", null, "other", "x")]);
        Assert.Equal("ffmpeg exited 1", _store.Get(job.Id)!.Error);
    }

    [Fact]
    public void A_fail_report_for_a_lost_job_of_another_worker_or_attempt_is_ignored()
    {
        var job = ClaimJob();
        Reclaim(job);
        _service.ApplyReports([new JobReport(job.Id, StorageKeys.OutputPrefix(job.Id, job.Attempts), "other", "fail", null, "boom", null),
            new JobReport(job.Id, $"media/{job.Id}-2/", _worker.Id, "fail", null, "boom", null)]);
        Assert.Contains("Worker 失联", _store.Get(job.Id)!.Error);
    }

    [Fact]
    public void A_direct_fail_after_reclaim_is_refused_but_records_the_error()
    {
        var job = ClaimJob();
        Reclaim(job);
        Assert.Equal(DispatchResult.Conflict, _service.Fail(_worker, job.Id, new FailRequest("ffmpeg exited 1", "tail")));
        var after = _store.Get(job.Id)!;
        Assert.Equal((JobState.Failed, "ffmpeg exited 1", "tail"), (after.State, after.Error, after.ErrorLog));
    }

    [Fact]
    public void A_duplicate_report_is_ignored()
    {
        var job = ClaimJob();
        _service.ApplyReports([Complete(job), Complete(job)]);
        _service.ApplyReports([Complete(job), Fail(job)]);
        Assert.Equal(JobState.Completed, _store.Get(job.Id)!.State);
        Assert.Single(_store.ListOutputs());
        Assert.Single(_completed);
    }

    [Fact]
    public void Unknown_jobs_and_mismatched_attempt_or_worker_are_ignored()
    {
        var job = ClaimJob();
        var unknown = new JobReport("nope", "media/nope-1/", _worker.Id, "complete", new JsonObject(), null, null);
        _service.ApplyReports([unknown, Complete(job, prefix: $"media/{job.Id}-2/"), Complete(job, workerId: "other")]);
        Assert.Equal(JobState.Running, _store.Get(job.Id)!.State);
        Assert.Empty(_store.ListOutputs());
        // A good report after the ignored ones still applies.
        _service.ApplyReports([Complete(job)]);
        Assert.Equal(JobState.Completed, _store.Get(job.Id)!.State);
    }

    private sealed class FakeStorage : IDispatchStorage
    {
        public ConcurrentBag<string> Deleted { get; } = [];
        public string? Unavailable => null;

        public string PresignSource(TranscodeJobRecord job, TimeSpan lifetime) => $"https://dist.example/source/{job.Sha256}";

        public (JobOutput Output, string StorageId) OutputFor(TranscodeJobRecord job) =>
            (new("https://s3.example", "us-east-1", "media-bucket", "AK", "SK", null, StorageKeys.OutputPrefix(job.Id, job.Attempts), true),
                StorageId);

        public Task DeleteSourceAsync(TranscodeJobRecord job)
        {
            Deleted.Add(job.Sha256);
            return Task.CompletedTask;
        }
    }
}
