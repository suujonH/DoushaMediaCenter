using System.Net;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Sync;

/// <summary>
/// Keeps the remote in step with resource.db (plan section 6): lease, align, pull remote changes, push local changes.
/// Everything runs serially behind one semaphore. Any failure other than a lease conflict is reported as offline.
/// </summary>
public sealed class SyncService : IDisposable
{
    const int MaxAligns = 4;

    readonly ResourceDatabase _database;
    readonly JsonSettings<PipelineSettings> _settings;
    readonly Func<HttpClient>? _http;
    readonly Lazy<HttpClient> _ownHttp = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(100) });
    readonly ChangeReader _reader;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly CancellationTokenSource _lifetime = new();
    Timer? _timer;
    CancellationTokenSource? _kick;
    string? _leaseToken;
    string _status = "未设置";
    string? _configHash;
    string? _lastProblem;

    public SyncService(ResourceDatabase database, JsonSettings<PipelineSettings> settings, Func<HttpClient>? http = null)
    {
        _database = database;
        _settings = settings;
        _http = http;
        _reader = new ChangeReader(database);
    }

    public string Status
    {
        get => _status;
        private set
        {
            if (_status == value)
                return;
            _status = value;
            StatusChanged?.Invoke();
        }
    }

    public event Action? StatusChanged;

    /// <summary>Supplies the public storage/worker configuration pushed to the backend (PUT /config) when it changes.</summary>
    public Func<SyncConfig>? ConfigSource { get; set; }

    /// <summary>Uploads pictures referenced by rows before they are sent.</summary>
    public ISyncImages? Images { get; set; }

    /// <summary>Receives transcode reports relayed by the backend while this MediaCenter was unreachable.</summary>
    public Action<IReadOnlyList<JobReport>>? JobReports { get; set; }

    /// <summary>Raised after remote changes were written to resource.db (so panels refresh and the organizer runs).</summary>
    public Action? RemoteApplied { get; set; }

    /// <summary>Runs once now, then every 60 seconds (this also renews the lease).</summary>
    public void Start()
    {
        _timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(60));
    }

    /// <summary>Requests a sync soon; bursts of calls collapse into one run 5 seconds after the last call.</summary>
    public void Kick()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        var next = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Interlocked.Exchange(ref _kick, next)?.Cancel();
        _ = Task.Delay(TimeSpan.FromSeconds(5), next.Token).ContinueWith(
            t => { if (t.IsCompletedSuccessfully) return TickAsync(); return Task.CompletedTask; },
            TaskScheduler.Default);
    }

    async Task TickAsync()
    {
        try
        {
            await RunOnceAsync(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Sync", e.Message);
        }
    }

    /// <summary>One full pass. Returns true when the remote is up to date afterwards.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await RunCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<bool> RunCoreAsync(CancellationToken ct)
    {
        var publish = _settings.Value.Publish;
        if (string.IsNullOrWhiteSpace(publish.BackendUrl) ||
            string.IsNullOrWhiteSpace(publish.Token) || string.IsNullOrWhiteSpace(publish.CenterId) ||
            !Uri.TryCreate(publish.BackendUrl.Trim(), UriKind.Absolute, out var baseUrl))
        {
            Status = "未设置";
            return false;
        }

        var client = new SyncClient(_http?.Invoke() ?? _ownHttp.Value, baseUrl, publish.Token);
        var remoteId = baseUrl.AbsoluteUri.TrimEnd('/');
        try
        {
            for (var attempt = 0; attempt < MaxAligns; attempt++)
            {
                try
                {
                    await SyncPassAsync(client, publish.CenterId, baseUrl, remoteId, ct);
                    Status = $"已同步 {DateTime.Now:HH:mm}";
                    _lastProblem = null;
                    return true;
                }
                catch (SyncGapException) when (attempt < MaxAligns - 1)
                {
                    // The remote moved under us: lease again and re-align.
                }
            }

            return false; // unreachable: the last attempt either returns or throws
        }
        catch (SyncLeaseException e)
        {
            _leaseToken = null;
            Status = $"另一个 MediaCenter 正在连接（{e.Holder}）";
            LogProblem(Status);
            SaveError(Status);
            return false;
        }
        catch (SyncInsecureException e)
        {
            Status = e.Message;
            LogProblem(Status);
            SaveError(Status);
            return false;
        }
        catch (SyncVersionException e)
        {
            Status = $"后端数据结构版本 {e.Remote} 与本机 {SyncSchema.Version} 不一致，请更新后端";
            LogProblem(Status);
            SaveError(Status);
            return false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Network errors and malformed 409/412 bodies alike: stay offline, keep the changes in ChangeLog.
            Status = $"离线：{e.Message}";
            LogProblem(Status);
            SaveError(e.Message);
            return false;
        }
    }

    /// <summary>Logs a problem once per change of message (the 60 s timer would otherwise repeat it). Never includes the token.</summary>
    void LogProblem(string message)
    {
        if (_lastProblem == message)
            return;
        _lastProblem = message;
        Log.Warning("Sync", message);
    }

    async Task SyncPassAsync(SyncClient client, string centerId, Uri baseUrl, string remoteId, CancellationToken ct)
    {
        var state = ReadState();
        var lease = await client.LeaseAsync(new LeaseRequest(centerId, _leaseToken), ct);
        _leaseToken = lease.Token;
        var token = lease.Token;
        if (lease.SchemaVersion != 0 && lease.SchemaVersion != SyncSchema.Version)
            throw new SyncVersionException(lease.SchemaVersion);

        // Align: decide whether the remote still matches what we believe we pushed.
        // A remote we have never talked to (RemoteId null included) needs every row, not only the ChangeLog.
        var otherRemote = state.RemoteId != remoteId;
        if (lease.AppliedSeq < state.PushedSeq || lease.SchemaVersion != SyncSchema.Version || otherRemote)
        {
            var upTo = _reader.LastSeq(); // changes after this are pushed normally afterwards
            await PushSnapshotAsync(client, token, upTo, ct);
            state = state with { PushedSeq = upTo, PulledSeq = 0, RemoteId = remoteId };
            _configHash = null;
            WriteState(state);
            _reader.Prune(upTo);
        }
        else if (lease.AppliedSeq > state.PushedSeq)
        {
            state = state with { PushedSeq = lease.AppliedSeq };
        }

        if (otherRemote)
            _configHash = null;
        state = state with { RemoteId = remoteId };

        // Publish storage/worker configuration when it differs from what the remote last received.
        if (ConfigSource is { } configSource)
        {
            var config = configSource();
            var hasSecrets = config.Worker != null || config.Storages.Any(s => s.SecretAccessKey != null);
            if (hasSecrets && !MayCarrySecrets(baseUrl))
                throw new SyncInsecureException();
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(config, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))));
            if (hash != _configHash)
            {
                await client.PutConfigAsync(new ConfigRequest(token, config.Storages, [], config.Worker, config.Libraries), ct);
                _configHash = hash;
                if (Images != null)
                    await Images.EnsureAllAsync(ct);
            }
        }

        // Pull whatever only the remote can write, then acknowledge it.
        while (true)
        {
            var remote = await client.GetRemoteChangesAsync(token, state.PulledSeq, ct);
            if (remote.Changes.Count == 0 && remote.LastSeq <= state.PulledSeq)
                break;
            var reports = remote.Changes.Select(JobReport.From).OfType<JobReport>().ToList();
            if (reports.Count > 0)
                JobReports?.Invoke(reports);
            if (_reader.ApplyRemote(remote.Changes, state.PushedSeq) > 0)
            {
                try
                {
                    RemoteApplied?.Invoke();
                }
                catch (Exception e)
                {
                    Log.Warning("Sync", e.Message);
                }
            }

            await client.AckAsync(new AckRequest(token, remote.LastSeq), ct);
            state = state with { PulledSeq = Math.Max(state.PulledSeq, remote.LastSeq) };
            WriteState(state);
            if (remote.Changes.Count == 0)
                break;
        }

        // Push in batches; each success is recorded before the next one.
        while (true)
        {
            var (changes, upTo) = _reader.Read(state.PushedSeq);
            if (upTo <= state.PushedSeq)
                break;
            if (Images != null)
                await Images.EnsureForChangesAsync(changes, ct);
            var response = await client.PushAsync(new PushRequest(token, state.PushedSeq, upTo, changes), ct);
            state = state with { PushedSeq = response.AppliedSeq };
            WriteState(state, success: true);
            _reader.Prune(state.PushedSeq);
        }

        WriteState(state, success: true);
    }

    /// <summary>Storage keys and the Worker secret travel only over https, or to this machine or the local network.</summary>
    static bool MayCarrySecrets(Uri url)
    {
        if (url.Scheme == Uri.UriSchemeHttps || url.IsLoopback)
            return true;
        if (!IPAddress.TryParse(url.DnsSafeHost, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return true;
        var b = ip.GetAddressBytes();
        return b.Length == 4
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
            : ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
    }

    async Task PushSnapshotAsync(SyncClient client, string token, long upTo, CancellationToken ct)
    {
        using var pages = _reader.Snapshot().GetEnumerator();
        var more = pages.MoveNext();
        if (!more)
        {
            // Part 0 clears the remote tables even when there is nothing to send.
            await client.SnapshotAsync(new SnapshotRequest(token, 0, true, upTo, new()), ct);
            return;
        }

        var part = 0;
        while (more)
        {
            var (table, rows) = pages.Current;
            more = pages.MoveNext(); // look ahead so the final page can be flagged
            if (Images != null)
                await Images.EnsureForRowsAsync(table, rows, ct);
            await client.SnapshotAsync(
                new SnapshotRequest(token, part++, !more, upTo, new Dictionary<string, List<System.Text.Json.Nodes.JsonObject>> { [table] = rows }),
                ct);
        }
    }

    sealed record State(string? RemoteId, long PushedSeq, long PulledSeq);

    State ReadState()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT RemoteId, PushedSeq, PulledSeq FROM SyncState WHERE Id = 1";
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new State(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2))
            : new State(null, 0, 0);
    }

    void WriteState(State state, bool success = false)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO SyncState (Id, RemoteId, PushedSeq, PulledSeq) VALUES (1, $remote, $pushed, $pulled) " +
            "ON CONFLICT (Id) DO UPDATE SET RemoteId = excluded.RemoteId, PushedSeq = excluded.PushedSeq, PulledSeq = excluded.PulledSeq" +
            (success ? ", LastSyncAt = $now, LastError = NULL" : "");
        command.Parameters.AddWithValue("$remote", (object?)state.RemoteId ?? DBNull.Value);
        command.Parameters.AddWithValue("$pushed", state.PushedSeq);
        command.Parameters.AddWithValue("$pulled", state.PulledSeq);
        if (success)
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    void SaveError(string message)
    {
        try
        {
            using var connection = _database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE SyncState SET LastError = $error WHERE Id = 1";
            command.Parameters.AddWithValue("$error", message);
            command.ExecuteNonQuery();
        }
        catch (SqliteException e)
        {
            Log.Warning("Sync", e.Message);
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _timer?.Dispose();
        _kick?.Dispose();
        _lifetime.Dispose();
        if (_ownHttp.IsValueCreated)
            _ownHttp.Value.Dispose();
    }
}

/// <summary>The configuration has credentials and the backend address would send them unprotected.</summary>
public sealed class SyncInsecureException() : Exception("后端地址不是 https 或内网地址，未发送存储密钥");

/// <summary>The remote reports a sync-table schema version this build does not speak.</summary>
public sealed class SyncVersionException(int remote) : Exception($"Remote schema {remote}")
{
    public int Remote { get; } = remote;
}
