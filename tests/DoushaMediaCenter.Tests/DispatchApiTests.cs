using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Dispatch;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace DoushaMediaCenter.Tests;

public sealed class DispatchApiTests : IAsyncLifetime
{
    private const string Secret = "join-secret";

    private readonly TestDatabase _db = new();
    private readonly FakeStorage _storage = new();
    private readonly DispatchSettings _settings = new() { JoinSecret = Secret, MaxSlots = 2, CpuLimit = 80 };
    private TranscodeStore _store = null!;
    private WorkerStore _workers = null!;
    private PurgeStore _purge = null!;
    private DispatchService _service = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _store = new TranscodeStore(_db.Database);
        _workers = new WorkerStore(_db.App);
        _purge = new PurgeStore(_db.Database);
        _service = new DispatchService(_store, _workers, () => _settings, _storage, _purge);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        DispatchApi.ConfigureServices(builder.Services);
        _app = builder.Build();
        DispatchApi.Map(_app, _service);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _db.Dispose();
    }

    private string QueueJob()
    {
        var sha = _db.AddVideo();
        var plan = JsonSerializer.Serialize(TranscodePlanner.Plan(new MediaInfoStore(_db.Database).LoadSource(sha)!, new TranscodePreset(),
            new AudioSettings()), ProtocolJson.Options);
        var id = Guid.NewGuid().ToString();
        _store.Add(id, sha, "movie.mkv", null, TranscodePreset.StandardName, plan, JobState.Queued);
        return id;
    }

    private async Task<string> RegisterAsync()
    {
        var response = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/register",
            new { joinSecret = Secret, name = "test-worker", host = new { hostname = "box", cores = 8 } });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("workerId").GetString()));
        var token = json.RootElement.GetProperty("token").GetString()!;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    [Fact]
    public async Task Register_rejects_a_wrong_join_secret()
    {
        var response = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/register", new { joinSecret = "nope", name = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Requests_without_a_valid_token_are_unauthorized()
    {
        var response = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "forged");
        response = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/heartbeat", new { slots = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Register_claim_progress_complete()
    {
        var jobId = QueueJob();
        var token = await RegisterAsync();
        Assert.Null(_workers.FindWorkerByToken(token)); // stored hashed only
        Assert.NotNull(_workers.FindWorkerByToken(DispatchService.HashToken(token)));

        var heartbeat = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/heartbeat",
            new { slots = 2, running = Array.Empty<string>(), host = new { cpu = "x" }, version = "1.0.0" });
        heartbeat.EnsureSuccessStatusCode();
        using (var hb = JsonDocument.Parse(await heartbeat.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, hb.RootElement.GetProperty("settings").GetProperty("maxSlots").GetInt32());
            Assert.Equal(80, hb.RootElement.GetProperty("settings").GetProperty("cpuLimit").GetInt32());
        }

        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 0 })).StatusCode);

        var claim = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 });
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        using (var job = JsonDocument.Parse(await claim.Content.ReadAsStringAsync()))
        {
            var root = job.RootElement;
            Assert.Equal(jobId, root.GetProperty("id").GetString());
            var sha = root.GetProperty("sourceSha256").GetString()!;
            Assert.Equal(1000, root.GetProperty("sourceSize").GetInt64());
            Assert.Equal($"https://dist.example/source/{sha}", root.GetProperty("source").GetProperty("url").GetString());
            Assert.Equal("movie.mkv", root.GetProperty("source").GetProperty("fileName").GetString());
            Assert.Equal($"media/{jobId}-1/", root.GetProperty("output").GetProperty("prefix").GetString());
            Assert.Equal("media-bucket", root.GetProperty("output").GetProperty("bucket").GetString());
            Assert.Equal("1080-h265", root.GetProperty("plan").GetProperty("video")[0].GetProperty("id").GetString());
        }
        Assert.Equal(JobState.Running, _store.Get(jobId)!.State);
        // The claim records which storage the output goes to.
        Assert.Equal(FakeStorage.OutputStorageId, _store.Get(jobId)!.OutputStorageId);

        // Nothing else queued.
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).StatusCode);

        var progress = await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/progress",
            new { phase = "Transcoding", percent = 42.5, speed = 1.8 });
        Assert.Equal(HttpStatusCode.OK, progress.StatusCode);
        Assert.Equal(("Transcoding", 42.5), (_store.Get(jobId)!.Phase, _store.Get(jobId)!.Progress));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/progress", new { phase = "Dancing", percent = 1 })).StatusCode);

        var shaOfJob = _store.Get(jobId)!.Sha256;
        var manifest = new
        {
            jobId, sourceSha256 = shaOfJob, durationMs = 60000,
            video = new[] { new { id = "1080-h265", codec = "h265", width = 1920, height = 1080, frameRate = 23.976, bitRate = 4_800_000,
                peakBitRate = 9_000_000, key = $"media/{shaOfJob}/video/1080-h265.mp4", playlistKey = $"media/{shaOfJob}/video/1080-h265.m3u8",
                codecs = "hvc1.2.4.L120.90", size = 123 } },
            audio = Array.Empty<object>(), subtitles = Array.Empty<object>(), bitrateKey = $"media/{shaOfJob}/bitrate.json",
            files = Array.Empty<object>(),
        };
        var complete = await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/complete", new { manifest });
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal(JobState.Completed, _store.Get(jobId)!.State);
        var output = Assert.Single(_store.ListOutputs());
        Assert.Equal((shaOfJob, jobId, $"media/{jobId}-1/", FakeStorage.OutputStorageId), (output.Sha256, output.JobId, output.Prefix, output.StorageId));
        Assert.Empty(_purge.Due(DateTimeOffset.UtcNow.AddDays(1)));  // a finished job leaves nothing to clean up
        Assert.Contains("1080-h265", output.Manifest);
        Assert.Contains(shaOfJob, _storage.Deleted);

        // The job is done: further reports are refused so the worker drops it.
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/progress", new { phase = "Uploading", percent = 99 })).StatusCode);
    }

    [Fact]
    public async Task Fail_records_the_error_and_deletes_the_source()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        var fail = await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/fail", new { error = "ffmpeg exited 1", log = "tail" });
        Assert.Equal(HttpStatusCode.OK, fail.StatusCode);
        var job = _store.Get(jobId)!;
        Assert.Equal((JobState.Failed, "ffmpeg exited 1", "tail"), (job.State, job.Error, job.ErrorLog));
        Assert.Contains(job.Sha256, _storage.Deleted);
    }

    [Fact]
    public async Task Canceled_job_answers_conflict()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        _store.SetState(jobId, JobState.Canceled);
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/complete", new { manifest = new { } })).StatusCode);
    }

    [Fact]
    public async Task Stale_jobs_are_failed_not_requeued()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        Assert.Equal(0, _service.ReclaimStale());

        var old = DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id", ("$t", old), ("$id", jobId));
        Assert.Equal(1, _service.ReclaimStale());
        var job = _store.Get(jobId)!;
        Assert.Equal(JobState.Failed, job.State);
        Assert.Equal(StageState.Failed, job.Stage(JobStage.Transcode).State);
        Assert.Contains("Worker 失联", job.Error);

        var again = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 });
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
    }

    [Fact]
    public async Task Silence_while_the_server_was_down_does_not_reclaim()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        var old = DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id", ("$t", old), ("$id", jobId));

        // MediaCenter was closed for 31 minutes and started listening 5 minutes ago: the worker gets its full time.
        Assert.Equal(0, _service.ReclaimStale(DateTimeOffset.UtcNow.AddMinutes(-5)));
        Assert.Equal(JobState.Running, _store.Get(jobId)!.State);

        Assert.Equal(1, _service.ReclaimStale(DateTimeOffset.UtcNow.AddMinutes(-31)));
        Assert.Equal(JobState.Failed, _store.Get(jobId)!.State);
    }

    [Fact]
    public async Task Heartbeat_fails_jobs_a_restarted_worker_no_longer_runs()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        // Claimed long ago but missing from the heartbeat.
        _db.Execute("UPDATE TranscodeJob SET ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()), ("$id", jobId));
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/heartbeat", new { slots = 1, running = Array.Empty<string>() }))
            .EnsureSuccessStatusCode();
        Assert.Equal(JobState.Failed, _store.Get(jobId)!.State);
    }

    [Fact]
    public async Task No_jobs_are_handed_out_while_storage_is_not_set_up()
    {
        QueueJob();
        await RegisterAsync();
        _storage.Reason = "S3 媒体桶未设置";
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).StatusCode);
    }

    private PurgeRecord SinglePartialPurge(string jobId, int attempt)
    {
        var row = Assert.Single(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(11)));
        Assert.Equal((FakeStorage.OutputStorageId, $"media/{jobId}-{attempt}/", true, "partial"), (row.StorageId, row.Target, row.IsPrefix, row.Reason));
        // Delayed, so a worker that is still running stops (409) before the objects disappear.
        Assert.Empty(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(5)));
        return row;
    }

    [Fact]
    public async Task A_reported_failure_queues_the_partial_output_for_deletion_in_ten_minutes()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/fail", new { error = "x" })).EnsureSuccessStatusCode();
        SinglePartialPurge(jobId, 1);
    }

    [Fact]
    public async Task A_rejected_failure_report_queues_nothing()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        _store.SetState(jobId, JobState.Canceled);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/fail", new { error = "x" })).StatusCode);
        Assert.Empty(_purge.Due(DateTimeOffset.UtcNow.AddDays(1)));
    }

    [Fact]
    public async Task A_stale_job_queues_its_partial_output_for_deletion()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        var old = DateTimeOffset.UtcNow.AddMinutes(-31).ToUnixTimeMilliseconds();
        _db.Execute("UPDATE TranscodeJob SET LastReportAt = $t, ClaimedAt = $t WHERE Id = $id", ("$t", old), ("$id", jobId));
        Assert.Equal(1, _service.ReclaimStale());
        SinglePartialPurge(jobId, 1);
    }

    [Fact]
    public async Task A_job_the_restarted_worker_lost_queues_its_partial_output_for_deletion()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        _db.Execute("UPDATE TranscodeJob SET ClaimedAt = $t WHERE Id = $id",
            ("$t", DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()), ("$id", jobId));
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/workers/heartbeat", new { slots = 1, running = Array.Empty<string>() })).EnsureSuccessStatusCode();
        SinglePartialPurge(jobId, 1);
    }

    [Fact]
    public async Task A_second_attempt_of_the_same_job_uses_a_new_prefix()
    {
        var jobId = QueueJob();
        await RegisterAsync();
        (await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 })).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync($"{DispatchApi.Prefix}/jobs/{jobId}/fail", new { error = "x" })).EnsureSuccessStatusCode();
        _db.Execute("UPDATE TranscodeJob SET State = 'Queued' WHERE Id = $id", ("$id", jobId));
        var claim = await _client.PostAsJsonAsync(DispatchApi.Prefix + "/jobs/claim", new { freeSlots = 1 });
        using var job = JsonDocument.Parse(await claim.Content.ReadAsStringAsync());
        Assert.Equal($"media/{jobId}-2/", job.RootElement.GetProperty("output").GetProperty("prefix").GetString());
        Assert.Equal($"media/{jobId}-1/", Assert.Single(_purge.Due(DateTimeOffset.UtcNow.AddMinutes(11))).Target);
    }

    private sealed class FakeStorage : IDispatchStorage
    {
        public ConcurrentBag<string> Deleted { get; } = [];
        public string? Reason { get; set; }
        public string? Unavailable => Reason;

        public const string OutputStorageId = "streaming-1";

        public string PresignSource(TranscodeJobRecord job, TimeSpan lifetime) => $"https://dist.example/source/{job.Sha256}";

        public (JobOutput Output, string StorageId) OutputFor(TranscodeJobRecord job) =>
            (new("https://s3.example", "us-east-1", "media-bucket", "AK", "SK", null, StorageKeys.OutputPrefix(job.Id, job.Attempts), true),
                OutputStorageId);

        public Task DeleteSourceAsync(TranscodeJobRecord job)
        {
            Deleted.Add(job.Sha256);
            return Task.CompletedTask;
        }
    }
}
