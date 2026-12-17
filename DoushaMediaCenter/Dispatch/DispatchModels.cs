using System.Text.Json;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Dispatch;

// Request and response bodies of /api/dispatch/v1 (ARCHITECTURE §4); camelCase JSON.

public sealed record RegisterRequest(string? JoinSecret, string? Name, JsonElement? Host);

public sealed record RegisterResponse(string WorkerId, string Token);

public sealed record HeartbeatRequest(int Slots, IReadOnlyList<string>? Running, JsonElement? Host, string? Version);

public sealed record WorkerSettings(int MaxSlots, int CpuLimit, string? ReportUrl = null);

public sealed record HeartbeatResponse(WorkerSettings Settings);

public sealed record ClaimRequest(int FreeSlots);

public sealed record JobSource(string Url, string FileName);

/// <param name="ForcePathStyle">Not in §4: tells the worker to use path-style bucket URLs (self-hosted S3).</param>
public sealed record JobOutput(
    string? Endpoint, string Region, string Bucket, string AccessKeyId, string SecretAccessKey, string? SessionToken,
    string Prefix, bool ForcePathStyle);

public sealed record DispatchJob(string Id, string SourceSha256, long SourceSize, JobSource Source, JobOutput Output, JsonElement Plan);

public sealed record ProgressRequest(string? Phase, double Percent, double? Speed);

public sealed record CompleteRequest(JsonElement Manifest);

public sealed record FailRequest(string? Error, string? Log);

/// <summary>Where sources are fetched from and outputs go; S3 in the app, a fake in tests.</summary>
public interface IDispatchStorage
{
    /// <summary>Null if jobs can be handed out; otherwise why not (e.g. a bucket is not set up).</summary>
    string? Unavailable { get; }

    /// <summary>Why this one job cannot be handed out yet ("" = it only waits), or null.</summary>
    string? BlockedReason(TranscodeJobRecord job) => null;

    string PresignSource(TranscodeJobRecord job, TimeSpan lifetime);

    /// <summary>The output location for the job and the id of the storage it lives in.</summary>
    (JobOutput Output, string StorageId) OutputFor(TranscodeJobRecord job);

    /// <summary>Removes the staged source/&lt;sha256&gt; of the job, if there is one; must not throw.</summary>
    Task DeleteSourceAsync(TranscodeJobRecord job);
}
