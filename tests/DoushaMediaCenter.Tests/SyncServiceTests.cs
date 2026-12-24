using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Tests;

/// <summary>In-memory stand-in for the sync backend of plan section 6. Never touches the network.</summary>
public sealed class FakeSyncBackend : HttpMessageHandler
{
    public sealed record Call(string Method, string Path, string Query, JsonNode? Body, string? Authorization, string RawBody);

    readonly ConcurrentQueue<Call> _calls = new();
    int _inFlight;
    int _leases;

    public long AppliedSeq { get; set; }
    public int SchemaVersion { get; set; } = SyncSchema.Version;
    public string? ConflictHolder { get; set; }
    public Exception? Fail { get; set; }
    public int Push412Remaining { get; set; }
    public int MaxInFlight { get; private set; }

    /// <summary>Awaited at the start of every request (to hold a request open).</summary>
    public Func<Task>? Gate { get; set; }

    public IReadOnlyList<Call> Calls => [.. _calls];
    public IReadOnlyList<Call> To(string path) => [.. _calls.Where(c => c.Path == "/sync/v1/" + path)];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var body = raw.Length > 0 ? JsonNode.Parse(raw) : null;
        var path = request.RequestUri!.AbsolutePath;
        _calls.Enqueue(new Call(request.Method.Method, path, request.RequestUri.Query, body,
            request.Headers.Authorization?.ToString(), raw));

        var now = Interlocked.Increment(ref _inFlight);
        lock (this)
            MaxInFlight = Math.Max(MaxInFlight, now);
        try
        {
            if (Gate is { } gate)
                await gate();
            if (Fail is { } fail)
                throw fail;

            return path.Split('/')[^1] switch
            {
                "lease" => ConflictHolder is { } holder
                    ? Json(HttpStatusCode.Conflict, new JsonObject { ["holder"] = holder, ["expiresAt"] = 1L })
                    : Json(HttpStatusCode.OK, new JsonObject
                    {
                        ["token"] = "lease-" + Interlocked.Increment(ref _leases), ["expiresAt"] = 9_999_999_999L,
                        ["appliedSeq"] = AppliedSeq, ["schemaVersion"] = SchemaVersion,
                    }),
                "push" => Push(body!),
                "snapshot" => Snapshot(body!),
                "remote-changes" => Json(HttpStatusCode.OK, new JsonObject { ["changes"] = new JsonArray(), ["lastSeq"] = 0L }),
                "ack" => Json(HttpStatusCode.OK, new JsonObject()),
                "config" => Json(HttpStatusCode.OK, new JsonObject()),
                _ => Json(HttpStatusCode.NotFound, new JsonObject()),
            };
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    HttpResponseMessage Push(JsonNode body)
    {
        var baseSeq = body["baseSeq"]!.GetValue<long>();
        if (Push412Remaining > 0 || baseSeq != AppliedSeq)
        {
            if (Push412Remaining > 0)
                Push412Remaining--;
            return Json(HttpStatusCode.PreconditionFailed, new JsonObject { ["appliedSeq"] = AppliedSeq });
        }

        AppliedSeq = body["upToSeq"]!.GetValue<long>();
        return Json(HttpStatusCode.OK, new JsonObject { ["appliedSeq"] = AppliedSeq });
    }

    HttpResponseMessage Snapshot(JsonNode body)
    {
        if (body["last"]!.GetValue<bool>())
        {
            AppliedSeq = body["upToSeq"]!.GetValue<long>();
            SchemaVersion = SyncSchema.Version;
        }

        return Json(HttpStatusCode.OK, new JsonObject());
    }

    static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}

/// <summary>Collects everything written through Debug/Trace (Log.Write mirrors every line there).</summary>
public sealed class TraceCapture : TraceListener
{
    readonly ConcurrentQueue<string> _lines = new();

    public TraceCapture() => Trace.Listeners.Add(this);

    public string Text => string.Join('\n', _lines);

    public override void Write(string? message) => _lines.Enqueue(message ?? "");
    public override void WriteLine(string? message) => _lines.Enqueue(message ?? "");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Trace.Listeners.Remove(this);
        base.Dispose(disposing);
    }
}

/// <summary>A temp resource.db/app.db pair plus pipeline settings set up for sync against a <see cref="FakeSyncBackend"/>.</summary>
public sealed class SyncHarness : IDisposable
{
    public const string Token = "tok-SECRET-0123456789";
    public const string Url = "https://sync.test";

    public SyncHarness()
    {
        Db = new TestDatabase();
        Settings = new JsonSettings<PipelineSettings>(Db.App, "pipeline");
        var publish = Settings.Value.Publish;
        publish.BackendUrl = Url;
        publish.Token = Token;
        publish.CenterId = "center-1";
        Sync = new SyncService(Db.Database, Settings, () => new HttpClient(Backend, disposeHandler: false));
        Reader = new ChangeReader(Db.Database);
        Db.Execute("DELETE FROM ChangeLog");
    }

    public TestDatabase Db { get; }
    public JsonSettings<PipelineSettings> Settings { get; }
    public FakeSyncBackend Backend { get; } = new();
    public SyncService Sync { get; }
    public ChangeReader Reader { get; }

    public void AddFiles(int count, string prefix = "f") =>
        Db.Execute("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < $count) " +
                   "INSERT INTO File (Sha256, Uid, Size, LastModified, Mime) " +
                   "SELECT $prefix || printf('%08d', i), $prefix || 'u' || i, 1, 0, 'video/mp4' FROM n",
            ("$count", count), ("$prefix", prefix));

    public (string? RemoteId, long Pushed, long Pulled, long? LastSyncAt, string? LastError) State()
    {
        using var connection = Db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT RemoteId, PushedSeq, PulledSeq, LastSyncAt, LastError FROM SyncState WHERE Id = 1";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public void SetState(string? remoteId, long pushed, long pulled = 0) =>
        Db.Execute("UPDATE SyncState SET RemoteId = $r, PushedSeq = $p, PulledSeq = $l WHERE Id = 1",
            ("$r", remoteId), ("$p", pushed), ("$l", pulled));

    public long LogCount()
    {
        using var connection = Db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM ChangeLog";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void Dispose()
    {
        Sync.Dispose();
        Db.Dispose();
    }
}

public sealed class SyncServiceTests : IDisposable
{
    readonly SyncHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Status_is_not_set_without_address_or_token()
    {
        _h.Settings.Value.Publish.BackendUrl = " ";
        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal("未设置", _h.Sync.Status);

        _h.Settings.Value.Publish.BackendUrl = SyncHarness.Url;
        _h.Settings.Value.Publish.Token = null;
        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal("未设置", _h.Sync.Status);
        Assert.Empty(_h.Backend.Calls);
    }

    [Fact]
    public async Task Lease_conflict_shows_the_holder_and_pushes_nothing()
    {
        _h.AddFiles(3);
        _h.Backend.ConflictHolder = "other-pc";

        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Equal("另一个 MediaCenter 正在连接（other-pc）", _h.Sync.Status);
        Assert.Empty(_h.Backend.To("push"));
        Assert.Empty(_h.Backend.To("snapshot"));
        Assert.Equal(3, _h.LogCount());
        Assert.Contains("other-pc", _h.State().LastError);
    }

    [Fact]
    public async Task Status_change_is_raised()
    {
        var raised = 0;
        _h.Sync.StatusChanged += () => raised++;

        await _h.Sync.RunOnceAsync(CancellationToken.None);

        Assert.True(raised >= 1);
        Assert.StartsWith("已同步 ", _h.Sync.Status);
    }

    [Fact]
    public async Task First_run_pushes_pending_changes_updates_SyncState_and_prunes()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        _h.AddFiles(3);
        var last = _h.Reader.LastSeq();

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.StartsWith("已同步 ", _h.Sync.Status);
        Assert.Empty(_h.Backend.To("snapshot"));
        var push = Assert.Single(_h.Backend.To("push")).Body!;
        Assert.Equal(0, push["baseSeq"]!.GetValue<long>());
        Assert.Equal(last, push["upToSeq"]!.GetValue<long>());
        Assert.Equal(3, push["changes"]!.AsArray().Count);
        Assert.Equal("lease-1", push["token"]!.GetValue<string>());
        Assert.Equal("File", push["changes"]![0]!["table"]!.GetValue<string>());
        Assert.Equal("U", push["changes"]![0]!["op"]!.GetValue<string>());

        var state = _h.State();
        Assert.Equal(last, state.Pushed);
        Assert.Equal("https://sync.test", state.RemoteId);
        Assert.NotNull(state.LastSyncAt);
        Assert.Null(state.LastError);
        Assert.Equal(0, _h.LogCount());
        Assert.Equal(last, _h.Reader.LastSeq());
    }

    [Fact]
    public async Task Requests_carry_the_bearer_secret_and_the_center_id()
    {
        await _h.Sync.RunOnceAsync(CancellationToken.None);

        Assert.All(_h.Backend.Calls, c => Assert.Equal("Bearer " + SyncHarness.Token, c.Authorization));
        Assert.All(_h.Backend.Calls, c => Assert.StartsWith("/sync/v1/", c.Path));
        var lease = Assert.Single(_h.Backend.To("lease")).Body!;
        Assert.Equal("center-1", lease["centerId"]!.GetValue<string>());
        Assert.Null(lease["token"]);
    }

    [Fact]
    public async Task Second_run_renews_the_lease_with_the_previous_token()
    {
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        await _h.Sync.RunOnceAsync(CancellationToken.None);

        var leases = _h.Backend.To("lease");
        Assert.Equal(2, leases.Count);
        Assert.Equal("lease-1", leases[1].Body!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Nothing_pending_means_no_push()
    {
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Empty(_h.Backend.To("push"));
    }

    [Fact]
    public async Task Changes_made_after_a_sync_are_pushed_from_the_recorded_position()
    {
        _h.AddFiles(2, "a");
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        var first = _h.State().Pushed;

        _h.AddFiles(1, "b");
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        var push = _h.Backend.To("push").Last().Body!;
        Assert.Equal(first, push["baseSeq"]!.GetValue<long>());
        Assert.Single(push["changes"]!.AsArray());
        Assert.Equal(_h.Reader.LastSeq(), _h.State().Pushed);
    }

    [Fact]
    public async Task Large_backlogs_are_pushed_in_batches_of_2000_rows()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        _h.AddFiles(2500);
        var last = _h.Reader.LastSeq();

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        var pushes = _h.Backend.To("push");
        Assert.Equal(2, pushes.Count);
        Assert.Equal(2000, pushes[0].Body!["changes"]!.AsArray().Count);
        Assert.Equal(500, pushes[1].Body!["changes"]!.AsArray().Count);
        Assert.Equal(pushes[0].Body!["upToSeq"]!.GetValue<long>(), pushes[1].Body!["baseSeq"]!.GetValue<long>());
        Assert.Equal(last, _h.State().Pushed);
        Assert.Equal(0, _h.LogCount());
    }

    [Fact]
    public async Task Schema_mismatch_sends_a_snapshot_instead_of_a_push()
    {
        _h.AddFiles(3);
        var last = _h.Reader.LastSeq();
        _h.Backend.SchemaVersion = 0; // fresh remote (a different non-zero version is now refused, plan item 33)

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        var parts = _h.Backend.To("snapshot");
        Assert.NotEmpty(parts);
        Assert.Equal(Enumerable.Range(0, parts.Count), parts.Select(p => p.Body!["part"]!.GetValue<int>()));
        Assert.Equal(parts.Count - 1, parts.ToList().FindIndex(p => p.Body!["last"]!.GetValue<bool>()));
        Assert.All(parts, p => Assert.Equal(last, p.Body!["upToSeq"]!.GetValue<long>()));
        var files = parts.SelectMany(p => p.Body!["tables"]!.AsObject())
            .Where(t => t.Key == "File").Sum(t => t.Value!.AsArray().Count);
        Assert.Equal(3, files);
        Assert.Empty(_h.Backend.To("push"));
        Assert.Equal(last, _h.State().Pushed);
        Assert.Equal(0, _h.LogCount());
    }

    [Fact]
    public async Task Remote_behind_what_we_pushed_sends_a_snapshot()
    {
        _h.AddFiles(3);
        _h.SetState("https://sync.test", pushed: 2);
        _h.Backend.AppliedSeq = 0;
        var last = _h.Reader.LastSeq();

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.NotEmpty(_h.Backend.To("snapshot"));
        Assert.Equal(last, _h.State().Pushed);
    }

    [Fact]
    public async Task Changed_backend_url_sends_a_snapshot_and_records_the_new_remote()
    {
        _h.AddFiles(2);
        _h.SetState("https://old.test", pushed: 0);

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.NotEmpty(_h.Backend.To("snapshot"));
        Assert.Equal("https://sync.test", _h.State().RemoteId);
    }

    [Fact]
    public async Task Same_remote_in_step_does_not_snapshot()
    {
        _h.AddFiles(2);
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        var snapshots = _h.Backend.To("snapshot").Count; // first contact

        await _h.Sync.RunOnceAsync(CancellationToken.None);

        Assert.Equal(snapshots, _h.Backend.To("snapshot").Count);
    }

    [Fact]
    public async Task Remote_ahead_of_us_moves_PushedSeq_forward_without_snapshot()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        _h.Backend.AppliedSeq = 100;

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Empty(_h.Backend.To("snapshot"));
        Assert.Equal(100, _h.State().Pushed);
    }

    [Fact]
    public async Task Gap_412_realigns_by_leasing_again_and_retrying()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        _h.AddFiles(2);
        var last = _h.Reader.LastSeq();
        _h.Backend.Push412Remaining = 1;

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Equal(2, _h.Backend.To("lease").Count);
        Assert.Equal(2, _h.Backend.To("push").Count);
        Assert.StartsWith("已同步 ", _h.Sync.Status);
        Assert.Equal(last, _h.State().Pushed);
        Assert.Equal(0, _h.LogCount());
    }

    [Fact]
    public async Task Endless_412_ends_offline_instead_of_looping()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        _h.AddFiles(1);
        _h.Backend.Push412Remaining = int.MaxValue;

        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.StartsWith("离线：", _h.Sync.Status);
        Assert.Equal(1, _h.LogCount());
    }

    [Fact]
    public async Task Network_error_goes_offline_and_keeps_the_changes()
    {
        _h.AddFiles(2);
        _h.Backend.Fail = new HttpRequestException("boom");

        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Equal("离线：boom", _h.Sync.Status);
        Assert.Equal("boom", _h.State().LastError);
        Assert.Equal(2, _h.LogCount());

        // Back online: the same changes go out and the error clears.
        _h.Backend.Fail = null;
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Null(_h.State().LastError);
        Assert.Equal(0, _h.LogCount());
    }

    [Fact]
    public async Task Server_error_status_is_offline_with_the_status_code()
    {
        _h.Backend.Fail = null;
        var broken = new SyncHarness();
        try
        {
            // Unknown route -> 404 from the fake: reported like any other non-2xx.
            var service = new SyncService(broken.Db.Database, broken.Settings,
                () => new HttpClient(new StubHandler(HttpStatusCode.InternalServerError, "oops"), disposeHandler: false));
            Assert.False(await service.RunOnceAsync(CancellationToken.None));
            Assert.StartsWith("离线：500", service.Status);
            service.Dispose();
        }
        finally
        {
            broken.Dispose();
        }
    }

    [Fact]
    public async Task Cancelled_run_is_not_reported_as_offline()
    {
        using var cts = new CancellationTokenSource();
        _h.Backend.Gate = async () =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, cts.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.Sync.RunOnceAsync(cts.Token));
        Assert.DoesNotContain("离线", _h.Sync.Status);
    }

    [Fact]
    public async Task Runs_are_serialized()
    {
        var release = new TaskCompletionSource();
        _h.Backend.Gate = () => release.Task;

        var first = _h.Sync.RunOnceAsync(CancellationToken.None);
        var second = _h.Sync.RunOnceAsync(CancellationToken.None);
        await Task.Delay(300);
        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, _h.Backend.MaxInFlight);
        Assert.Equal(2, _h.Backend.To("lease").Count);
    }

    [Fact]
    public async Task Token_never_appears_in_logs_status_or_state()
    {
        using var capture = new TraceCapture();

        _h.AddFiles(2);
        await _h.Sync.RunOnceAsync(CancellationToken.None);                  // success
        _h.Backend.Fail = new HttpRequestException("network down");
        _h.AddFiles(1, "x");
        await _h.Sync.RunOnceAsync(CancellationToken.None);                  // offline
        _h.Backend.Fail = null;
        _h.Backend.ConflictHolder = "other";
        await _h.Sync.RunOnceAsync(CancellationToken.None);                  // conflict
        _h.Settings.Value.Publish.Token = null;
        await _h.Sync.RunOnceAsync(CancellationToken.None);                  // not set

        Assert.DoesNotContain(SyncHarness.Token, capture.Text);
        Assert.DoesNotContain(SyncHarness.Token, _h.Sync.Status);
        Assert.DoesNotContain(SyncHarness.Token, _h.State().LastError ?? "");
        // The secret only travels in the Authorization header, never in a URL or body.
        Assert.All(_h.Backend.Calls, c =>
        {
            Assert.DoesNotContain(SyncHarness.Token, c.Query);
            Assert.DoesNotContain(SyncHarness.Token, c.Path);
            Assert.DoesNotContain(SyncHarness.Token, c.RawBody);
        });
    }

    [Theory]
    [InlineData("http://media.example.com", false)]
    [InlineData("http://8.8.8.8:8096", false)]
    [InlineData("http://192.168.1.5:8096", true)]
    [InlineData("http://127.0.0.1:8096", true)]
    [InlineData("https://media.example.com", true)]
    public async Task Credentials_are_sent_only_over_https_or_to_the_local_network(string url, bool sent)
    {
        _h.Settings.Value.Publish.BackendUrl = url;
        _h.Sync.ConfigSource = () => new SyncConfig([], new ConfigWorker("https://w.example", "worker-secret"), []);

        Assert.Equal(sent, await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Equal(sent ? 1 : 0, _h.Backend.To("config").Count);
        if (!sent)
            Assert.Equal("后端地址不是 https 或内网地址，未发送存储密钥", _h.Sync.Status);
    }

    [Fact]
    public async Task First_contact_snapshots_and_includes_the_seed_library_row()
    {
        _h.AddFiles(2);

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        var parts = _h.Backend.To("snapshot");
        Assert.NotEmpty(parts);
        var libraries = parts.SelectMany(p => p.Body!["tables"]!.AsObject()).Where(t => t.Key == "Library")
            .SelectMany(t => t.Value!.AsArray()).ToList();
        Assert.Contains(libraries, l => l!["Id"]!.GetValue<string>() == "00000000-0000-4000-8000-000000000001");
        Assert.Empty(_h.Backend.To("push"));
        Assert.Equal("https://sync.test", _h.State().RemoteId);
    }

    [Fact]
    public async Task Sync_status_reaches_the_PublishScheduler_without_a_publish()
    {
        using var scheduler = new DoushaMediaCenter.Catalog.PublishScheduler(_h.Sync, _h.Settings);
        var raised = 0;
        scheduler.StatusChanged += () => raised++;
        _h.Backend.Fail = new HttpRequestException("boom");

        await _h.Sync.RunOnceAsync(CancellationToken.None); // as the 60 s timer does

        Assert.Equal("离线：boom", scheduler.Status);
        Assert.True(raised >= 1);

        _h.Backend.Fail = null;
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        Assert.StartsWith("已同步 ", scheduler.Status);
    }

    [Fact]
    public async Task A_write_during_a_slow_snapshot_part_succeeds()
    {
        _h.AddFiles(3);
        var release = new TaskCompletionSource();
        _h.Backend.Gate = () => _h.Backend.To("snapshot").Count > 0 ? release.Task : Task.CompletedTask;

        var run = _h.Sync.RunOnceAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_h.Backend.To("snapshot").Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.NotEmpty(_h.Backend.To("snapshot"));

        var write = Task.Run(() => _h.AddFiles(1, "during"));
        Assert.True(await Task.WhenAny(write, Task.Delay(5000)) == write, "write blocked during snapshot upload");
        await write;

        release.SetResult();
        Assert.True(await run);
        // The write happened after upTo was captured, so the normal push carries it.
        Assert.Contains(_h.Backend.To("push"), c => c.RawBody.Contains("during"));
    }

    [Fact]
    public async Task Offline_is_logged_once_per_state_change_without_the_token()
    {
        using var capture = new TraceCapture();
        _h.Backend.Fail = new HttpRequestException("boom");

        await _h.Sync.RunOnceAsync(CancellationToken.None);
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        await _h.Sync.RunOnceAsync(CancellationToken.None);

        var lines = capture.Text.Split('\n').Where(l => l.Contains("离线：boom")).ToList();
        Assert.Single(lines);
        Assert.DoesNotContain(SyncHarness.Token, capture.Text);

        // Recovery resets the memory: the next outage is logged again.
        _h.Backend.Fail = null;
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        _h.Backend.Fail = new HttpRequestException("boom");
        await _h.Sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, capture.Text.Split('\n').Count(l => l.Contains("离线：boom")));
    }

    [Fact]
    public async Task Applying_remote_changes_raises_RemoteApplied()
    {
        var handler = new RemoteChangesHandler(_h.Backend);
        var service = new SyncService(_h.Db.Database, _h.Settings, () => new HttpClient(handler, disposeHandler: false));
        var raised = 0;
        service.RemoteApplied = () => raised++;

        Assert.True(await service.RunOnceAsync(CancellationToken.None));
        service.Dispose();

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task Remote_changes_are_pulled_applied_and_acknowledged()
    {
        var handler = new RemoteChangesHandler(_h.Backend);
        var service = new SyncService(_h.Db.Database, _h.Settings, () => new HttpClient(handler, disposeHandler: false));

        Assert.True(await service.RunOnceAsync(CancellationToken.None));
        service.Dispose();

        Assert.Equal(1, Count("SELECT count(*) FROM File WHERE Sha256 = 'remote-file'"));
        Assert.Equal(0, _h.LogCount()); // no echo
        Assert.Equal(7, _h.State().Pulled);
        Assert.Equal(7, handler.Acked);
        Assert.Empty(_h.Backend.To("push"));
    }

    static SyncConfig Config(params string[] storageIds) =>
        new([.. storageIds.Select(id => new ConfigStorage(id, "S3", "bucket", "host", "us-east-1", false, true, "Worker", "Proxy", null, null, true))], null, []);

    sealed class RecordingImages(List<string> events) : ISyncImages
    {
        public int All;
        public int ForChanges;
        public int ForRows;

        public Task EnsureForChangesAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct)
        {
            ForChanges++;
            events.Add("images-changes");
            return Task.CompletedTask;
        }

        public Task EnsureForRowsAsync(string table, IReadOnlyList<System.Text.Json.Nodes.JsonObject> rows, CancellationToken ct)
        {
            ForRows++;
            events.Add("images-rows");
            return Task.CompletedTask;
        }

        public Task EnsureAllAsync(CancellationToken ct)
        {
            All++;
            events.Add("images-all");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Config_is_put_once_and_again_only_when_it_changes()
    {
        var images = new RecordingImages([]);
        var config = Config("s1");
        _h.Sync.ConfigSource = () => config;
        _h.Sync.Images = images;

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Single(_h.Backend.To("config"));
        Assert.Equal("PUT", _h.Backend.To("config")[0].Method);
        Assert.Equal("lease-1", _h.Backend.To("config")[0].Body!["token"]!.GetValue<string>());
        Assert.Equal(1, images.All);

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Single(_h.Backend.To("config"));
        Assert.Equal(1, images.All);

        config = Config("s1", "s2");
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal(2, _h.Backend.To("config").Count);
        Assert.Equal(2, images.All);
    }

    [Fact]
    public async Task Image_hooks_run_before_push_and_before_snapshot_parts()
    {
        _h.SetState("https://sync.test", pushed: 0); // not first contact
        var events = new List<string>();
        var images = new RecordingImages(events);
        _h.Sync.Images = images;

        _h.AddFiles(2);
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, images.ForChanges);
        Assert.Equal(0, images.ForRows);

        _h.Backend.SchemaVersion = 0;
        _h.AddFiles(1, "z");
        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, images.ForChanges); // the snapshot pass does not use the push hook
        Assert.True(images.ForRows >= 1);
        Assert.Equal(_h.Backend.To("snapshot").Count, images.ForRows);
    }

    [Fact]
    public async Task Job_reports_are_delivered_before_the_ack()
    {
        var events = new List<string>();
        IReadOnlyList<JobReport>? received = null;
        _h.Sync.JobReports = r =>
        {
            received = r;
            events.Add("reports");
        };
        var handler = new ReportHandler(_h.Backend, events);
        var service = new SyncService(_h.Db.Database, _h.Settings, () => new HttpClient(handler, disposeHandler: false))
        {
            JobReports = _h.Sync.JobReports,
        };

        Assert.True(await service.RunOnceAsync(CancellationToken.None));
        service.Dispose();

        var report = Assert.Single(received!);
        Assert.Equal("job-1", report.JobId);
        Assert.Equal("media/job-1-x/", report.Prefix);
        Assert.Equal("w1", report.WorkerId);
        Assert.Equal("fail", report.Kind);
        Assert.Equal("boom", report.Error);
        Assert.Equal(["fetch", "reports", "ack"], events);
        Assert.Equal(9, _h.State().Pulled);
    }

    [Fact]
    public async Task Different_nonzero_remote_schema_version_is_refused_with_a_status_and_no_snapshot()
    {
        _h.AddFiles(2);
        _h.Backend.SchemaVersion = SyncSchema.Version + 1;

        Assert.False(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.Equal($"后端数据结构版本 {SyncSchema.Version + 1} 与本机 {SyncSchema.Version} 不一致，请更新后端", _h.Sync.Status);
        Assert.Empty(_h.Backend.To("snapshot"));
        Assert.Empty(_h.Backend.To("push"));
        Assert.Equal(_h.Sync.Status, _h.State().LastError);
        Assert.Equal(2, _h.LogCount());
    }

    [Fact]
    public async Task Fresh_remote_schema_zero_snapshots_and_resets_PulledSeq()
    {
        _h.AddFiles(1);
        _h.SetState("https://sync.test", pushed: 0, pulled: 5);
        _h.Backend.SchemaVersion = 0;

        Assert.True(await _h.Sync.RunOnceAsync(CancellationToken.None));

        Assert.NotEmpty(_h.Backend.To("snapshot"));
        Assert.Equal(0, _h.State().Pulled);
    }

    /// <summary>Returns one JobReport change on the first remote-changes call and records the order of calls.</summary>
    sealed class ReportHandler(FakeSyncBackend inner, List<string> events) : DelegatingHandler(inner)
    {
        int _served;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/ack", StringComparison.Ordinal))
                events.Add("ack");
            else if (path.EndsWith("/remote-changes", StringComparison.Ordinal) && _served++ == 0)
            {
                events.Add("fetch");
                var json = new JsonObject
                {
                    ["lastSeq"] = 9L,
                    ["changes"] = new JsonArray(new JsonObject
                    {
                        ["seq"] = 9L, ["table"] = "JobReport", ["key"] = new JsonArray("job-1", "media/job-1-x/"), ["op"] = "U",
                        ["row"] = new JsonObject
                        {
                            ["workerId"] = "w1", ["kind"] = "fail", ["prefix"] = "media/job-1-x/", ["manifest"] = null,
                            ["error"] = "boom", ["log"] = null, ["reportedAt"] = 1L,
                        },
                    }),
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    long Count(string sql)
    {
        using var connection = _h.Db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    /// <summary>Delegates to the fake backend but returns one remote File row on the first remote-changes call.</summary>
    sealed class RemoteChangesHandler(FakeSyncBackend inner) : DelegatingHandler(inner)
    {
        int _served;
        public long Acked;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/ack", StringComparison.Ordinal))
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                Acked = body["seq"]!.GetValue<long>();
            }
            else if (path.EndsWith("/remote-changes", StringComparison.Ordinal) && _served++ == 0)
            {
                var json = new JsonObject
                {
                    ["lastSeq"] = 7L,
                    ["changes"] = new JsonArray(new JsonObject
                    {
                        ["seq"] = 7L, ["table"] = "File", ["key"] = new JsonArray("remote-file"), ["op"] = "U",
                        ["row"] = new JsonObject
                        {
                            ["Sha256"] = "remote-file", ["Uid"] = "ru", ["Size"] = 5L, ["LastModified"] = 0L,
                            ["Mime"] = "video/mp4", ["OutputId"] = null,
                        },
                    }),
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
