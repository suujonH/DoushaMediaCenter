using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Dispatch;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>The per-stage state machine of transcode jobs: archive, confirm, bucket, transcode, process.</summary>
public sealed class JobStageTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly StorageRecord _archive;
    private readonly StorageRecord _streaming;
    private readonly PipelineSettings _pipeline;
    private readonly TranscodeService _service;
    private readonly DispatchService _dispatch;
    private readonly WorkerStore _workers;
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
        _pipeline.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _storages = new TestStorages(_db);
        _archive = _storages.AddLocalArchive();
        _streaming = _storages.AddStreaming();
        var tasks = new TaskCenter();
        _service = new TranscodeService(_db.Database, settings, tasks, new DoushaMediaCenter.Library.FileRegistry(_db.Database, tasks),
            _storages.Store)
        {
            StorageFactory = _storages.Create,
        };
        _workers = new WorkerStore(_db.App);
        _dispatch = new DispatchService(_service.Store, _workers, () => new DispatchSettings { JoinSecret = "x" },
            new StorageDispatchStorage(_storages.Store, _service, new LibraryStore(_db.Database)), new PurgeStore(_db.Database));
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
        _workers.AddWorker("w", "worker", "hash", null);
        return _workers.ListWorkers()[0];
    }

    [Fact]
    public async Task Adding_a_file_keeps_it_local_until_confirmed_then_archives_it()
    {
        var id = Add();
        await Task.Delay(200);
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Pending, job.State);
        Assert.All(job.Stages, s => Assert.Equal(StageState.NotStarted, s.State));
        Assert.Equal(60.0, job.Duration);
        Assert.Equal(5, job.Stages.Count);
        Assert.Empty(Directory.GetFiles(_storages.ArchiveRoot, "*", SearchOption.AllDirectories));
        Assert.Empty(_storages.Fake.Keys);

        _service.Confirm(id);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done");
        // Archived under the file's Uid in 未分类, and the DB says so.
        var uid = new FileStore(_db.Database).GetUid(_sha)!;
        var archived = new FileStore(_db.Database).GetArchive(_sha)!;
        Assert.Equal(new FileArchive(_archive.Id, $"未分类/{uid}.mkv"), archived);
        Assert.Equal(_sha, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(_storages.ArchiveRoot, "未分类", uid + ".mkv")))));
        Assert.True(File.Exists(_original));
    }

    [Fact]
    public async Task A_file_the_db_lists_in_the_archive_is_done_at_once_without_looking_at_the_storage()
    {
        // The DB is trusted: nothing exists under the archive folder, yet the stage completes without copying.
        new FileStore(_db.Database).SetArchive(_sha, _archive.Id, "x/known.mkv");
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done");
        Assert.False(File.Exists(Path.Combine(_storages.ArchiveRoot, "x", "known.mkv")));
        Assert.Empty(Directory.GetFiles(_storages.ArchiveRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Confirm_is_instant_and_the_job_is_queued_only_once_the_bucket_has_the_source()
    {
        _db.AddToLibrary(_sha);
        _storages.Fake.Gate = new TaskCompletionSource();
        var id = Add();
        _service.Confirm(id);
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Confirm).State);
        Assert.Equal(StageState.Running, StageOf(id, JobStage.Bucket).State);
        Assert.Equal(JobState.Archiving, Store.Get(id)!.State);
        Assert.Null(Store.TryClaim("w"));

        _storages.Fake.Gate.SetResult();
        await Eventually(() => Store.Get(id)!.State == JobState.Queued, "Queued");
        Assert.Equal(StageState.Done, StageOf(id, JobStage.Bucket).State);
        Assert.Equal(StageState.NotStarted, StageOf(id, JobStage.Transcode).State);
        Assert.True(_storages.Fake.Has(StorageKeys.Source(_sha)));
        Assert.Equal(_streaming.Id, Store.Get(id)!.SourceStorageId);
    }

    [Fact]
    public async Task An_unconfirmed_job_is_not_archived_or_uploaded_by_hand_or_at_startup()
    {
        var id = Add();
        _service.ToggleStage(id, JobStage.Archive);
        _service.ToggleStage(id, JobStage.Bucket);
        // A stage left Running by an older version goes back to not started.
        Store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Running));
        _service.StartPendingWork();
        await Task.Delay(200);
        Assert.All(Store.Get(id)!.Stages, s => Assert.Equal(StageState.NotStarted, s.State));
        Assert.Empty(Directory.GetFiles(_storages.ArchiveRoot, "*", SearchOption.AllDirectories));
        Assert.Empty(_storages.Fake.Keys);
    }

    [Fact]
    public async Task Manual_upload_stages_the_source_in_the_default_streaming_storage()
    {
        _db.AddToLibrary(_sha);
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done");
        Assert.Equal([StorageKeys.Source(_sha)], _storages.Fake.Keys);
        Assert.Equal(File.ReadAllBytes(_original), _storages.Fake.Content(StorageKeys.Source(_sha)));
        Assert.Equal(_streaming.Id, Store.Get(id)!.SourceStorageId);
    }

    [Fact]
    public async Task Pausing_the_bucket_cancels_the_upload_and_resuming_restarts_it()
    {
        _db.AddToLibrary(_sha);
        _storages.Fake.Gate = new TaskCompletionSource();
        var id = Add(confirm: true);
        await Eventually(() => _storages.Fake.Waiting, "upload started");
        _service.ToggleStage(id, JobStage.Bucket);
        Assert.Equal(StageState.Paused, StageOf(id, JobStage.Bucket).State);
        await Eventually(() => _storages.Fake.Canceled, "upload canceled");

        _storages.Fake.Gate = null;
        _service.ToggleStage(id, JobStage.Bucket);
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Done, "Bucket Done after resume");
    }

    [Fact]
    public async Task Changing_the_archive_storage_starts_unfinished_copies_over_with_the_new_one()
    {
        // The old folder cannot be created: a file is in its place.
        var wrong = Path.Combine(_db.Directory, "wrong");
        File.WriteAllText(wrong, "");
        var old = _storages.Store.Add(StorageRecord.New(StorageKind.Local) with { Path = wrong });
        _storages.Store.SetArchive(old.Id);
        _service.StartPendingWork();
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Failed, "the failed copy");
        Assert.Null(new FileStore(_db.Database).GetArchive(_sha));

        // Saving other settings does not try again.
        _service.StartPendingWork();
        Assert.Equal(StageState.Failed, StageOf(id, JobStage.Archive).State);

        _storages.Store.SetArchive(_archive.Id);
        _service.StartPendingWork();
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "the copy in the new folder");
        Assert.Equal(_archive.Id, new FileStore(_db.Database).GetArchive(_sha)!.StorageId);
        Assert.Single(Directory.GetFiles(_storages.ArchiveRoot, "*", SearchOption.AllDirectories));
    }

    private string QueueConfirmed()
    {
        if (!new LibraryStore(_db.Database).IsFiled(_sha))
            _db.AddToLibrary(_sha);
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
        Assert.Equal(24000 / 1001.0, Store.Get(id)!.FrameRate!.Value, 6);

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
        // The original is gone, so the copy cannot be made.
        var moved = _original + ".moved";
        File.Move(_original, moved);
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Failed, "Archive Failed");
        Assert.Contains("归档", StageOf(id, JobStage.Archive).Error);
        Assert.Null(new FileStore(_db.Database).GetArchive(_sha));

        File.Move(moved, _original);
        _service.ToggleStage(id, JobStage.Archive);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "Archive Done after retry");
        Assert.NotNull(new FileStore(_db.Database).GetArchive(_sha));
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
        _db.AddToLibrary(_sha);
        _storages.Fake.Gate = new TaskCompletionSource();
        var id = Add(confirm: true);
        await Eventually(() => _storages.Fake.Waiting, "upload started");
        _service.Cancel(id);
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Canceled, job.State);
        Assert.All(job.Stages.Where(s => s.Stage is JobStage.Confirm or JobStage.Bucket), s => Assert.Equal(StageState.NotStarted, s.State));
        await Eventually(() => _storages.Fake.Canceled, "upload canceled");
    }

    [Fact]
    public async Task The_original_is_never_deleted_but_a_working_copy_goes_once_archive_and_bucket_have_it()
    {
        _db.AddToLibrary(_sha);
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

    [Fact]
    public void Adding_is_blocked_while_no_archive_storage_is_set()
    {
        _storages.Store.Delete(_archive.Id);
        Assert.Equal("未设置归档存储，无法添加媒体。", _service.AddBlockedReason);
        var e = Assert.Throws<InvalidOperationException>(() => Add());
        Assert.Equal("未设置归档存储，无法添加媒体。", e.Message);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task AddFileAsync_returns_null_without_an_archive_storage()
    {
        _storages.Store.Delete(_archive.Id);
        Assert.Null(await _service.AddFileAsync(_original, _pipeline.FindPreset(null), false));
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task An_object_storage_archive_is_written_through_the_client_and_doubles_as_the_source()
    {
        _storages.Store.Delete(_archive.Id);
        var s3Archive = _storages.Store.Add(StorageRecord.New(StorageKind.S3) with
        {
            Bucket = "arc", Endpoint = "s3.example", AccessKeyId = "AK", SecretAccessKey = "SK",
        });
        Assert.True(_storages.Store.Get(s3Archive.Id)!.IsArchive);

        _db.AddToLibrary(_sha);
        var id = Add(confirm: true);
        await Eventually(() => Store.Get(id)!.State == JobState.Queued, "Queued");
        var uid = new FileStore(_db.Database).GetUid(_sha)!;
        var key = $"archive/未分类/{uid}.mkv";
        Assert.Equal(new FileArchive(s3Archive.Id, key), new FileStore(_db.Database).GetArchive(_sha));
        Assert.Equal(File.ReadAllBytes(_original), _storages.Fake.Content(key));
        // Nothing is staged: the workers read the archive object directly.
        Assert.DoesNotContain(StorageKeys.Source(_sha), _storages.Fake.Keys);
        var job = Store.Get(id)!;
        Assert.Equal(StageState.Done, job.Stage(JobStage.Bucket).State);
        Assert.Null(job.SourceStorageId);

        // The worker's source URL points at the archive object.
        var worker = Worker();
        var claimed = _dispatch.Claim(worker, new ClaimRequest(1))!;
        Assert.Equal("fake://" + key, claimed.Source.Url);
    }

    [Fact]
    public async Task Without_a_streaming_storage_the_bucket_stage_fails_for_a_local_archive()
    {
        _db.AddToLibrary(_sha);
        _storages.Store.Delete(_streaming.Id);
        Assert.Null(_storages.Store.ImageStorage);
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Bucket).State == StageState.Failed, "Bucket Failed");
        Assert.Equal(StreamingTarget.Missing, StageOf(id, JobStage.Bucket).Error);
        Assert.Empty(_storages.Fake.Keys);
    }

    [Fact]
    public void Dispatch_is_unavailable_without_any_streaming_storage()
    {
        var storage = new StorageDispatchStorage(_storages.Store, _service, new LibraryStore(_db.Database));
        Assert.Null(storage.Unavailable);
        _storages.Store.SetAccess(_streaming.Id, AccessMode.None, null, null, null);
        Assert.Equal("没有可用的流媒体存储", storage.Unavailable);
    }

    [Fact]
    public void Claiming_presigns_the_staged_source_and_records_the_output_storage()
    {
        var id = QueueConfirmed();
        Assert.Equal(_streaming.Id, Store.Get(id)!.SourceStorageId);
        Assert.Null(Store.Get(id)!.OutputStorageId);

        var claimed = _dispatch.Claim(Worker(), new ClaimRequest(1))!;
        Assert.Equal(id, claimed.Id);
        Assert.Equal("fake://" + StorageKeys.Source(_sha), claimed.Source.Url);
        Assert.Equal(("media", $"media/{id}-1/"), (claimed.Output.Bucket, claimed.Output.Prefix));
        Assert.Equal("https://s3.example", claimed.Output.Endpoint);
        Assert.Equal(_streaming.Id, Store.Get(id)!.OutputStorageId);
    }

    [Fact]
    public void Completing_a_job_deletes_the_staged_source_from_its_storage()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        using var manifest = JsonDocument.Parse("{}");
        Assert.Equal(DispatchResult.Ok, _dispatch.Complete(worker, id, new CompleteRequest(manifest.RootElement.Clone())));
        Assert.True(SpinWait.SpinUntil(() => !_storages.Fake.Has(StorageKeys.Source(_sha)), TimeSpan.FromSeconds(10)));
    }

    private ItemRecord FileUnder(ItemKind parentKind, string? streamingStorageId)
    {
        var library = new LibraryStore(_db.Database);
        var lib = library.CreateLibrary("剧集", LibraryCategory.Video);
        var parent = library.CreateItem(ItemRecord.New(lib.Id, null, parentKind, "系列") with { SortOrder = -1, StreamingStorageId = streamingStorageId });
        library.CreateItems([(ItemRecord.New(lib.Id, parent.Id, ItemKind.Video, "第一集") with { SortOrder = -1 }, _sha)]);
        return parent;
    }

    [Fact]
    public void The_streaming_storage_of_the_media_decides_where_the_output_goes()
    {
        var other = _storages.AddStreaming(makeDefault: false, bucket: "other-bucket");
        FileUnder(ItemKind.Collection, other.Id);
        var id = QueueConfirmed();

        var claimed = _dispatch.Claim(Worker(), new ClaimRequest(1))!;
        Assert.Equal(("other-bucket", $"media/{id}-1/"), (claimed.Output.Bucket, claimed.Output.Prefix));
        Assert.Equal(other.Id, Store.Get(id)!.OutputStorageId);
        // The source stays where it was staged (the media's storage at that time).
        Assert.Equal("fake://" + StorageKeys.Source(_sha), claimed.Source.Url);
    }

    [Fact]
    public void Without_its_own_storage_the_media_streams_from_its_library()
    {
        var other = _storages.AddStreaming(makeDefault: false, bucket: "library-bucket");
        var parent = FileUnder(ItemKind.Collection, null);
        new LibraryStore(_db.Database).SetLibraryStreamingStorage(parent.LibraryId, other.Id);
        var id = QueueConfirmed();
        var claimed = _dispatch.Claim(Worker(), new ClaimRequest(1))!;
        Assert.Equal("library-bucket", claimed.Output.Bucket);
        Assert.Equal(other.Id, Store.Get(id)!.OutputStorageId);
        Assert.Equal(other.Id, Store.Get(id)!.SourceStorageId);
    }

    [Fact]
    public void A_job_whose_library_has_no_location_waits_without_holding_up_the_next_one()
    {
        var parent = FileUnder(ItemKind.Collection, null);
        var library = new LibraryStore(_db.Database);
        var id = QueueConfirmed();
        // No default location, and with two usable storages none is picked.
        var other = _storages.AddStreaming(makeDefault: false, bucket: "other-bucket");
        _storages.Settings.DefaultLocations = new();
        var worker = Worker();
        Assert.Null(_dispatch.Claim(worker, new ClaimRequest(1)));
        var waiting = Store.Get(id)!;
        Assert.Equal((JobState.Queued, StreamingTarget.Missing, 0), (waiting.State, waiting.Error, waiting.Attempts));
        var next = Guid.CreateVersion7().ToString();
        Store.Add(next, _db.AddVideo(), "next.mkv", null, "p", "{}", JobState.Queued);
        Assert.Equal(next, Store.TryClaim(worker.Id, j => j.Id == id ? StreamingTarget.Missing : null)!.Id);

        library.SetLibraryStreamingStorage(parent.LibraryId, other.Id);
        Assert.Equal("other-bucket", _dispatch.Claim(worker, new ClaimRequest(1))!.Output.Bucket);
        Assert.Null(Store.Get(id)!.Error);
    }

    [Fact]
    public void A_media_storage_that_cannot_stream_falls_back_to_the_library()
    {
        FileUnder(ItemKind.Collection, "no-such-storage");
        var id = QueueConfirmed();
        var claimed = _dispatch.Claim(Worker(), new ClaimRequest(1))!;
        Assert.Equal("media", claimed.Output.Bucket);
        Assert.Equal(_streaming.Id, Store.Get(id)!.OutputStorageId);
    }

    [Fact]
    public async Task A_file_in_no_library_stays_local_and_goes_on_once_it_is_in_one()
    {
        var id = Add(confirm: true);
        await Eventually(() => StageOf(id, JobStage.Archive).State == StageState.Done, "the local archive");
        _service.StartPendingWork();
        Assert.Equal((JobState.Archiving, null, StageState.NotStarted), (Store.Get(id)!.State, Store.Get(id)!.Error, StageOf(id, JobStage.Bucket).State));
        Assert.Empty(_storages.Fake.Keys);
        var library = new LibraryStore(_db.Database);
        Assert.True(_service.WaitsForLibrary(Store.Get(id)!, library.FiledFiles()));
        // It can be filed from 未分类.
        var item = library.PrimaryItemOf(_sha)!;
        Assert.Equal(LibraryStore.UnsortedId, item.LibraryId);
        var target = library.CreateLibrary("电影", LibraryCategory.Video);
        library.MoveItem(item.Id, target.Id, null, 0);
        _service.StartFiled();
        await Eventually(() => Store.Get(id)!.State == JobState.Queued, "Queued");
        Assert.False(_service.WaitsForLibrary(Store.Get(id)!, library.FiledFiles()));

        // Back before a worker took it: it waits again, and that is no error.
        library.MoveItem(item.Id, LibraryStore.UnsortedId, null, 0);
        Assert.Null(_dispatch.Claim(Worker(), new ClaimRequest(1)));
        Assert.Equal((JobState.Queued, null), (Store.Get(id)!.State, Store.Get(id)!.Error));
        library.MoveItem(item.Id, target.Id, null, 0);
        Assert.Equal(id, _dispatch.Claim(_workers.ListWorkers()[0], new ClaimRequest(1))!.Id);
    }

    [Fact]
    public void A_file_in_no_media_uses_the_only_streaming_storage()
    {
        var id = QueueConfirmed();
        Assert.Equal("media", _dispatch.Claim(Worker(), new ClaimRequest(1))!.Output.Bucket);
        Assert.Equal(_streaming.Id, Store.Get(id)!.OutputStorageId);
    }

    [Fact]
    public void A_worker_failure_queues_the_partial_output_for_deletion()
    {
        var id = QueueConfirmed();
        var worker = Worker();
        _dispatch.Claim(worker, new ClaimRequest(1));
        _dispatch.Fail(worker, id, new FailRequest("boom", null));
        var row = Assert.Single(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddMinutes(11)));
        Assert.Equal((_streaming.Id, $"media/{id}-1/", true, "partial"), (row.StorageId, row.Target, row.IsPrefix, row.Reason));
    }

    [Fact]
    public void Canceling_a_running_job_queues_the_partial_output_and_canceling_a_waiting_one_queues_nothing()
    {
        var id = QueueConfirmed();
        _service.Cancel(id);  // still queued, never claimed
        Assert.Empty(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddDays(1)));

        _service.Retry(id);
        Assert.True(SpinWait.SpinUntil(() => Store.Get(id)!.State == JobState.Queued, TimeSpan.FromSeconds(10)));
        _dispatch.Claim(Worker(), new ClaimRequest(1));
        _service.Cancel(id);
        var row = Assert.Single(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddMinutes(11)));
        Assert.Equal($"media/{id}-1/", row.Target);
        Assert.Empty(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddMinutes(5)));
    }
}
