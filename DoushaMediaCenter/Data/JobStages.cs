namespace DoushaMediaCenter.Data;

/// <summary>The steps a transcode job goes through, in display order (icons on the job row).</summary>
public enum JobStage
{
    /// <summary>归档: copy to the NAS archive. Starts by itself once the file is added.</summary>
    Archive,
    /// <summary>已确认: the transcode settings (and any edits) are final; instant, no progress.</summary>
    Confirm,
    /// <summary>分发桶: the source is in the S3 distribution bucket.</summary>
    Bucket,
    /// <summary>转码: a worker downloads and transcodes (Downloading / Transcoding / Merging). Queued is not started yet.</summary>
    Transcode,
    /// <summary>资源处理: the worker uploads the HLS output, then MediaCenter records it (manifest, thumbnails, DB).</summary>
    Process,
}

public enum StageState { NotStarted, Running, Paused, Done, Failed }

/// <summary>
/// One stage of a job. Progress is 0–100. Speed is bytes per second, except while a worker is transcoding
/// (<see cref="SpeedIsMultiplier"/>), when it is the realtime multiplier (2.5 = 2.5×). Total is the stage's size in
/// bytes when it moves bytes. Failed stages are never retried automatically.
/// </summary>
public sealed record StageRecord(
    JobStage Stage, StageState State, double? Progress = null, double? Speed = null, bool SpeedIsMultiplier = false,
    long? Total = null, string? Phase = null, string? Error = null);
