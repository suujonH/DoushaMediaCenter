using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Dispatch;

public enum DispatchResult
{
    Ok,
    /// <summary>The job is not running on this worker (canceled, reclaimed or someone else's): stop and discard it.</summary>
    Conflict,
    BadRequest,
}

/// <summary>Server side of the dispatch protocol, independent of HTTP. Thread-safe; state lives in resource.db.</summary>
public sealed class DispatchService(TranscodeStore store, WorkerStore workers, Func<DispatchSettings> settings, IDispatchStorage storage,
    PurgeStore? purge = null, Func<string?>? reportUrl = null)
{
    /// <summary>A job claimed longer ago than this and missing from the worker's heartbeat was lost by a restart.</summary>
    private static readonly TimeSpan LostAfter = TimeSpan.FromMinutes(2);

    public static readonly string[] Phases = ["Downloading", "Transcoding", "Merging", "Uploading"];

    private string? _lastUnavailable;

    /// <summary>A job's output was recorded; the argument is the source sha256. Raised on the request thread.</summary>
    public event Action<string>? Completed;

    /// <summary>Registers a worker; null if the join secret is wrong.</summary>
    public RegisterResponse? Register(RegisterRequest request)
    {
        var secret = settings().JoinSecret;
        if (string.IsNullOrEmpty(secret) || request.JoinSecret == null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.JoinSecret), Encoding.UTF8.GetBytes(secret)))
            return null;
        var id = Guid.CreateVersion7().ToString();
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var name = string.IsNullOrWhiteSpace(request.Name) ? "Worker" : request.Name.Trim();
        workers.AddWorker(id, name, HashToken(token), Json(request.Host));
        Log.Info("Dispatch", $"Worker registered: {name} ({id})");
        return new RegisterResponse(id, token);
    }

    /// <summary>The worker owning this bearer token, or null.</summary>
    public WorkerRecord? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;
        var worker = workers.FindWorkerByToken(HashToken(token));
        if (worker != null)
            workers.TouchWorker(worker.Id);
        return worker;
    }

    public HeartbeatResponse Heartbeat(WorkerRecord worker, HeartbeatRequest request)
    {
        var running = request.Running ?? [];
        workers.Heartbeat(worker.Id, request.Slots, Json(request.Host), request.Version);
        store.TouchJobs(worker.Id, running);
        var lostJobs = store.FailLost(DateTimeOffset.MinValue, worker.Id, running.ToHashSet(), DateTimeOffset.UtcNow - LostAfter);
        PurgePartial(lostJobs);
        if (lostJobs.Count > 0)
            Log.Warning("Dispatch", $"{worker.Name} no longer runs {lostJobs.Count} claimed job(s); marked failed (not retried)");
        var s = settings();
        return new HeartbeatResponse(new WorkerSettings(s.MaxSlots, s.CpuLimit, reportUrl?.Invoke()));
    }

    /// <summary>The next queued job, now running on this worker; null if there is none (or storage is not set up).</summary>
    public DispatchJob? Claim(WorkerRecord worker, ClaimRequest request)
    {
        if (request.FreeSlots <= 0)
            return null;
        if (storage.Unavailable is { } reason)
        {
            if (reason != _lastUnavailable)
                Log.Warning("Dispatch", $"Not handing out jobs: {reason}");
            _lastUnavailable = reason;
            return null;
        }
        _lastUnavailable = null;
        var job = store.TryClaim(worker.Id, storage.BlockedReason);
        if (job == null)
            return null;
        try
        {
            var url = storage.PresignSource(job, TimeSpan.FromHours(Math.Max(1, settings().SourceUrlHours)));
            var (output, storageId) = storage.OutputFor(job);
            store.SetOutputStorage(job.Id, storageId);
            using var plan = JsonDocument.Parse(job.Plan);
            Log.Info("Dispatch", $"{worker.Name} claimed {job.FileName}");
            return new DispatchJob(job.Id, job.Sha256, job.SourceSize, new JobSource(url, job.FileName), output,
                plan.RootElement.Clone());
        }
        catch (Exception e)
        {
            // Hand it back rather than leave it running nowhere (the job itself did not fail).
            store.Unclaim(job.Id, "无法分发：" + e.Message);
            Log.Error("Dispatch", $"Could not hand out {job.FileName}: {e.Message}");
            return null;
        }
    }

    public DispatchResult Progress(WorkerRecord worker, string jobId, ProgressRequest request)
    {
        if (request.Phase == null || !Phases.Contains(request.Phase))
            return DispatchResult.BadRequest;
        return store.ReportProgress(jobId, worker.Id, request.Phase, Math.Clamp(request.Percent, 0, 100), request.Speed)
            ? DispatchResult.Ok
            : DispatchResult.Conflict;
    }

    public DispatchResult Complete(WorkerRecord worker, string jobId, CompleteRequest request)
    {
        if (request.Manifest.ValueKind != JsonValueKind.Object)
            return DispatchResult.BadRequest;
        var job = store.Get(jobId);
        if (job == null || job.WorkerId != worker.Id || job.State != JobState.Running)
            return DispatchResult.Conflict;
        if (request.Manifest.TryGetProperty("sourceSha256", out var sha) && sha.ValueKind == JsonValueKind.String &&
            !string.Equals(sha.GetString(), job.Sha256, StringComparison.OrdinalIgnoreCase))
            return DispatchResult.BadRequest;
        // Process runs while the output is recorded (thumbnails are not made here; see ARCHITECTURE).
        store.BeginProcessing(jobId, worker.Id);
        if (!store.Complete(jobId, worker.Id, request.Manifest.GetRawText()))
            return DispatchResult.Conflict;
        Log.Info("Dispatch", $"{worker.Name} completed {job.FileName}");
        _ = storage.DeleteSourceAsync(job);
        Completed?.Invoke(job.Sha256);
        return DispatchResult.Ok;
    }

    public DispatchResult Fail(WorkerRecord worker, string jobId, FailRequest request)
    {
        var job = store.Get(jobId);
        var error = string.IsNullOrWhiteSpace(request.Error) ? "Worker 报告失败" : request.Error.Trim();
        if (job == null)
            return DispatchResult.Conflict;
        if (!store.Fail(jobId, worker.Id, error, request.Log))
        {
            // Reclaimed as lost meanwhile: still refused, but keep the worker's real error and log.
            if (job.State == JobState.Failed && job.Error?.StartsWith("Worker 失联") == true &&
                store.ReplaceLostError(jobId, worker.Id, job.Attempts, error, request.Log))
                Log.Warning("Dispatch", $"{worker.Name} failed {job.FileName} after it was reclaimed: {error}");
            return DispatchResult.Conflict;
        }
        Log.Warning("Dispatch", $"{worker.Name} failed {job.FileName}: {error}");
        PurgePartial([job]);
        _ = storage.DeleteSourceAsync(job);
        return DispatchResult.Ok;
    }

    /// <summary>Applies results a worker posted to the backend while this app was unreachable; stale or duplicate reports are ignored.</summary>
    public void ApplyReports(IReadOnlyList<Sync.JobReport> reports)
    {
        foreach (var r in reports)
        {
            try
            {
                ApplyReport(r);
            }
            catch (Exception e)
            {
                Log.Warning("Dispatch", $"Remote report for {r.JobId} failed: {e.Message}");
            }
        }
    }

    private void ApplyReport(Sync.JobReport r)
    {
        var job = store.Get(r.JobId);
        if (job == null)
        {
            Log.Info("Dispatch", $"Ignored remote report for unknown job {r.JobId}");
            return;
        }
        var expected = StorageKeys.OutputPrefix(job.Id, job.Attempts);
        if (r.Prefix != expected || job.WorkerId != r.WorkerId)
        {
            Log.Info("Dispatch", $"Ignored stale remote report for {job.FileName}");
            return;
        }
        if (r.Kind == "complete")
        {
            if (r.Manifest == null)
                return;
            if (r.Manifest.TryGetPropertyValue("sourceSha256", out var sha) && sha is System.Text.Json.Nodes.JsonValue v &&
                v.TryGetValue<string>(out var s) && !string.Equals(s, job.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("Dispatch", $"Remote report for {job.FileName} has a different source sha256; ignored");
                return;
            }
            var ok = job.State == JobState.Running ||
                     (job.State == JobState.Failed && job.Error?.StartsWith("Worker 失联") == true && job.OutputStorageId != null &&
                      purge?.CancelPartial(job.OutputStorageId, expected) == true && store.ReviveLost(job.Id, r.WorkerId, job.Attempts));
            if (!ok)
            {
                Log.Info("Dispatch", $"Ignored remote completion for {job.FileName} (state {job.State})");
                return;
            }
            store.BeginProcessing(job.Id, r.WorkerId);
            if (store.Complete(job.Id, r.WorkerId, r.Manifest.ToJsonString()))
            {
                Log.Info("Dispatch", $"Completed {job.FileName} from a report relayed by the backend");
                _ = storage.DeleteSourceAsync(job);
                Completed?.Invoke(job.Sha256);
            }
        }
        else if (r.Kind == "fail")
        {
            var error = string.IsNullOrWhiteSpace(r.Error) ? "Worker 报告失败" : r.Error.Trim();
            if (job.State == JobState.Running && store.Fail(job.Id, r.WorkerId, error, r.Log))
            {
                Log.Warning("Dispatch", $"Failed {job.FileName} from a report relayed by the backend: {r.Error}");
                PurgePartial([job]);
                _ = storage.DeleteSourceAsync(job);
            }
            else if (job.State == JobState.Failed && job.Error?.StartsWith("Worker 失联") == true &&
                     store.ReplaceLostError(job.Id, r.WorkerId, job.Attempts, error, r.Log))
            {
                Log.Warning("Dispatch", $"Recorded the real failure of {job.FileName} (reclaimed as lost) from a relayed report: {error}");
            }
        }
    }

    /// <summary>
    /// Fails (does not requeue) the running jobs nobody reported on within the reclaim time. Workers cannot report
    /// while this server is down, so nothing is reclaimed until it has been listening (since
    /// <paramref name="listeningSince"/>) for the whole reclaim time; a worker still transcoding through an outage keeps its job.
    /// </summary>
    public int ReclaimStale(DateTimeOffset? listeningSince = null)
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(Math.Max(1, settings().ReclaimMinutes));
        if (listeningSince > cutoff)
            return 0;
        var lostJobs = store.FailLost(cutoff);
        PurgePartial(lostJobs);
        var count = lostJobs.Count;
        if (count > 0)
            Log.Warning("Dispatch", $"{count} job(s) without reports marked failed (Worker 失联)");
        return count;
    }

    /// <summary>Schedules deletion of the half-written output of failed attempts (delayed so a still-running worker stops first).</summary>
    private void PurgePartial(IReadOnlyList<TranscodeJobRecord> jobs)
    {
        foreach (var job in jobs)
            if (job.OutputStorageId != null)
                purge?.Add(job.OutputStorageId, StorageKeys.OutputPrefix(job.Id, job.Attempts), true, "partial",
                    DateTimeOffset.UtcNow.AddMinutes(10));
    }

    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string? Json(JsonElement? element) =>
        element is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } e ? e.GetRawText() : null;
}
