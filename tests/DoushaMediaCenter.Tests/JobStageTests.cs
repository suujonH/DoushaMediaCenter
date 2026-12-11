using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Dispatch;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>The per-stage state machine of transcode jobs: archive, confirm, bucket, transcode, process.</summary>
public sealed class JobStageTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly FakeBucket _bucket = new();
    private readonly PipelineSettings _pipeline;
    private readonly TranscodeService _service;
    private readonly DispatchService _dispatch;
    private readonly string _original;
    private readonly string _sha;

    public JobStageTests()
    {
        var bytes = RandomNumberGenerator.GetBytes(64 * 1024);
        _sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _original = Path.Combine(_db.Directory, "drop", "片段.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(_original)!);
        File.WriteAllBytes(_original, bytes);
        _db.AddVideo(_sha);
        _db.Execute("UPDATE File SET Size = $size WHERE Sha256 = $sha", ("$size", bytes.Length), ("$sha", _sha));

        var settings = new JsonSettings<PipelineSettings>($"stage-test-{Guid.NewGuid():N}.json");
        _pipeline = settings.Value;
        _pipeline.Storage.ArchiveRoot = Path.Combine(_db.Directory, "nas");
        _pipeline.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _pipeline.Storage.Distribution = new S3Location { Bucket = "b", AccessKeyId = "a", SecretAccessKey = "s" };
        Directory.CreateDirectory(_pipeline.Storage.ArchiveRoot);
        var tasks = new TaskCenter();
        _service = new TranscodeService(_db.Database, settings, tasks, new DoushaMediaCenter.Library.FileRegistry(_db.Database, tasks))
        {
            BucketFactory = _ => _bucket,
        };
        _dispatch = new DispatchService(_service.Store, () => new DispatchSettings { JoinSecret = "x" }, new FakeStorage());
    }

    public void Dispose() => _db.Dispose();

    private TranscodeStore Store => _service.Store;

    private string Add(bool confirm = false) =>
        _service.AddRecorded(_sha, _original, _pipeline.FindPreset(null), confirm);

    private StageRecord StageOf(string id, JobStage stage) => Store.Get(id)!.Stage(stage);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition())
                return;
            await Task.Delay(25);
        }
        Assert.Fail("Timed out waiting for " + what);
    }

    private WorkerRecord Worker()
    {
        Store.AddWorker("w", "worker", "hash", null);
        return Store.ListWorkers()[0];
    }

    [Fact]
    public async Task Adding_a_file_starts_the_archive_without_confirming()
    {
        var id = Add();
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done");
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Pending, job.State);
        Assert.Equal(StageState.NotStarted, job.Stage(JobStage.Confirm).State);
        Assert.Equal(StageState.NotStarted, job.Stage(JobStage.Bucket).State);
        Assert.Equal(60.0, job.Duration);
        Assert.Equal(5, job.Stages.Count);
        Assert.Equal(_sha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Archive.FullPath(_pipeline.Storage.ArchiveRoot!, _sha, "片段.mkv")))));
        Assert.True(File.Exists(_original));
    }

    [Fact]
    public async Task An_archive_copy_that_is_already_there_is_done_at_once()
    {
        var target = Archive.FullPath(_pipeline.Storage.ArchiveRoot!, _sha, "片段.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(_original, target);
        var id = Add();
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done");
    }

    [Fact]
    public async Task Confirm_is_instant_and_the_job_is_queued_only_once_the_bucket_has_the_source()
    {
        _bucket.Gate = new TaskCompletionSource();
        var id = Add();
        _service.Confirm(id);
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Confirm).State);
        Assert.Equal(StageState.Running, StageOf(id, JobStage.Bucket).State);
        Assert.Equal(JobState.Archiving, Store.Get(id)!.State);
        Assert.Null(Store.TryClaim("w"));

        _bucket.Gate.SetResult();
        await Eventually(() => Store.Get(id)!.State == JobState.Queued, "Queued");
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Bucket).State);
        Assert.Equal(StageState.NotStarted, StageOf(id, JobStage.Transcode).State);
        Assert.Contains(_sha, _bucket.Uploaded);
    }

    [Fact]
    public async Task Auto_upload_uploads_on_add_and_confirm_then_queues_at_once()
    {
        _pipeline.Storage.AutoUploadBucket = true;
        var id = Add();
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done");
        Assert.Equal(JobState.Pending, Store.Get(id)!.State);
        _service.Confirm(id);
        Assert.Equal(JobState.Queued, Store.Get(id)!.State);
    }

    [Fact]
    public async Task Turning_auto_upload_on_uploads_the_jobs_already_in_the_list()
    {
        var id = Add();
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done");
        Assert.Equal(StageState.NotStarted, StageOf(id, JobStage.Bucket).State);
        _pipeline.Storage.AutoUploadBucket = true;
        _service.StartPendingWork();
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done");
    }

    [Fact]
    public async Task Manual_upload_and_an_object_already_in_the_bucket_mark_the_bucket_done()
    {
        _bucket.Existing.Add(_sha);
        var id = Add();
        _service.UploadToBucket(id);
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done");
        Assert.Empty(_bucket.Uploaded);
    }

    [Fact]
    public async Task Pausing_the_bucket_cancels_the_upload_and_resuming_restarts_it()
    {
        _bucket.Gate = new TaskCompletionSource();
        var id = Add();
        _service.UploadToBucket(id);
        await Eventually(() => _bucket.Waiting, "upload started");
        _service.ToggleStage(id, JobStage.Bucket);
        Assert.Equal(StageState.Paused, StageOf(id, JobStage.Bucket).State);
        await Eventually(() => _bucket.Canceled, "upload canceled");

        _bucket.Gate = null;
        _service.ToggleStage(id, JobStage.Bucket);
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done after resume");
    }

    private string QueueConfirmed()
    {
        _pipeline.Storage.AutoUploadBucket = true;
        var id = Add(confirm: true);
        Assert.True(SpinWait.SpinUntil(() => Store.Get(id)!.State == JobState.Queued, TimeSpan.FromSeconds(10)));
        return id;
    }

    [Fact]
    public void A_worker_failure_fails_the_stage_and_is_not_requeued()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        Assert.Equal(id, _dispatch.Claim(worker, new ClaimRequest(1))!.Id);
        Assert.Equal(StageState.Running, StageOf(id, JobStage.Transcode).State);
        Assert.Equal(DispatchResult.Ok, _dispatch.Progress(worker, id, new ProgressRequest("Transcoding", 40, 2.5)));
        var running = StageOf(id, JobStage.Transcode);
        Assert.Equal((40.0, 2.5, true), (running.Progress, running.Speed, running.SpeedIsMultiplier));

        Assert.Equal(DispatchResult.Ok, _dispatch.Fail(worker, id, new FailRequest("ffmpeg exited 1", "log")));
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal((StageState.Failed, "ffmpeg exited 1"), (job.Stage(JobStage.Transcode).State, job.Stage(JobStage.Transcode).Error));
        Assert.Equal(StageState.NotStarted, job.Stage(JobStage.Process).State);
        Assert.Null(Store.TryClaim(worker.Id));
    }

    [Fact]
    public void A_failure_while_uploading_fails_the_process_stage()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        _dispatch.Progress(worker, id, new ProgressRequest("Uploading", 10, 1000));
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Transcode).State);
        Assert.Equal(StageState.Running, StageOf(id, JobStage.Process).State);
        _dispatch.Fail(worker, id, new FailRequest("s3 down", null));
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Transcode).State);
        Assert.Equal(StageState.Failed, StageOf(id, JobStage.Process).State);
    }

    [Fact]
    public void Stale_jobs_and_jobs_a_restarted_worker_forgot_fail_instead_of_being_requeued()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        Assert.Equal(0, _dispatch.ReclaimStale());

        var old = DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id", ("$t", old), ("$id", id));
        Assert.Equal(1, _dispatch.ReclaimStale());
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(StageState.Failed, job.Stage(JobStage.Transcode).State);
        Assert.Contains("Worker 失联", job.Stage(JobStage.Transcode).Error);
        Assert.Null(Store.TryClaim(worker.Id));

        // Retrying the failed stage queues it again; then a worker restart (job missing from its heartbeat) fails it again.
        _service.ToggleStage(id, JobStage.Transcode);
        Assert.Equal(JobState.Queued, Store.Get(id)!.State);
        Assert.NotNull(_dispatch.Claim(worker, new ClaimRequest(1)));
        _db.Execute("UPDATE TranscodeJob SET ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()), ("$id", id));
        _dispatch.Heartbeat(worker, new HeartbeatRequest(1, [], null, null));
        Assert.Equal(StageState.Failed, StageOf(id, JobStage.Transcode).State);
        Assert.Contains("Worker 失联", StageOf(id, JobStage.Transcode).Error);
    }

    [Fact]
    public void Pausing_transcode_makes_the_worker_get_conflicts_and_resuming_queues_it_again()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        _dispatch.Progress(worker, id, new ProgressRequest("Downloading", 10, 5_000_000));

        _service.ToggleStage(id, JobStage.Transcode);
        var paused = Store.Get(id)!;
        Assert.Equal(StageState.Paused, paused.Stage(JobStage.Transcode).State);
        Assert.NotEqual(JobState.Running, paused.State);
        Assert.Equal(DispatchResult.Conflict, _dispatch.Progress(worker, id, new ProgressRequest("Downloading", 20, null)));
        using var manifest = JsonDocument.Parse("{}");
        Assert.Equal(DispatchResult.Conflict, _dispatch.Complete(worker, id, new CompleteRequest(manifest.RootElement.Clone())));
        Assert.Null(Store.TryClaim(worker.Id));

        _service.ToggleStage(id, JobStage.Transcode);
        var resumed = Store.Get(id)!;
        Assert.Equal(JobState.Queued, resumed.State);
        Assert.Equal(StageState.NotStarted, resumed.Stage(JobStage.Transcode).State);
        Assert.NotNull(_dispatch.Claim(worker, new ClaimRequest(1)));
        Assert.Equal(StageState.Running, StageOf(id, JobStage.Transcode).State);
    }

    [Fact]
    public async Task Toggling_a_failed_stage_retries_it()
    {
        Directory.Delete(_pipeline.Storage.ArchiveRoot!);
        var id = Add();
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Failed, "Archive Failed");
        Assert.Contains("归档", StageOf(id, JobStage.Archive).Error);
        Assert.Equal(JobState.Pending, Store.Get(id)!.State);

        Directory.CreateDirectory(_pipeline.Storage.ArchiveRoot!);
        _service.ToggleStage(id, JobStage.Archive);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done after retry");
    }

    [Fact]
    public void Retrying_a_failed_transcode_uploads_the_source_again_and_queues()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        _dispatch.Fail(worker, id, new FailRequest("boom", null));
        Assert.Equal(StageState.NotStarted, StageOf(id, JobStage.Bucket).State);  // its source was deleted
        _service.Retry(id);
        Assert.True(SpinWait.SpinUntil(() => Store.Get(id)!.State == JobState.Queued, TimeSpan.FromSeconds(10)),
            string.Join("; ", Store.Get(id)!.Stages.Select(st => $"{st.Stage}={st.State} {st.Error}")) + " job=" + Store.Get(id)!.State);
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Bucket).State);
        Assert.Equal(StageState.NotStarted, StageOf(id, JobStage.Transcode).State);
    }

    [Fact]
    public async Task Cancel_stops_everything_and_leaves_stages_not_started()
    {
        _bucket.Gate = new TaskCompletionSource();
        var id = Add(confirm: true);
        await Eventually(() => _bucket.Waiting, "upload started");
        _service.Cancel(id);
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Canceled, job.State);
        Assert.All(job.Stages.Where(s => s.Stage is JobStage.Confirm or JobStage.Bucket), s => Assert.Equal(StageState.NotStarted, s.State));
        await Eventually(() => _bucket.Canceled, "upload canceled");
    }

    [Fact]
    public async Task The_original_is_never_deleted_but_a_working_copy_goes_once_archive_and_bucket_have_it()
    {
        _pipeline.Storage.AutoUploadBucket = true;
        var work = Path.Combine(_pipeline.Storage.WorkingDirectory!, "片段.mkv");
        Directory.CreateDirectory(_pipeline.Storage.WorkingDirectory!);
        File.Copy(_original, work);

        var id = _service.AddRecorded(_sha, _original, _pipeline.FindPreset(null), true);
        await Eventually(() => Store.Get(id)!.State == JobState.Queued && StageOf(id, JobStage.Archive).State == StageState.Done, "Queued and archived");
        Assert.True(File.Exists(_original));

        // A job whose file lives in the working directory: the copy goes once both stages are done.
        Store.SetSource(id, work, "片段.mkv");
        _service.Advance(id);
        Assert.False(File.Exists(work));
        Assert.True(File.Exists(_original));
    }

    [Fact]
    public void Jobs_without_stage_rows_get_their_stages_from_the_old_state()
    {
        var plan = "{}";
        _db.Execute("DELETE FROM TranscodeJob");

        void Legacy(string id, string state, string? phase = null, string? worker = null, double? progress = null, string? error = null)
        {
            if (worker != null)
                _db.Execute("INSERT OR IGNORE INTO Worker (Id, Name, TokenHash, CreatedAt, LastSeen) VALUES ($w, 'w', $w, 0, 0)", ("$w", worker));
            _db.Execute("INSERT INTO TranscodeJob (Id, Sha256, FileName, Preset, Plan, State, Phase, Progress, WorkerId, Error, CreatedAt, UpdatedAt) " +
                        "VALUES ($id, $sha, 'a.mkv', 'p', $plan, $state, $phase, $progress, $worker, $error, 1, 1)",
                ("$id", id), ("$sha", _sha), ("$plan", plan), ("$state", state), ("$phase", phase), ("$progress", progress), ("$worker", worker), ("$error", error));
        }
        Legacy("completed", "Completed");
        Legacy("queued", "Queued");
        Legacy("pending", "Pending");
        Legacy("archiving", "Archiving", "Archiving", progress: 30);
        Legacy("uploading", "Archiving", "Uploading", progress: 60);
        Legacy("running", "Running", "Transcoding", "w", 55);
        Legacy("failed-worker", "Failed", "Merging", "w", error: "ffmpeg");
        Legacy("failed-upload", "Failed", "Uploading", "w", error: "s3");
        Legacy("failed-confirm", "Failed", error: "未设置 S3 分发桶");

        StageState[] States(string id) => Store.Get(id)!.Stages.Select(s => s.State).ToArray();
        Assert.All(Store.Get("completed")!.Stages, s => Assert.Equal(StageState.Done, s.State));
        Assert.Equal([StageState.Done, StageState.Done, StageState.Done, StageState.NotStarted, StageState.NotStarted], States("queued"));
        Assert.All(Store.Get("pending")!.Stages, s => Assert.Equal(StageState.NotStarted, s.State));
        Assert.Equal([StageState.Running, StageState.Done, StageState.NotStarted, StageState.NotStarted, StageState.NotStarted], States("archiving"));
        Assert.Equal(30, Store.Get("archiving")!.Stage(JobStage.Archive).Progress);
        Assert.Equal([StageState.Done, StageState.Done, StageState.Running, StageState.NotStarted, StageState.NotStarted], States("uploading"));
        Assert.Equal([StageState.Done, StageState.Done, StageState.Done, StageState.Running, StageState.NotStarted], States("running"));
        Assert.True(Store.Get("running")!.Stage(JobStage.Transcode).SpeedIsMultiplier);
        Assert.Equal([StageState.Done, StageState.Done, StageState.Done, StageState.Failed, StageState.NotStarted], States("failed-worker"));
        Assert.Equal([StageState.Done, StageState.Done, StageState.Done, StageState.Done, StageState.Failed], States("failed-upload"));
        Assert.Equal([StageState.Failed, StageState.Done, StageState.NotStarted, StageState.NotStarted, StageState.NotStarted], States("failed-confirm"));

        // The first write fixes the derived stages in place: a claim keeps the earlier ones Done.
        var claimed = Store.TryClaim("w")!;
        Assert.Equal("queued", claimed.Id);
        Assert.Equal([StageState.Done, StageState.Done, StageState.Done, StageState.Running, StageState.NotStarted], States("queued"));
    }

    private sealed class FakeBucket : ISourceBucket
    {
        public HashSet<string> Existing { get; } = [];
        public List<string> Uploaded { get; } = [];
        public volatile TaskCompletionSource? Gate;
        public volatile bool Waiting;
        public volatile bool Canceled;

        public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult<long?>(Existing.Contains(key["source/".Length..]) ? 64 * 1024 : null);

        public async Task UploadAsync(string path, string key, Action<long, long> progress, CancellationToken cancellationToken)
        {
            if (Gate is { } gate)
            {
                Waiting = true;
                try
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Canceled = true;
                    throw;
                }
            }
            progress(100, 100);
            lock (Uploaded)
                Uploaded.Add(key["source/".Length..]);
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class FakeStorage : IDispatchStorage
    {
        public string? Unavailable => null;
        public string PresignSource(string sha256, TimeSpan lifetime) => "https://dist.example/" + sha256;

        public JobOutput OutputFor(string sha256) =>
            new("https://s3.example", "us-east-1", "media", "AK", "SK", null, S3Storage.MediaPrefix(sha256), true);

        public Task DeleteSourceAsync(string sha256) => Task.CompletedTask;
    }
}
