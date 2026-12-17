using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Tests;

/// <summary>只用 GPU 转码: a started job is encoded here, uploaded and completed; 删除 takes archive and stream away.</summary>
public sealed class GpuOnlyTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly TestStorages _storages;
    private readonly StorageRecord _streaming;
    private readonly JsonSettings<PipelineSettings> _settings = new($"gpu-test-{Guid.NewGuid():N}.json");
    private readonly TranscodeService _service;
    private readonly AdoptionService _adoptions;
    private readonly QualityStore _quality;
    private readonly LibraryStore _library;
    private readonly string _sha;
    private readonly string _source;

    public GpuOnlyTests()
    {
        var bytes = RandomNumberGenerator.GetBytes(4096);
        _sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _source = Path.Combine(_db.Directory, "drop", "clip.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(_source)!);
        File.WriteAllBytes(_source, bytes);
        _db.AddVideo(_sha);
        _db.Execute("UPDATE File SET Size = $size WHERE Sha256 = $sha", ("$size", bytes.Length), ("$sha", _sha));
        _settings.Value.Storage.WorkingDirectory = Path.Combine(_db.Directory, "work");
        _storages = new TestStorages(_db);
        _storages.AddLocalArchive();
        _streaming = _storages.AddStreaming();
        var tasks = new TaskCenter();
        _service = new TranscodeService(_db.Database, _settings, tasks, new FileRegistry(_db.Database, tasks), _storages.Store)
        {
            StorageFactory = _storages.Create,
            GpuOnly = () => true,
        };
        _library = new LibraryStore(_db.Database);
        _quality = new QualityStore(Path.Combine(_db.Directory, "quality"));
        _adoptions = new AdoptionService(_db.Database, _service, _library, _storages.Store, new PurgeStore(_db.Database), tasks, _quality,
            Path.Combine(_db.Directory, "adopted"));
    }

    public void Dispose() => _db.Dispose();

    private TranscodeStore Store => _service.Store;

    private string Add(bool confirm = true) => _service.AddRecorded(_sha, _source, _settings.Value.FindPreset(null), confirm);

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

    private string Scalar(string sql)
    {
        using var connection = _db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? "";
    }

    /// <summary>A packaged setting of the job, ready to upload.</summary>
    private AdoptionRecord PutPackage(string jobId)
    {
        var dir = Path.Combine(_db.Directory, "adopted", _sha, "id1");
        var outDir = AdoptPackager.OutDir(dir);
        Directory.CreateDirectory(Path.Combine(outDir, "video"));
        File.WriteAllBytes(Path.Combine(outDir, "video", "1080-h265.mp4"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(outDir, "video", "1080-h265.m3u8"), "#EXTM3U");
        File.WriteAllText(Path.Combine(outDir, "bitrate.json"), "{}");
        File.WriteAllText(Path.Combine(dir, AdoptPackager.PackageFile), JsonSerializer.Serialize(new PackageManifest
        {
            JobId = jobId, SourceSha256 = _sha, DurationMs = 60000, BitrateKey = "bitrate.json",
            Video = [new PackageVideo { Id = "1080-h265", Codec = "h265", Key = "video/1080-h265.mp4", PlaylistKey = "video/1080-h265.m3u8", Codecs = "" }],
        }, ProtocolJson.Options));
        var key = new QualityKey(_sha, "q", 22, ProbeEncoder.Gpu);
        var now = DateTimeOffset.UtcNow;
        var record = new AdoptionRecord(_sha, "id1", jobId, key.Quality, new VideoRung("1080-h265", "h265", 1920, 1080, 22, 0), 6, 22,
            ProbeEncoder.Gpu, _quality.EncodePathOf(key), dir, AdoptionState.Ready, null, null, now, now);
        _adoptions.Store.Put(record);
        return record;
    }

    [Fact]
    public async Task A_started_job_is_encoded_with_its_best_quality_and_not_handed_to_workers()
    {
        var encodes = new List<PendingEncode>();
        var gate = new TaskCompletionSource<string?>();
        _adoptions.Encode = (e, report, _) =>
        {
            encodes.Add(e);
            report(0.25);
            return gate.Task;
        };
        var id = Add(confirm: false);
        _adoptions.CheckNow();
        Assert.Empty(encodes);

        Assert.Equal(id, Add(confirm: true));  // 确定 starts the one that is there
        _adoptions.CheckNow();
        _adoptions.CheckNow();
        var encode = Assert.Single(encodes);
        var plan = PlanCrf.Read(Store.Get(id)!.Plan)!;
        Assert.Equal((plan.Video[0].Id, plan.Video[0].Crf, _source), (encode.Rung.Id, encode.Key.Crf, encode.Source));
        var job = Store.Get(id)!;
        Assert.Equal(JobState.Archiving, job.State);
        Assert.Equal((StageState.Running, 25.0), (job.Stage(JobStage.Transcode).State, job.Stage(JobStage.Transcode).Progress!.Value));
        Assert.Equal(StageState.NotStarted, job.Stage(JobStage.Bucket).State);
        Assert.Null(Store.TryClaim("w"));

        gate.SetResult("GPU 转码失败：x");
        await Eventually(() => Store.Get(id)!.State == JobState.Failed, "the failure");
        Assert.Equal((StageState.Failed, "GPU 转码失败：x"), (Store.Get(id)!.Stage(JobStage.Transcode).State, Store.Get(id)!.Error));
        Assert.DoesNotContain(_storages.Fake.Keys, k => k.StartsWith("source/", StringComparison.Ordinal));

        // A click on the failed stage encodes it again; canceling the job stops that.
        var stopped = false;
        _adoptions.Encode = async (_, _, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { stopped = true; }
            return "GPU 转码已取消";
        };
        _service.ToggleStage(id, JobStage.Transcode);
        _adoptions.CheckNow();
        Assert.Equal(JobState.Archiving, Store.Get(id)!.State);
        _service.Cancel(id);
        _adoptions.CheckNow();
        await Eventually(() => stopped, "the stop");
        Assert.Equal(JobState.Canceled, Store.Get(id)!.State);
    }

    [Fact]
    public async Task The_job_is_completed_once_the_package_is_uploaded()
    {
        var done = new List<string>();
        _service.CompletedLocally += done.Add;
        _adoptions.Encode = (_, _, _) => throw new InvalidOperationException("nothing to encode");
        var id = Add();
        _db.AddToLibrary(_sha);
        // Uploaded for a worker by an earlier version: not touched from here.
        await _storages.Fake.PutBytesAsync("source/" + _sha, [1], "", null, CancellationToken.None);
        Store.SetSourceStorage(id, _streaming.Id);
        PutPackage(id);
        // Encoded, not uploaded.
        Assert.Equal([new StreamTag("1080p: H.265 (22)", true, Local: true)], Store.ListStreams()[_sha].Tags);
        Assert.Null(Store.ListStreams()[_sha].OutputId);
        _adoptions.CheckNow();
        await Eventually(() => Store.Get(id)!.State == JobState.Completed, "completion");
        var job = Store.Get(id)!;
        Assert.Equal((StageState.Done, StageState.Done), (job.Stage(JobStage.Transcode).State, job.Stage(JobStage.Process).State));
        await Eventually(() => done.Count > 0, "the event");
        Assert.Equal([_sha], done);
        Assert.StartsWith("adopt-", Store.CurrentOutput(_sha)!.Value.Id);
        Assert.Equal([new StreamTag("1080p: H.265 (22)", true)], Store.ListStreams()[_sha].Tags);
        // The archive does not depend on the job being done.
        await Eventually(() => Store.Get(id)!.Stage(JobStage.Archive).State == StageState.Done, "the archive");
        await _adoptions.DeleteFileAsync(_sha);
        Assert.Equal(["source/" + _sha], _storages.Fake.Keys.Where(k => k.StartsWith("source/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_ready_package_waits_until_its_file_is_in_a_library_and_then_goes_on(bool bucketArchive)
    {
        _adoptions.Checking += _service.StartFiled;
        if (bucketArchive)
            _storages.Store.SetArchive(_streaming.Id);
        _library.EnsureUnsorted(_sha, "clip.mkv");
        var id = Add();
        PutPackage(id);
        _adoptions.CheckNow();
        _adoptions.CheckNow();
        if (!bucketArchive)
            await Eventually(() => Store.Get(id)!.Stage(JobStage.Archive).State == StageState.Done, "the local archive");
        await Task.Delay(200);
        Assert.Empty(_storages.Fake.Keys);
        Assert.Equal(AdoptionState.Ready, _adoptions.Store.Get(_sha)!.State);
        var job = Store.Get(id)!;
        Assert.Equal((JobState.Archiving, null), (job.State, job.Error));
        Assert.DoesNotContain(job.Stages, s => s.State == StageState.Failed);
        string Summary() => Views.JobSummary.Of(Store.List(), j => _service.WaitsForLibrary(j, _library.FiledFiles()));
        Assert.Equal("待归入媒体库 1", Summary());
        // Also after a restart.
        _service.StartPendingWork();
        Assert.Equal("待归入媒体库 1", Summary());
        Assert.Empty(_storages.Fake.Keys);

        // Into a media there: still not in a library. With the media into one: it goes on.
        var media = _library.CreateItem(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Collection, "媒体"));
        _library.MoveItem(_library.PrimaryItemOf(_sha)!.Id, LibraryStore.UnsortedId, media.Id, 0);
        _adoptions.CheckNow();
        Assert.Equal(AdoptionState.Ready, _adoptions.Store.Get(_sha)!.State);
        var library = _library.CreateLibrary("电影", LibraryCategory.Video);
        _library.MoveItem(media.Id, library.Id, null, 0);
        _adoptions.CheckNow();
        await Eventually(() => Store.Get(id) is { State: JobState.Completed } j && j.Stage(JobStage.Archive).State == StageState.Done, "completion");
        Assert.Equal("已完成 1", Summary());

        // Uploaded: moving it back and forth changes nothing.
        var (output, calls) = (Store.CurrentOutput(_sha), _storages.Fake.Calls.Count);
        _library.MoveItem(media.Id, LibraryStore.UnsortedId, null, 0);
        _adoptions.CheckNow();
        _library.MoveItem(media.Id, library.Id, null, 0);
        _adoptions.CheckNow();
        await Task.Delay(200);
        Assert.Equal((output, calls), (Store.CurrentOutput(_sha), _storages.Fake.Calls.Count));
        Assert.Equal((AdoptionState.Uploaded, "已完成 1"), (_adoptions.Store.Get(_sha)!.State, Summary()));
        Assert.Empty(new PurgeStore(_db.Database).Due(DateTimeOffset.UtcNow.AddDays(1)));
    }

    [Fact]
    public void A_job_that_failed_for_want_of_a_location_waits_in_unsorted()
    {
        _library.EnsureUnsorted(_sha, "clip.mkv");
        var id = Add();
        PutPackage(id);
        _adoptions.CheckNow();
        _service.FailLocal(id, JobStage.Process, StreamingTarget.Missing);
        _service.StartFiled();
        Assert.Equal((JobState.Archiving, null, StageState.NotStarted), (Store.Get(id)!.State, Store.Get(id)!.Error, Store.Get(id)!.Stage(JobStage.Process).State));

        // Any other failure stays one.
        _service.FailLocal(id, JobStage.Process, "x");
        _service.StartFiled();
        Assert.Equal(JobState.Failed, Store.Get(id)!.State);
    }

    [Fact]
    public void The_summary_follows_the_stages_of_a_started_job()
    {
        var id = Add(confirm: false);
        string Summary() => Views.JobSummary.Of(Store.List());
        Assert.Equal("待开始 1", Summary());

        // Encoded and packaged before 开始: the transcode stage is done.
        _adoptions.Store.Put(PutPackage(id) with { State = AdoptionState.Packaging });
        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done));
        Store.SetState(id, JobState.Archiving);
        Assert.Equal("等待转码 1", Summary());
        _adoptions.CheckNow();
        Assert.Equal(StageState.Done, Store.Get(id)!.Stage(JobStage.Transcode).State);

        Store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Running, 43));
        Assert.Equal("归档中 1", Summary());
        Store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Done, 100));
        Assert.Equal("等待上传 1", Summary());
        Store.SetStage(id, new StageRecord(JobStage.Process, StageState.Running, 0));
        Assert.Equal("上传中 1", Summary());
        Store.SetState(id, JobState.Completed);
        Assert.Equal("已完成 1", Summary());
    }

    [Fact]
    public async Task Packaging_ended_by_a_shutdown_is_not_a_failure()
    {
        var id = Add();
        var record = PutPackage(id) with { State = AdoptionState.Packaging };
        _adoptions.Store.Put(record);
        // There is no encode file: packaging fails at once, as when Windows ends ffmpeg.
        var stopping = true;
        var asked = 0;
        _adoptions.ShutdownGrace = TimeSpan.FromMilliseconds(100);
        _adoptions.SystemStopping = () =>
        {
            asked++;
            return stopping;
        };
        var input = new PackageInput(_sha, id, _source, record.EncodePath, record.Rung, 6, [], [], record.PackagePath);
        new TaskCenter().Enqueue(new AdoptPackageTask(_adoptions, record, input, "clip.mkv"));
        await Eventually(() => asked >= 2, "the failed packaging");
        Assert.Equal(AdoptionState.Packaging, _adoptions.Store.Get(_sha)!.State);
        Assert.NotEqual(JobState.Failed, Store.Get(id)!.State);

        // The shutdown was called off: it is packaged again, and now a failure is one.
        stopping = false;
        await Eventually(() => Store.Get(id)!.State == JobState.Failed, "the second packaging");
        Assert.Equal(AdoptionState.Failed, _adoptions.Store.Get(_sha)!.State);
    }

    [Fact]
    public async Task Retrying_a_failed_packaging_packages_again_without_starting_the_job()
    {
        var id = Add(confirm: false);
        var record = PutPackage(id) with { State = AdoptionState.Failed, Error = "打包失败：x" };
        _adoptions.Store.Put(record);
        Directory.CreateDirectory(Path.GetDirectoryName(record.EncodePath)!);
        File.WriteAllBytes(record.EncodePath, [1]);
        Library.LocalPaths.Remember(_sha, _source);
        _service.FailLocal(id, JobStage.Process, "打包失败：x");
        Assert.Equal(JobState.Failed, Store.Get(id)!.State);

        _service.Retry(id);
        // The clip is no video, so it fails again: with the packager's own reason now.
        await Eventually(() => Store.Get(id) is { State: JobState.Failed } j && j.Error != "打包失败：x", "the second packaging");
        Assert.Equal(StageState.NotStarted, Store.Get(id)!.Stage(JobStage.Confirm).State);
        Assert.StartsWith("打包失败：", _adoptions.Store.Get(_sha)!.Error);
        Assert.Empty(_storages.Fake.Keys);
    }

    [Fact]
    public void Adding_a_failed_file_again_uses_its_job()
    {
        var id = Add();
        _service.FailLocal(id, JobStage.Transcode, "x");
        Assert.Equal(id, Add(confirm: false));
        var job = Assert.Single(Store.List());
        Assert.Equal((JobState.Pending, null, StageState.NotStarted), (job.State, job.Error, job.Stage(JobStage.Confirm).State));

        _service.FailLocal(id, JobStage.Transcode, "x");
        Assert.Equal(id, Add(confirm: true));
        Assert.Equal(StageState.Done, Assert.Single(Store.List()).Stage(JobStage.Confirm).State);
    }

    [Fact]
    public async Task The_same_file_from_another_place_changes_nothing()
    {
        _db.AddToLibrary(_sha);
        var id = Add();
        Library.LocalPaths.Remember(_sha, _source);
        var record = PutPackage(id);
        _adoptions.CheckNow();
        await Eventually(() => Store.Get(id)!.State == JobState.Completed, "the upload");

        var copy = Path.Combine(_db.Directory, "elsewhere", "other name.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(_source, copy);
        // Known by size and time, as a file read before.
        _db.Execute("UPDATE File SET LastModified = $at WHERE Sha256 = $sha",
            ("$at", new DateTimeOffset(File.GetLastWriteTimeUtc(copy)).ToUnixTimeMilliseconds()), ("$sha", _sha));
        Assert.Equal(id, await _service.AddFileAsync(copy, _settings.Value.FindPreset(null), confirm: true));
        Assert.Equal(("clip.mkv", JobState.Completed), (Assert.Single(Store.List()).FileName, Store.Get(id)!.State));
        Assert.Equal(_source, Library.LocalPaths.Find(_sha));

        // Moved away: the new place counts.
        File.Delete(_source);
        Library.LocalPaths.Seen(_sha, copy);
        Assert.Equal(copy, Library.LocalPaths.Find(_sha));
    }

    [Fact]
    public async Task The_panel_shows_where_the_file_is()
    {
        IReadOnlyList<(string, string, string?)> Places() => _service.DescribeFile(_sha, "clip.mkv", _source)
            .Where(r => r.Name.EndsWith("位置")).Select(r => (r.Name, r.Value, r.FilePath)).ToList();

        var id = Add(confirm: false);
        Assert.Equal([("文件位置", _source, _source)], Places());

        _service.Confirm(id);
        await Eventually(() => _service.Archives.Find(_sha) != null, "the archive");
        var archived = _service.Archives.LocalPath(_sha)!;
        Assert.Equal([("归档位置", archived, archived), ("文件位置", _source, _source)], Places());
        Assert.Equal($"/select,\"{archived}\"", ShellOpen.RevealArguments(archived));

        // The local file is gone: only the archive is left, and Explorer would open the folder that still exists.
        File.Delete(_source);
        Assert.Equal([("归档位置", archived, archived)], Places());
        Assert.Equal($"\"{Path.GetDirectoryName(_source)}\"", ShellOpen.RevealArguments(_source));
    }

    [Fact]
    public void The_window_opens_with_the_quality_the_file_was_made_with()
    {
        QualityRecord Record(string quality, double crf, ProbeScope scope, int day) => new()
        {
            Key = new QualityKey(_sha, quality, crf, ProbeEncoder.Gpu), Scope = scope, SourceDuration = 60, MaxKbps = 0, Spans = [], Frames = [],
            Created = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero),
        };
        var setting = PutPackage(Add(confirm: false)) with { Quality = "720", Crf = 24 };
        QualityRecord[] records = [Record("480", 30, ProbeScope.Sample, 3), Record("1080", 22, ProbeScope.Full, 1)];
        Assert.Equal(("720", 24.0), AdoptionService.LastChoice(setting, records));
        Assert.Equal(("1080", 22.0), AdoptionService.LastChoice(setting with { State = AdoptionState.Failed }, records));
        Assert.Equal(("480", 30.0), AdoptionService.LastChoice(null, records[..1]));
        Assert.Null(AdoptionService.LastChoice(null, []));
    }

    [Fact]
    public async Task Jobs_started_for_a_worker_change_over()
    {
        var id = Add(confirm: false);
        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        Store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Failed, Error: "x"));
        Store.MoveTo(id, JobState.Failed, "x");
        _service.StartPendingWork();
        Assert.Equal((JobState.Archiving, StageState.NotStarted), (Store.Get(id)!.State, Store.Get(id)!.Stage(JobStage.Bucket).State));

        Store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Done, 100));
        Store.MoveTo(id, JobState.Queued);
        _service.StartPendingWork();
        Assert.Equal(JobState.Archiving, Store.Get(id)!.State);
        Assert.Null(Store.TryClaim("w"));
        await Eventually(() => Store.Get(id)!.Stage(JobStage.Archive).State == StageState.Done, "the archive");
    }

    [Fact]
    public async Task Deleting_takes_the_archive_and_the_stream_but_keeps_the_records()
    {
        _db.AddToLibrary(_sha);
        var id = Add();
        PutPackage(id);
        _adoptions.CheckNow();
        await Eventually(() => Store.Get(id) is { State: JobState.Completed } j && j.Stage(JobStage.Archive).State == StageState.Done, "completion");
        var output = Store.CurrentOutput(_sha)!.Value.Id;
        Assert.True(Store.SaveVmaf(output, [new OutputVmaf("1080-h265", 80, 95, 99)]));
        var archive = Assert.Single(Directory.GetFiles(_storages.ArchiveRoot, "*", SearchOption.AllDirectories));
        Assert.Contains(_storages.Fake.Keys, k => k.StartsWith($"media/{output}/", StringComparison.Ordinal));

        await _adoptions.DeleteFileAsync(_sha);
        Assert.Empty(Store.List());
        Assert.Null(Store.CurrentOutput(_sha));
        Assert.Null(new FileStore(_db.Database).GetArchive(_sha));
        Assert.Null(_adoptions.Store.Get(_sha));
        Assert.Null(_library.PrimaryItemOf(_sha));
        using (var purge = new PurgeService(new PurgeStore(_db.Database), _storages.Store, _storages.Create))
            await purge.RunOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(archive));
        Assert.DoesNotContain(_storages.Fake.Keys, k => k.StartsWith("media/", StringComparison.Ordinal));
        Assert.True(File.Exists(_source));
        Assert.Equal("95", Scalar($"SELECT Mean FROM OutputVmaf WHERE OutputId = '{output}'"));
        Assert.Equal("1", Scalar($"SELECT count(*) FROM MediaInfo WHERE Sha256 = '{_sha}'"));

        // Archived again before an unreachable storage got to the deletion: the new copy is safe.
        new PurgeStore(_db.Database).Add(_streaming.Id, "archive/a.mkv", false, "deleted", DateTimeOffset.UtcNow);
        new FileStore(_db.Database).SetArchive(_sha, _streaming.Id, "archive/a.mkv");
        Assert.Equal("0", Scalar("SELECT count(*) FROM PendingPurge"));
    }

    [Fact]
    public void Bars_show_the_original_first_then_the_renditions_from_the_lowest_quality()
    {
        var frames = Enumerable.Range(0, 9).Select(i => new ProbeFrame(i * 0.5, i < 2 ? 1000 : i < 4 ? 250 : 500, i < 2 ? 80 : i < 4 ? 100 : 95)).ToArray();
        var key = new QualityKey(_sha, "q", 22, ProbeEncoder.Gpu);
        _quality.Save(new QualityRecord
        {
            Key = key, Scope = ProbeScope.Full, SourceDuration = 4.5, MaxKbps = 0, Spans = [(0, 4.5)], Frames = frames, Created = DateTimeOffset.UtcNow,
        });
        PutPackage("j");
        void Output(string id, string videos)
        {
            _db.Execute("INSERT INTO TranscodeOutput (Id, Sha256, JobId, Prefix, Manifest, CompletedAt) VALUES ($id, $sha, 'j', 'x', $m, 1)",
                ("$id", id), ("$sha", _sha), ("$m", "{\"video\":[" + videos + "]}"));
        }
        static string V(string id, string codec, int height, long size) =>
            $"{{\"id\":\"{id}\",\"codec\":\"{codec}\",\"height\":{height},\"size\":{size},\"bitRate\":2000000,\"peakBitRate\":3000000}}";
        Output("adopt-1", V("1080-h265", "h265", 800, 1024));
        Output("w-1", string.Join(",", V("1080-h265", "h265", 1080, 8192), V("1080-h264", "h264", 1080, 4096), V("720-h265", "h265", 720, 10)));
        _db.Execute("UPDATE AdoptedEncode SET OutputId = 'adopt-1'");
        _db.Execute("INSERT INTO OutputVmaf (OutputId, VideoId, Min, Mean, Max, CreatedAt) VALUES ('w-1', '720-h265', 80, 95.5, 100, 1)");
        var packets = new PacketSizeStore(Path.Combine(_db.Directory, "packets"));
        packets.Save(_sha, new PacketSizes(0, 2500, [new PacketSample(0, 1000, true), new PacketSample(1500, 500, false), new PacketSample(2100, 1, false)]));
        var reader = new StreamBarReader(_db.Database, _quality, packets);

        var gpu = reader.Read(_sha, "adopt-1");
        Assert.Equal([("原片", StreamBarKind.Source, 100.0), ("1080p H.265", StreamBarKind.Gpu, 25.0)], gpu.Select(b => (b.Name, b.Kind, b.Percent)));
        // The half second at the end is no minimum.
        Assert.Equal("4/6(5)/8 kbps", gpu[0].KbpsText);
        Assert.Null(gpu[0].VmafText);
        Assert.Equal("4/8(9)/16 kbps", gpu[1].KbpsText);
        Assert.Equal("VMAF 80/95(92.8)/100", gpu[1].VmafText);

        var worker = reader.Read(_sha, "w-1");
        Assert.Equal(["原片", "720p H.265", "1080p H.264", "1080p H.265"], worker.Select(b => b.Name));
        Assert.Equal(100, worker[3].Percent);
        Assert.Equal("–/–(2,000)/3,000 kbps", worker[1].KbpsText);
        Assert.Equal("VMAF 80/–(95.5)/100", worker[1].VmafText);
        Assert.Null(worker[2].VmafText);
        Assert.Empty(reader.Read(_sha, "gone"));
    }

    [Fact]
    public void Stream_tags_join_codecs_of_one_quality_made_the_same_way()
    {
        Assert.Equal(
            [new StreamTag("1080p: H.265 (22)|H.264 (20.5)", true), new StreamTag("720p: H.265 (22)", true), new StreamTag("720p: H.264", false)],
            StreamTag.Of([("1080-h265", "h265", 800, true, 22), ("720-h264", "h264", 534, false, null), ("1080-h264", "h264", 800, true, 20.5), ("720-h265", "h265", 534, true, 22)]));
        Assert.Empty(StreamTag.Read("no json", true, _ => null));
    }
}
