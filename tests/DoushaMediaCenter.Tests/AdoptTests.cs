using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Tests;

/// <summary>AdoptionService (AdoptAsync, DropOtherEncodes, CheckNow) and AdoptUploadTask with a fake storage client.</summary>
public sealed class AdoptTests : IDisposable
{
    private static readonly VideoRung Rung = new("720p", "h264", 1280, 720, 22, 4000);

    private readonly List<TestFixture> _fixtures = [];

    public void Dispose()
    {
        foreach (var f in _fixtures)
            f.Dispose();
    }

    private sealed class TestFixture : IDisposable
    {
        public TestFixture(bool archive = true, bool streaming = true)
        {
            Db = new TestDatabase();
            var bytes = RandomNumberGenerator.GetBytes(4096);
            Sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Source = Path.Combine(Db.Directory, "drop", "clip.mkv");
            Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
            File.WriteAllBytes(Source, bytes);
            Db.AddVideo(Sha);
            Db.Execute("UPDATE File SET Size = $size WHERE Sha256 = $sha", ("$size", bytes.Length), ("$sha", Sha));

            Settings = new JsonSettings<PipelineSettings>($"adopt-test-{Guid.NewGuid():N}.json");
            Settings.Value.Storage.WorkingDirectory = Path.Combine(Db.Directory, "work");
            Storages = new TestStorages(Db);
            if (archive)
                Archive = Storages.AddLocalArchive();
            if (streaming)
                Streaming = Storages.AddStreaming();
            Tasks = new TaskCenter();
            Transcode = new TranscodeService(Db.Database, Settings, Tasks, new DoushaMediaCenter.Library.FileRegistry(Db.Database, Tasks),
                Storages.Store)
            {
                StorageFactory = Storages.Create,
            };
            Library = new LibraryStore(Db.Database);
            Quality = new QualityStore(Path.Combine(Db.Directory, "quality"));
            Service = new AdoptionService(Db.Database, Transcode, Library, Storages.Store, new PurgeStore(Db.Database), Tasks, Quality,
                Path.Combine(Db.Directory, "adopted"));
            Key = new QualityKey(Sha, "q720", 17.5, ProbeEncoder.Gpu);
        }

        public TestDatabase Db { get; }
        public string Sha { get; }
        public string Source { get; }
        public JsonSettings<PipelineSettings> Settings { get; }
        public TestStorages Storages { get; }
        public StorageRecord? Archive { get; }
        public StorageRecord? Streaming { get; }
        public TaskCenter Tasks { get; }
        public TranscodeService Transcode { get; }
        public LibraryStore Library { get; }
        public QualityStore Quality { get; }
        public AdoptionService Service { get; }
        public QualityKey Key { get; }

        public void Dispose() => Db.Dispose();

        public string PackageDir => Path.Combine(Db.Directory, "adopted", Sha, "id1");

        public string WriteEncode(QualityKey? key = null)
        {
            var path = Quality.EncodePathOf(key ?? Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
            return path;
        }

        /// <summary>A job row in the given state without going through AddRecorded (works without an archive storage).</summary>
        public string AddJob(JobState state = JobState.Pending, string? id = null)
        {
            id ??= Guid.NewGuid().ToString();
            Transcode.Store.Add(id, Sha, "clip.mkv", Source, "p", Transcode.CreatePlan(Sha, Settings.Value.FindPreset(null)), state);
            return id;
        }

        public AdoptionRecord Put(string? jobId, AdoptionState state = AdoptionState.Ready, string id = "id1",
            DateTimeOffset? created = null)
        {
            var at = created ?? DateTimeOffset.UtcNow.AddMinutes(-1);
            var record = new AdoptionRecord(Sha, id, jobId, Key.Quality, Rung, 4, Key.Crf, Key.Encoder, Quality.EncodePathOf(Key),
                PackageDir, state, null, null, at, at);
            Service.Store.Put(record);
            return record;
        }

        /// <summary>Moves the file's item from 未分类 into a real library.</summary>
        public void Place()
        {
            Library.EnsureUnsorted(Sha, "clip.mkv");
            var lib = Library.CreateLibrary("电影", LibraryCategory.Video);
            Library.MoveItem(Library.PrimaryItemOf(Sha)!.Id, lib.Id, null, 0);
        }

        /// <summary>A finished local package (as AdoptPackager leaves it) in <see cref="PackageDir"/>.</summary>
        public void WritePackage(string jobId)
        {
            var outDir = AdoptPackager.OutDir(PackageDir);
            Directory.CreateDirectory(Path.Combine(outDir, "video"));
            File.WriteAllBytes(Path.Combine(outDir, "video", "720p.mp4"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(outDir, "video", "720p.m3u8"), "#EXTM3U");
            File.WriteAllText(Path.Combine(outDir, "bitrate.json"), "{}");
            var manifest = new PackageManifest
            {
                JobId = jobId,
                SourceSha256 = Sha,
                DurationMs = 60000,
                Video = [new PackageVideo { Id = "720p", Codec = "h264", Key = "video/720p.mp4", PlaylistKey = "video/720p.m3u8", Codecs = "avc1.64001f" }],
                BitrateKey = "bitrate.json",
            };
            File.WriteAllText(Path.Combine(PackageDir, AdoptPackager.PackageFile), JsonSerializer.Serialize(manifest, ProtocolJson.Options));
        }

        public string Text(string sql)
        {
            using var connection = Db.Database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar()) ?? "";
        }

        public AdoptionRecord Record => Service.Store.Get(Sha)!;
    }

    private TestFixture Fixture(bool archive = true, bool streaming = true)
    {
        var f = new TestFixture(archive, streaming);
        _fixtures.Add(f);
        return f;
    }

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

    // ---- AdoptAsync ----

    private static AdoptRequest Request(TestFixture f) =>
        new(f.Sha, f.Source, "clip.mkv", new TranscodePlan(4, "p", [Rung], [], [], false, false), Rung, f.Key);

    [Fact]
    public async Task AdoptAsync_without_an_archive_storage_is_refused()
    {
        var f = Fixture(archive: false, streaming: false);
        f.WriteEncode();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AdoptAsync(Request(f)));
        Assert.Contains("归档", e.Message);
        Assert.Null(f.Service.Store.Get(f.Sha));
    }

    [Fact]
    public async Task AdoptAsync_without_a_kept_encode_is_refused()
    {
        var f = Fixture();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AdoptAsync(Request(f)));
        Assert.Contains("没有保留整片编码结果", e.Message);
        Assert.Null(f.Service.Store.Get(f.Sha));
    }

    [Theory]
    [InlineData(AdoptionState.Packaging)]
    [InlineData(AdoptionState.Uploading)]
    public async Task AdoptAsync_is_refused_while_the_previous_setting_is_processing(AdoptionState state)
    {
        var f = Fixture();
        f.WriteEncode();
        f.Put(null, state);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AdoptAsync(Request(f)));
        Assert.Contains("上一次设置还在处理中", e.Message);
        Assert.Equal("id1", f.Record.Id);
    }

    [Fact]
    public async Task AdoptAsync_creates_a_pending_job_at_the_same_crf_and_records_the_setting()
    {
        var f = Fixture();
        f.WriteEncode();
        var initial = PlanCrf.Read(f.Transcode.CreatePlan(f.Sha, f.Settings.Value.FindPreset(null)))!.Video[0].Crf;
        Assert.NotEqual(f.Key.Crf, initial);

        var rungs = PlanCrf.Read(f.Transcode.CreatePlan(f.Sha, f.Settings.Value.FindPreset(null)))!.Video;
        await f.Service.AdoptAsync(Request(f) with { Rung = rungs[0] });

        var record = f.Record;
        var job = f.Transcode.Store.Get(record.JobId!)!;
        Assert.Equal(JobState.Pending, job.State);
        Assert.Equal(f.Key.Crf, PlanCrf.Read(job.Plan)!.Video[0].Crf);
        Assert.Equal((17.5, ProbeEncoder.Gpu, f.Key.Quality, 4), (record.Crf, record.Encoder, record.Quality, record.SegmentSeconds));
        Assert.Equal(f.Quality.EncodePathOf(f.Key), record.EncodePath);
        Assert.Equal(LibraryStore.UnsortedId, f.Library.PrimaryItemOf(f.Sha)!.LibraryId);
    }

    [Fact]
    public async Task AdoptAsync_reuses_an_unconfirmed_job_and_sets_its_crf()
    {
        var f = Fixture();
        f.WriteEncode();
        var jobId = f.Transcode.AddRecorded(f.Sha, f.Source, f.Settings.Value.FindPreset(null), confirm: false);
        var edited = PlanCrf.Apply(f.Transcode.Store.Get(jobId)!.Plan, new Dictionary<string, double> { [PlanCrf.Read(f.Transcode.Store.Get(jobId)!.Plan)!.Video[0].Id] = 30 });
        f.Transcode.Store.SetPlan(jobId, f.Transcode.Store.Get(jobId)!.Preset, edited);

        var rungs = PlanCrf.Read(f.Transcode.CreatePlan(f.Sha, f.Settings.Value.FindPreset(null)))!.Video;
        await f.Service.AdoptAsync(Request(f) with { Rung = rungs[0] });

        Assert.Equal(jobId, f.Record.JobId);
        Assert.Equal(f.Key.Crf, PlanCrf.Read(f.Transcode.Store.Get(jobId)!.Plan)!.Video[0].Crf);
        Assert.Equal("1", f.Text($"SELECT count(*) FROM TranscodeJob WHERE Sha256 = '{f.Sha}'"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdoptAsync_for_a_completed_file_uses_its_job_and_keeps_the_output(bool worker)
    {
        var f = Fixture();
        f.WriteEncode();
        var store = f.Transcode.Store;
        var jobId = f.AddJob(JobState.Queued);
        Assert.Equal(jobId, store.TryClaim("w")!.Id);
        if (worker)
            store.SetOutputStorage(jobId, "s");
        Assert.True(store.Complete(jobId, "w", "{}"));
        var output = store.CurrentOutput(f.Sha)!.Value.Id;

        var rungs = PlanCrf.Read(f.Transcode.CreatePlan(f.Sha, f.Settings.Value.FindPreset(null)))!.Video;
        await f.Service.AdoptAsync(Request(f) with { Rung = rungs[0] });

        var job = Assert.Single(store.List());
        Assert.Equal((jobId, JobState.Pending, (DateTimeOffset?)null), (job.Id, job.State, job.FinishedAt));
        Assert.Equal(jobId, f.Record.JobId);
        Assert.Equal(f.Key.Crf, PlanCrf.Read(job.Plan)!.Video[0].Crf);
        foreach (var stage in new[] { JobStage.Archive, JobStage.Confirm, JobStage.Bucket, JobStage.Transcode, JobStage.Process })
            Assert.Equal(StageState.NotStarted, job.Stage(stage).State);

        // Canceled before it began: what is being watched stays.
        f.Transcode.Cancel(jobId);
        Assert.Equal(output, store.CurrentOutput(f.Sha)!.Value.Id);
        Assert.Equal("0", f.Text("SELECT count(*) FROM PendingPurge"));
    }

    // ---- DropOtherEncodes ----

    [Fact]
    public void DropOtherEncodes_keeps_only_the_set_encode_and_leaves_unset_files_alone()
    {
        var f = Fixture();
        var set = f.WriteEncode(f.Key);
        var other1 = f.WriteEncode(f.Key with { Crf = 20 });
        var other2 = f.WriteEncode(f.Key with { Encoder = ProbeEncoder.Cpu });
        f.Put(null);

        var shaB = f.Db.AddVideo();
        var b1 = f.WriteEncode(new QualityKey(shaB, "q720", 17.5, ProbeEncoder.Gpu));
        var b2 = f.WriteEncode(new QualityKey(shaB, "q720", 20, ProbeEncoder.Gpu));

        Assert.Equal(2, f.Service.DropOtherEncodes([f.Sha, shaB, "no-such-sha"]));

        Assert.True(File.Exists(set));
        Assert.False(File.Exists(other1));
        Assert.False(File.Exists(other2));
        Assert.True(File.Exists(b1));
        Assert.True(File.Exists(b2));
        Assert.Equal(0, f.Service.DropOtherEncodes([f.Sha, shaB]));
    }

    // ---- CheckNow ----

    [Fact]
    public async Task Nothing_is_sent_until_the_job_is_started()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId);

        f.Service.CheckNow();

        var waiting = f.Transcode.Store.Get(jobId)!;
        Assert.Equal((StageState.NotStarted, StageState.NotStarted, StageState.NotStarted),
            (waiting.Stage(JobStage.Confirm).State, waiting.Stage(JobStage.Archive).State, waiting.Stage(JobStage.Bucket).State));
        Assert.Equal(AdoptionState.Ready, f.Record.State);
        Assert.Empty(f.Storages.Fake.Keys);

        var confirmed = 0;
        f.Transcode.Confirmed += () => confirmed++;
        f.Transcode.Confirm(jobId);
        Assert.Equal(1, confirmed);
        Assert.NotEqual(StageState.NotStarted, f.Transcode.Store.Get(jobId)!.Stage(JobStage.Archive).State);
        f.Service.CheckNow();

        Assert.Equal(StageState.Done, f.Transcode.Store.Get(jobId)!.Stage(JobStage.Confirm).State);
        Assert.Contains(f.Record.State, new[] { AdoptionState.Ready, AdoptionState.Uploading, AdoptionState.Uploaded });

        await Eventually(() => f.Record.State == AdoptionState.Uploaded && !Directory.Exists(f.PackageDir), "the upload");
        Assert.StartsWith("adopt-", f.Text($"SELECT OutputId FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Equal(f.Streaming!.Id, f.Text("SELECT StorageId FROM TranscodeOutput"));
    }

    [Fact]
    public void CheckNow_without_a_streaming_storage_keeps_the_package_Ready()
    {
        var f = Fixture(streaming: false);
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId);

        f.Transcode.Confirm(jobId);
        f.Service.CheckNow();

        Assert.Equal(StageState.Done, f.Transcode.Store.Get(jobId)!.Stage(JobStage.Confirm).State);
        Assert.Equal(AdoptionState.Ready, f.Record.State);
        Assert.True(Directory.Exists(f.PackageDir));
        Assert.Empty(f.Storages.Fake.Keys);
    }

    [Fact]
    public void CheckNow_marks_the_package_Superseded_when_the_job_has_completed()
    {
        var f = Fixture();
        var jobId = f.AddJob(JobState.Completed);
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId);

        f.Service.CheckNow();

        Assert.Equal(AdoptionState.Superseded, f.Record.State);
        Assert.False(Directory.Exists(f.PackageDir));
        Assert.Empty(f.Storages.Fake.Keys);
    }

    [Fact]
    public void CheckNow_marks_the_package_Superseded_when_a_newer_worker_output_is_current()
    {
        var f = Fixture();
        var done = f.AddJob(JobState.Queued, "done-job");
        f.Db.Execute("UPDATE TranscodeJob SET OutputStorageId = 'st' WHERE Id = 'done-job'");
        Assert.Equal("done-job", f.Transcode.Store.TryClaim("w")?.Id);
        Assert.True(f.Transcode.Store.Complete("done-job", "w", "{}"));
        var jobId = f.AddJob(JobState.Pending, "other-job");
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId, created: DateTimeOffset.UtcNow.AddMinutes(-5));

        f.Service.CheckNow();

        Assert.Equal(done + "-1", f.Transcode.Store.CurrentOutput(f.Sha)!.Value.Id);
        Assert.Equal(AdoptionState.Superseded, f.Record.State);
    }

    [Theory]
    [InlineData(JobState.Canceled, false)]
    [InlineData(JobState.Pending, false)]
    [InlineData(JobState.Failed, true)]
    public async Task Deleting_takes_the_job_the_setting_the_local_encodes_and_the_video_together(JobState state, bool filed)
    {
        var f = Fixture();
        var encode = f.WriteEncode();
        var jobId = f.AddJob(state);
        if (filed)
            f.Place();
        else
            f.Library.EnsureUnsorted(f.Sha, "clip.mkv");
        f.WritePackage(jobId);
        f.Put(jobId);
        f.Service.CheckNow();
        Assert.NotNull(f.Library.PrimaryItemOf(f.Sha));

        await f.Service.DeleteFileAsync(f.Sha);

        Assert.Empty(f.Transcode.Store.List());
        Assert.Null(f.Library.PrimaryItemOf(f.Sha));
        // An upload that had begun ends first.
        await Eventually(() => f.Service.Store.Get(f.Sha) == null && !Directory.Exists(f.PackageDir), "the record and the package to go");
        Assert.False(File.Exists(encode));
        Assert.True(File.Exists(f.Source));
    }

    [Fact]
    public void Encodes_that_were_only_tried_are_dropped()
    {
        var f = Fixture();
        var encode = f.WriteEncode();
        f.Service.BeingTried = _ => true;
        f.Service.DropUnused(f.Sha);
        Assert.True(File.Exists(encode));

        f.Service.BeingTried = _ => false;
        var jobId = f.AddJob(JobState.Failed);
        f.Put(jobId, AdoptionState.Failed);  // may be tried again
        f.Service.DropUnused(f.Sha);
        Assert.True(File.Exists(encode));

        f.Put(jobId, AdoptionState.Uploaded);
        f.Service.DropUnused(f.Sha);
        Assert.False(File.Exists(encode));
    }

    // ---- AdoptUploadTask ----

    [Fact]
    public async Task AdoptUploadTask_uploads_every_file_then_the_manifest_and_records_the_output()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        var record = f.Put(jobId, AdoptionState.Ready);
        f.Quality.Save(new QualityRecord
        {
            Key = f.Key, Scope = ProbeScope.Full, SourceDuration = 2, MaxKbps = 0, Spans = [(0, 2)],
            Frames = [new ProbeFrame(0, 1, 90), new ProbeFrame(1, 1, 96)], Created = DateTimeOffset.UtcNow,
        });
        var (set, other, wanted) = (f.WriteEncode(), f.WriteEncode(f.Key with { Crf = 30 }), f.Key with { Crf = 31 });
        f.WriteEncode(wanted);
        f.Quality.Pending.Put(new PendingEncode(wanted, f.Source, 1, "clip.mkv", PlanCrf.Read(f.Transcode.CreatePlan(f.Sha, f.Settings.Value.FindPreset(null)))!,
            record.Rung, 2, true, DateTimeOffset.UtcNow));

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Record.State == AdoptionState.Uploaded && !Directory.Exists(f.PackageDir) && !File.Exists(set) && !File.Exists(other),
            "the upload");
        // The local encodes are gone, what was measured is not; one that is about to be set stays.
        Assert.True(f.Quality.HasFull(f.Key));
        Assert.True(f.Quality.HasEncode(wanted));
        Assert.True(f.Service.IsUploaded(f.Key));
        Assert.False(f.Service.IsUploaded(wanted));
        // The local encode's own measurement is the output's VMAF.
        Assert.Equal([new OutputVmaf("720p", 90, 93, 96)], f.Transcode.Store.ListVmaf()[jobId].Vmaf);
        Assert.Equal("0", f.Text("SELECT count(*) FROM PendingPurge"));

        var outputId = f.Record.OutputId!;
        var prefix = $"media/{outputId}/";
        Assert.StartsWith("adopt-", outputId);
        Assert.Equal([prefix + "bitrate.json", prefix + "manifest.json", prefix + "video/720p.m3u8", prefix + "video/720p.mp4"],
            f.Storages.Fake.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.EndsWith("manifest.json", f.Storages.Fake.Calls.Last(c => c.StartsWith("Put", StringComparison.Ordinal)));
        Assert.Equal("application/json", f.Storages.Fake.ContentTypes[prefix + "manifest.json"]);

        var stored = JsonSerializer.Deserialize<PackageManifest>(
            f.Text($"SELECT Manifest FROM TranscodeOutput WHERE Id = '{outputId}'"), ProtocolJson.Options)!;
        Assert.Equal(prefix + "video/720p.mp4", stored.Video[0].Key);
        Assert.Equal(prefix + "bitrate.json", stored.BitrateKey);
        Assert.Equal(3, stored.Files.Count);
        Assert.All(stored.Files, file => Assert.Equal(64, file.Sha256.Length));
        Assert.Equal(4, stored.Files.Single(file => file.Key.EndsWith(".mp4", StringComparison.Ordinal)).Size);
        Assert.Equal(outputId, f.Text($"SELECT OutputId FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Equal($"{f.Streaming!.Id}|{prefix}|{jobId}",
            f.Text($"SELECT StorageId || '|' || Prefix || '|' || JobId FROM TranscodeOutput WHERE Id = '{outputId}'"));
        Assert.False(Directory.Exists(f.PackageDir));
    }

    [Fact]
    public async Task AdoptUploadTask_failure_goes_back_to_Ready_and_queues_the_partial_prefix_for_deletion()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        var record = f.Put(jobId, AdoptionState.Ready);
        f.Storages.Fake.ThrowOn.Add("PutFileAsync");

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Record is { State: AdoptionState.Ready, Error: not null }, "the failure");

        Assert.StartsWith("上传失败：", f.Record.Error);
        Assert.Equal("0", f.Text("SELECT count(*) FROM TranscodeOutput"));
        Assert.Equal("", f.Text($"SELECT OutputId FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.True(Directory.Exists(f.PackageDir));
        Assert.Equal($"{f.Streaming!.Id}|1",
            f.Text("SELECT StorageId || '|' || IsPrefix FROM PendingPurge WHERE Reason = 'partial' AND Target LIKE 'media/adopt-%/'"));
        // Registered before uploading, then released: due within the normal delay, not 100 years away.
        var due = new PurgeStore(f.Db.Database).Due(DateTimeOffset.UtcNow.AddHours(1));
        Assert.Single(due);
    }

    [Fact]
    public async Task AdoptUploadTask_holds_the_prefix_while_uploading()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        var record = f.Put(jobId, AdoptionState.Ready);
        var gate = f.Storages.Fake.Gate = new TaskCompletionSource();

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Storages.Fake.Waiting, "the first put");

        Assert.Equal(AdoptionState.Uploading, f.Record.State);
        Assert.Equal("1", f.Text("SELECT count(*) FROM PendingPurge WHERE Reason = 'partial' AND NotBefore > 4000000000000"));
        gate.SetResult();
        await Eventually(() => f.Record.State == AdoptionState.Uploaded && !Directory.Exists(f.PackageDir), "the upload");
    }

    [Fact]
    public async Task AdoptUploadTask_after_a_worker_output_discards_the_upload_and_keeps_the_output()
    {
        var f = Fixture();
        f.AddJob(JobState.Queued, "done-job");
        f.Db.Execute("UPDATE TranscodeJob SET OutputStorageId = 'st' WHERE Id = 'done-job'");
        Assert.Equal("done-job", f.Transcode.Store.TryClaim("w")?.Id);
        var jobId = f.AddJob(JobState.Pending, "other-job");
        f.Place();
        f.WritePackage(jobId);
        var record = f.Put(jobId, AdoptionState.Ready);
        var gate = f.Storages.Fake.Gate = new TaskCompletionSource();

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Storages.Fake.Waiting, "the first put");
        // The Worker finishes while the package is being uploaded.
        Assert.True(f.Transcode.Store.Complete("done-job", "w", "{}"));
        gate.SetResult();
        await Eventually(() => f.Record.State == AdoptionState.Superseded && !Directory.Exists(f.PackageDir), "Superseded");
        await Eventually(() => new PurgeStore(f.Db.Database).Due(DateTimeOffset.UtcNow.AddHours(1)).Count == 1, "the released hold");

        Assert.Equal("done-job-1", f.Text($"SELECT OutputId FROM File WHERE Sha256 = '{f.Sha}'"));
        Assert.Null(f.Record.Error);
    }

    [Fact]
    public async Task A_queued_upload_that_is_canceled_leaves_the_package_Ready_and_is_not_queued_twice()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Transcode.Store.SetStage(jobId, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId, AdoptionState.Ready);
        // Occupy the transfer pool so the upload stays queued.
        var capacity = f.Tasks.Scheduler.GetCapacity(ResourcePools.Transfer);
        var gate = new TaskCompletionSource();
        var blockers = Enumerable.Range(0, capacity).Select(_ => f.Tasks.Enqueue(new BlockerTask(gate.Task))).ToList();
        await Eventually(() => blockers.All(b => b.Started), "the blockers");

        f.Service.CheckNow();
        var first = f.Service.UploadTaskOf(f.Record.Id);
        Assert.NotNull(first);
        f.Service.CheckNow();
        Assert.Same(first, f.Service.UploadTaskOf(f.Record.Id));
        Assert.Equal(AdoptionState.Ready, f.Record.State);

        first!.Cancel();
        await Eventually(() => first.ScheduledState == TaskState.Canceled, "the cancellation");
        Assert.Equal(AdoptionState.Ready, f.Record.State);
        Assert.Empty(f.Storages.Fake.Keys);

        f.Service.CheckNow();
        Assert.NotSame(first, f.Service.UploadTaskOf(f.Record.Id));
        gate.SetResult();
    }

    private sealed class BlockerTask(Task gate) : TrackedTask(TaskKind.Upload, "blocker")
    {
        public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Transfer];

        public volatile bool Started;

        protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
        {
            Started = true;
            await gate;
        }
    }

    [Fact]
    public async Task Concurrent_AdoptAsync_for_one_file_creates_one_job()
    {
        var f = Fixture();
        f.WriteEncode();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await f.Service.AdoptAsync(Request(f));
                return (Exception?)null;
            }
            catch (InvalidOperationException e)
            {
                return e;
            }
        }));

        Assert.Contains(results, e => e == null);
        Assert.All(results.OfType<Exception>(), e => Assert.Contains("上一次设置还在处理中", e.Message));
        Assert.Equal("1", f.Text($"SELECT count(*) FROM TranscodeJob WHERE Sha256 = '{f.Sha}'"));
    }

    [Fact]
    public void AddRecorded_called_concurrently_adds_one_job()
    {
        var f = Fixture();

        var ids = Enumerable.Range(0, 8).AsParallel()
            .Select(_ => f.Transcode.AddRecorded(f.Sha, f.Source, f.Settings.Value.FindPreset(null), confirm: false)).ToList();

        Assert.Single(ids.Distinct());
        Assert.Equal("1", f.Text($"SELECT count(*) FROM TranscodeJob WHERE Sha256 = '{f.Sha}'"));
    }

    [Fact]
    public void A_content_replace_fails_the_migrated_setting()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        f.WritePackage(jobId);
        f.Put(jobId, AdoptionState.Ready);
        var newSha = new string('b', 64);
        FileRekey.Run(f.Db.Database, f.Sha, new FileRecord(newSha, 2000, DateTimeOffset.UnixEpoch, "video/x-matroska"), null, "a.mkv", []);

        f.Service.OnFileReplaced(f.Sha, newSha);

        var record = f.Service.Store.Get(newSha)!;
        Assert.Equal((AdoptionState.Failed, "文件已替换，请重新设置"), (record.State, record.Error));
        Assert.False(Directory.Exists(f.PackageDir));
    }

    [Fact]
    public async Task AdoptUploadTask_for_a_deleted_job_fails_without_uploading()
    {
        var f = Fixture();
        f.Place();
        f.WritePackage("gone");
        var record = f.Put("gone", AdoptionState.Ready);

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Record.State == AdoptionState.Failed, "the failure");

        Assert.Contains("转码任务已删除", f.Record.Error);
        Assert.Empty(f.Storages.Fake.Keys);
        Assert.Equal("0", f.Text("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public async Task AdoptUploadTask_with_a_missing_package_fails_for_good()
    {
        var f = Fixture();
        var jobId = f.AddJob();
        f.Place();
        var record = f.Put(jobId, AdoptionState.Ready);

        f.Tasks.Enqueue(new AdoptUploadTask(f.Service, record, f.Streaming!, "clip.mkv"));
        await Eventually(() => f.Record.State == AdoptionState.Failed, "the failure");

        Assert.Contains("打包结果不存在", f.Record.Error);
        Assert.Empty(f.Storages.Fake.Keys);
    }

    [Theory]
    [InlineData("media/a/video/720p.mp4", "video/mp4")]
    [InlineData("media/a/audio/0.mp4", "audio/mp4")]
    [InlineData("media/a/video/720p.m3u8", "application/vnd.apple.mpegurl")]
    [InlineData("media/a/subs/0.vtt", "text/vtt; charset=utf-8")]
    [InlineData("media/a/bitrate.json", "application/json")]
    [InlineData("media/a/subs/0.sup", "application/octet-stream")]
    public void ContentTypeOf_matches_the_worker(string key, string expected) =>
        Assert.Equal(expected, AdoptUpload.ContentTypeOf(key));
}
