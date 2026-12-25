using System.Text.Json;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

public enum JobState
{
    /// <summary>In the list, not eligible for workers: waiting for 确认编码, or held by pausing Transcode / Process.</summary>
    Pending,
    /// <summary>
    /// Confirmed (确认编码) but not yet queued: waiting for the source to reach the distribution bucket. Archive and
    /// Bucket work before confirmation does not change the state (the job stays Pending, so it can still be confirmed).
    /// </summary>
    Archiving,
    /// <summary>Waiting for a worker.</summary>
    Queued,
    Running,
    Completed,
    Failed,
    Canceled,
}

public sealed record TranscodeJobRecord(
    string Id, string Sha256, string FileName, string? SourcePath, string Preset, string Plan, JobState State,
    string? Phase, double? Progress, double? Speed, string? WorkerId, int Attempts, string? Error, string? ErrorLog,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? ClaimedAt, DateTimeOffset? LastReportAt,
    DateTimeOffset? FinishedAt, long SourceSize)
{
    public bool IsFinished => State is JobState.Completed or JobState.Failed or JobState.Canceled;

    /// <summary>Every <see cref="JobStage"/> in order, one record each.</summary>
    public IReadOnlyList<StageRecord> Stages { get; init; } =
        Enum.GetValues<JobStage>().Select(s => new StageRecord(s, StageState.NotStarted)).ToList();

    /// <summary>Length of the source video in seconds, if known.</summary>
    public double? Duration { get; init; }

    /// <summary>Frames per second of the source video (the average if it varies), if known.</summary>
    public double? FrameRate { get; init; }

    /// <summary>Storage holding source/&lt;sha&gt; for the worker; null when the worker reads the archive object directly.</summary>
    public string? SourceStorageId { get; init; }

    /// <summary>Storage the worker writes its output to, set at claim time.</summary>
    public string? OutputStorageId { get; init; }

    public StageRecord Stage(JobStage stage) => Stages.First(s => s.Stage == stage);
}

public sealed record TranscodeOutputRecord(string Sha256, string JobId, string Manifest, DateTimeOffset CompletedAt, string FileName,
    string Prefix = "", string? StorageId = null);

/// <summary>VMAF of one video rendition of an output; min and max are of 1-second averages.</summary>
public sealed record OutputVmaf(string VideoId, double Min, double Mean, double Max)
{
    /// <summary>"VMAF 95.2", or with several renditions "VMAF 1080p 95.2 · 720p 93.1" (codec added when two share a height).</summary>
    public static string Describe(IReadOnlyList<OutputVmaf> list)
    {
        string Name(OutputVmaf v)
        {
            var parts = v.VideoId.Split('-');
            var height = int.TryParse(parts[0], out _) ? parts[0] + "p" : parts[0];
            return parts.Length > 1 && list.Count(o => o.VideoId.Split('-')[0] == parts[0]) > 1 ? $"{height} {parts[1].ToUpperInvariant()}" : height;
        }
        return "VMAF " + (list.Count == 1 ? $"{list[0].Mean:0.0}" : string.Join(" · ", list.Select(v => $"{Name(v)} {v.Mean:0.0}")));
    }
}

/// <summary>
/// Rows of TranscodeJob and TranscodeOutput. Called from the UI, tasks and the dispatch server's request
/// threads; every write raises <see cref="Changed"/> (on the writing thread).
/// </summary>
public sealed partial class TranscodeStore(ResourceDatabase database)
{
    private const string JobColumns =
        "j.Id, j.Sha256, j.FileName, j.SourcePath, j.Preset, j.Plan, j.State, j.Phase, j.Progress, j.Speed, j.WorkerId, " +
        "j.Attempts, j.Error, j.ErrorLog, j.CreatedAt, j.UpdatedAt, j.ClaimedAt, j.LastReportAt, j.FinishedAt, f.Size, m.Duration, " +
        "j.SourceStorageId, j.OutputStorageId, CAST(m.FrameRateNum AS REAL) / m.FrameRateDen";

    private const string JobFrom = "FROM TranscodeJob j JOIN File f ON f.Sha256 = j.Sha256 LEFT JOIN MediaInfo m ON m.Sha256 = j.Sha256";

    // Claims must not hand one job to two workers.
    private readonly Lock _claimGate = new();

    /// <summary>Any change, progress reports included (lists and panels refresh on this).</summary>
    public event Action? Changed;

    /// <summary>
    /// Changes other than progress reports. Auto-publish listens to this: a running job reports every few seconds, and
    /// kicking the debounced publish on each report would postpone it until every worker is idle.
    /// </summary>
    public event Action? ContentChanged;

    /// <summary>Pass as a value to <see cref="Execute"/> to mark the write as a progress report (no <see cref="ContentChanged"/>).</summary>
    private const string ProgressOnly = "$onlyProgress";

    private void Notify(bool progressOnly)
    {
        Changed?.Invoke();
        if (!progressOnly)
            ContentChanged?.Invoke();
    }

    /// <summary>Raises <see cref="Changed"/> (panels refresh) for rows written behind the store's back (remote sync apply).</summary>
    public void NotifyExternalChange() => Notify(progressOnly: true);

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Add(string id, string sha256, string fileName, string? sourcePath, string preset, string plan, JobState state)
    {
        var now = Now();
        Transact(c =>
        {
            Run(c, "INSERT INTO TranscodeJob (Id, Sha256, FileName, SourcePath, Preset, Plan, State, CreatedAt, UpdatedAt) " +
                   "VALUES ($id, $sha, $name, $path, $preset, $plan, $state, $now, $now)",
                ("$id", id), ("$sha", sha256), ("$name", fileName), ("$path", sourcePath), ("$preset", preset), ("$plan", plan),
                ("$state", state.ToString()), ("$now", now));
            EnsureStages(c, id);
            return 1;
        });
    }

    public IReadOnlyList<TranscodeJobRecord> List() => QueryJobs("ORDER BY j.CreatedAt DESC");

    public TranscodeJobRecord? Get(string id) => QueryJobs("WHERE j.Id = $id", ("$id", id)).FirstOrDefault();

    /// <summary>A job of this file that has not finished, if any.</summary>
    public TranscodeJobRecord? FindActive(string sha256) =>
        QueryJobs("WHERE j.Sha256 = $sha AND j.State NOT IN ('Completed', 'Failed', 'Canceled') LIMIT 1", ("$sha", sha256)).FirstOrDefault();

    /// <summary>
    /// Sets the state, clearing worker progress; an error (or null) replaces the previous one. Canceled also puts
    /// running, paused and confirmed stages back to not started (finished stages keep their result).
    /// </summary>
    public void SetState(string id, JobState state, string? error = null, string? errorLog = null)
    {
        var finished = state is JobState.Completed or JobState.Failed or JobState.Canceled;
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET State = $state, Error = $error, ErrorLog = $log, UpdatedAt = $now, " +
                           "FinishedAt = $finished, Phase = CASE WHEN $keep THEN Phase ELSE NULL END, Speed = NULL, " +
                           "Progress = CASE WHEN $keep THEN Progress ELSE NULL END, " +
                           "WorkerId = CASE WHEN $keep THEN WorkerId ELSE NULL END WHERE Id = $id",
                ("$state", state.ToString()), ("$error", error), ("$log", errorLog), ("$now", Now()),
                ("$finished", finished ? Now() : null), ("$keep", finished ? 1 : 0), ("$id", id));
            if (n > 0 && state == JobState.Canceled)
            {
                Run(c, "UPDATE JobStage SET State = 'NotStarted', Progress = NULL, Speed = NULL, SpeedIsMultiplier = 0, Total = NULL, " +
                       "Phase = NULL, Error = NULL, UpdatedAt = $now WHERE JobId = $id AND (State IN ('Running', 'Paused') OR Stage = 'Confirm')",
                    ("$now", Now()), ("$id", id));
            }
            return n;
        });
    }

    /// <summary>Sets where the original is and the name shown for the job.</summary>
    public void SetSource(string id, string path, string fileName) =>
        Execute("UPDATE TranscodeJob SET SourcePath = $path, FileName = $name, UpdatedAt = $now WHERE Id = $id",
            ("$path", path), ("$name", fileName), ("$now", Now()), ("$id", id));

    /// <summary>Replaces the plan of a job that has not been handed to a worker.</summary>
    public void SetPlan(string id, string preset, string plan) =>
        Execute("UPDATE TranscodeJob SET Preset = $preset, Plan = $plan, UpdatedAt = $now WHERE Id = $id AND State IN ('Pending', 'Failed', 'Canceled')",
            ("$preset", preset), ("$plan", plan), ("$now", Now()), ("$id", id));

    /// <summary>
    /// Makes a completed job wait for 开始 again with a new plan. Its output stays the file's current one until the next is
    /// recorded: the output storage is forgotten, or canceling would purge that output as a partial upload.
    /// </summary>
    public bool Reopen(string id, string preset, string plan) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET State = 'Pending', Preset = $preset, Plan = $plan, Phase = NULL, Progress = NULL, Speed = NULL, " +
                           "WorkerId = NULL, Error = NULL, ErrorLog = NULL, FinishedAt = NULL, SourceStorageId = NULL, OutputStorageId = NULL, " +
                           "UpdatedAt = $now WHERE Id = $id AND State = 'Completed'",
                ("$preset", preset), ("$plan", plan), ("$now", Now()), ("$id", id));
            if (n > 0)
            {
                foreach (var stage in new[] { JobStage.Confirm, JobStage.Bucket, JobStage.Transcode, JobStage.Process })
                    Upsert(c, id, new StageRecord(stage, StageState.NotStarted));
            }
            return n;
        }) > 0;

    /// <summary>Replaces the plan (not the preset) only while the job is unconfirmed and not handed to a worker.</summary>
    public bool SetUnconfirmedPlan(string id, string plan) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            return Run(c, "UPDATE TranscodeJob SET Plan = $plan, UpdatedAt = $now WHERE Id = $id AND State IN ('Pending', 'Failed', 'Canceled') " +
                          "AND NOT EXISTS (SELECT 1 FROM JobStage WHERE JobId = $id AND Stage = 'Confirm' AND State = 'Done')",
                ("$plan", plan), ("$now", Now()), ("$id", id));
        }) > 0;

    public void Delete(string id) => Execute("DELETE FROM TranscodeJob WHERE Id = $id", ("$id", id));

    /// <summary>
    /// Hands the oldest queued job to <paramref name="workerId"/>; null if none is queued. Jobs for which
    /// <paramref name="blocked"/> gives a reason stay queued, with the reason as their error ("" = they only wait, nothing is
    /// wrong), and do not hold up later ones.
    /// </summary>
    public TranscodeJobRecord? TryClaim(string workerId, Func<TranscodeJobRecord, string?>? blocked = null)
    {
        lock (_claimGate)
        {
            TranscodeJobRecord? job = null;
            foreach (var queued in QueryJobs("WHERE j.State = 'Queued' ORDER BY j.CreatedAt" + (blocked == null ? " LIMIT 1" : "")))
            {
                if (blocked?.Invoke(queued) is { } reason)
                {
                    var error = reason.Length == 0 ? null : reason;
                    if (queued.Error != error)
                        Execute("UPDATE TranscodeJob SET Error = $error WHERE Id = $id AND State = 'Queued'", ("$error", error), ("$id", queued.Id));
                    continue;
                }
                job = queued;
                break;
            }
            if (job == null)
                return null;
            var now = Now();
            var claimed = Transact(c =>
            {
                EnsureStages(c, job.Id);
                var n = Run(c, "UPDATE TranscodeJob SET State = 'Running', WorkerId = $worker, ClaimedAt = $now, LastReportAt = $now, " +
                               "UpdatedAt = $now, Attempts = Attempts + 1, Phase = NULL, Progress = 0, Speed = NULL, Error = NULL, ErrorLog = NULL " +
                               "WHERE Id = $id AND State = 'Queued'",
                    ("$worker", workerId), ("$now", now), ("$id", job.Id));
                if (n > 0)
                {
                    Upsert(c, job.Id, new StageRecord(JobStage.Transcode, StageState.Running, 0));
                    Upsert(c, job.Id, new StageRecord(JobStage.Process, StageState.NotStarted));
                }
                return n;
            });
            return claimed > 0 ? Get(job.Id) : null;
        }
    }

    /// <summary>
    /// False if the job is not running on this worker (canceled, paused, reclaimed, or someone else's). The phase decides
    /// the stage: Uploading is Process (Transcode is then done); the others are Transcode.
    /// </summary>
    public bool ReportProgress(string id, string workerId, string phase, double percent, double? speed) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET Phase = $phase, Progress = $percent, Speed = $speed, LastReportAt = $now, UpdatedAt = $now " +
                           "WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
                ("$phase", phase), ("$percent", percent), ("$speed", speed), ("$now", Now()), ("$id", id), ("$worker", workerId));
            if (n == 0)
                return 0;
            if (phase == "Uploading")
            {
                Upsert(c, id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
                Upsert(c, id, new StageRecord(JobStage.Process, StageState.Running, percent, speed, Phase: phase));
            }
            else
            {
                Upsert(c, id, new StageRecord(JobStage.Transcode, StageState.Running, percent, speed, phase == "Transcoding", Phase: phase));
                Upsert(c, id, new StageRecord(JobStage.Process, StageState.NotStarted));
            }
            return n;
        }, progressOnly: true) > 0;

    /// <summary>MediaCenter starts recording the finished output (Process stays Running until <see cref="Complete"/>).</summary>
    public void BeginProcessing(string id, string workerId) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var running = Run(c, "UPDATE TranscodeJob SET UpdatedAt = $now WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
                ("$now", Now()), ("$id", id), ("$worker", workerId));
            if (running == 0)
                return 0;
            Upsert(c, id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
            Upsert(c, id, new StageRecord(JobStage.Process, StageState.Running, 100, Phase: "Processing"));
            return 1;
        }, progressOnly: true);

    /// <summary>Marks the job completed and stores its manifest as the file's output (replacing an older one).</summary>
    public bool Complete(string id, string workerId, string manifest)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        EnsureStages(connection, id);
        var updated = Run(connection,
            "UPDATE TranscodeJob SET State = 'Completed', Progress = 100, Phase = NULL, Speed = NULL, Error = NULL, " +
            "FinishedAt = $now, UpdatedAt = $now, LastReportAt = $now WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
            ("$now", now), ("$id", id), ("$worker", workerId));
        if (updated == 0)
            return false;
        string sha, fileName, outputId, prefix;
        string? outputStorage;
        using (var command = Command(connection, "SELECT Sha256, Attempts, OutputStorageId, FileName FROM TranscodeJob WHERE Id = $id", ("$id", id)))
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            sha = reader.GetString(0);
            outputId = $"{id}-{reader.GetInt32(1)}";
            outputStorage = Text(reader, 2);
            fileName = reader.GetString(3);
            prefix = StorageKeys.OutputPrefix(id, reader.GetInt32(1));
        }
        ReplaceOutput(connection, sha, outputId, id, outputStorage, prefix, manifest, fileName, now, releaseHeldPurges: true);
        Upsert(connection, id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
        Upsert(connection, id, new StageRecord(JobStage.Process, StageState.Done, 100));
        transaction.Commit();
        Notify(progressOnly: false);
        return true;
    }

    /// <summary>
    /// Inserts an output and makes it the file's current one, retiring the previous output. Runs inside the caller's
    /// transaction (a completed job, or an output adopted from a local encode).
    /// <paramref name="releaseHeldPurges"/>: only a Worker output frees the rows held for the sha's next output (an adopted
    /// interim package must not).
    /// </summary>
    internal static void ReplaceOutput(SqliteConnection connection, string sha, string outputId, string jobId, string? storageId,
        string prefix, string manifest, string fileName, long now, bool releaseHeldPurges)
    {
        // Every attempt writes its own prefix, so the new output never overwrites the one being watched. The old one is
        // retired (still served until File.OutputId moves) and its objects are purged after a grace period.
        string? oldId = null, oldStorage = null, oldPrefix = null;
        using (var command = Command(connection,
                   "SELECT o.Id, o.StorageId, o.Prefix FROM File f JOIN TranscodeOutput o ON o.Id = f.OutputId WHERE f.Sha256 = $sha", ("$sha", sha)))
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                oldId = reader.GetString(0);
                oldStorage = Text(reader, 1);
                oldPrefix = reader.GetString(2);
            }
        }
        Run(connection, "DELETE FROM TranscodeOutput WHERE Id = $out", ("$out", outputId));
        Run(connection,
            "INSERT INTO TranscodeOutput (Id, Sha256, JobId, StorageId, Prefix, Manifest, CompletedAt) " +
            "VALUES ($out, $sha, $job, $storage, $prefix, $manifest, $now)",
            ("$out", outputId), ("$sha", sha), ("$job", jobId), ("$storage", storageId), ("$prefix", prefix),
            ("$manifest", manifest), ("$now", now));
        if (oldId != null && oldId != outputId)
        {
            Run(connection, "UPDATE TranscodeOutput SET Retired = 1 WHERE Id = $old", ("$old", oldId));
            if (oldStorage != null && !string.IsNullOrEmpty(oldPrefix))
                PurgeStore.Insert(connection, oldStorage, oldPrefix, true, "retired", now + (long)TimeSpan.FromHours(1).TotalMilliseconds);
        }
        Run(connection, "UPDATE File SET OutputId = $out WHERE Sha256 = $sha", ("$out", outputId), ("$sha", sha));
        if (releaseHeldPurges)
            PurgeStore.ReleaseAfterOutput(connection, sha, now);
        AdoptUnsorted(connection, sha, fileName, now);
    }

    /// <summary>Rows written in another store's transaction (e.g. an adopted output) need this to reach the listeners.</summary>
    public void NotifyContentChanged() => Notify(progressOnly: false);

    /// <summary>The file's current output id and completion time, or null when it has none.</summary>
    public (string Id, DateTimeOffset CompletedAt)? CurrentOutput(string sha256)
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT o.Id, o.CompletedAt FROM File f JOIN TranscodeOutput o ON o.Id = f.OutputId WHERE f.Sha256 = $sha", ("$sha", sha256));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1))) : null;
    }

    /// <summary>Current outputs by job id, each with its VMAF rows (empty: not measured). Local only, never synced.</summary>
    public IReadOnlyDictionary<string, (string OutputId, IReadOnlyList<OutputVmaf> Vmaf)> ListVmaf()
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT o.JobId, o.Id, v.VideoId, v.Min, v.Mean, v.Max FROM File f JOIN TranscodeOutput o ON o.Id = f.OutputId " +
            "LEFT JOIN OutputVmaf v ON v.OutputId = o.Id ORDER BY o.JobId, CAST(v.VideoId AS INTEGER) DESC, v.VideoId");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, (string, IReadOnlyList<OutputVmaf>)>();
        while (reader.Read())
        {
            var job = reader.GetString(0);
            if (!result.TryGetValue(job, out var entry))
                result[job] = entry = (reader.GetString(1), new List<OutputVmaf>());
            if (!reader.IsDBNull(2))
                ((List<OutputVmaf>)entry.Item2).Add(new OutputVmaf(reader.GetString(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5)));
        }
        return result;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<StreamTag>> _tags = [];

    /// <summary>
    /// Every file's current output and what it offers, by file hash; without an output the local encode that is set for it
    /// (OutputId null). Outputs never change, so each is read once.
    /// </summary>
    public IReadOnlyDictionary<string, (string? OutputId, IReadOnlyList<StreamTag> Tags)> ListStreams()
    {
        var outputs = new List<(string Sha, string Output, bool Gpu, double? Crf)>();
        using var connection = database.Open();
        // Workers encode on the CPU; a local encode knows what made it.
        using (var command = Command(connection,
                   "SELECT f.Sha256, f.OutputId, f.OutputId LIKE 'adopt-%' AND coalesce(a.Encoder, 'Gpu') = 'Gpu', a.Crf " +
                   "FROM File f LEFT JOIN AdoptedEncode a ON a.OutputId = f.OutputId WHERE f.OutputId IS NOT NULL"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                outputs.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.IsDBNull(3) ? null : reader.GetDouble(3)));
        }
        var result = new Dictionary<string, (string?, IReadOnlyList<StreamTag>)>();
        foreach (var (sha, output, gpu, crf) in outputs)
        {
            if (!_tags.TryGetValue(output, out var tags))
            {
                using var command = Command(connection, "SELECT o.Manifest, j.Plan FROM TranscodeOutput o " +
                                                        "LEFT JOIN TranscodeJob j ON j.Id = o.JobId AND j.State = 'Completed' WHERE o.Id = $id", ("$id", output));
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    continue;
                // A local encode knows its CRF; a worker used the plan's (a reopened job has the plan of the next one).
                var plan = crf == null && !reader.IsDBNull(1) ? PlanCrf.Read(reader.GetString(1)) : null;
                _tags[output] = tags = StreamTag.Read(reader.GetString(0), gpu,
                    id => crf ?? plan?.Video.FirstOrDefault(v => v.Id == id)?.Crf);
            }
            result[sha] = (output, tags);
        }
        using (var command = Command(connection,
                   "SELECT a.Sha256, a.Rung, a.Crf, a.Encoder FROM AdoptedEncode a JOIN File f ON f.Sha256 = a.Sha256 " +
                   "WHERE f.OutputId IS NULL AND a.State IN ('Packaging', 'Ready', 'Uploading')"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (ReadRung(reader.GetString(1)) is { } rung)
                    result[reader.GetString(0)] = (null, StreamTag.Of(
                        [(rung.Id, rung.Codec, rung.Height, reader.GetString(3) == nameof(ProbeEncoder.Gpu), reader.GetDouble(2))], local: true));
            }
        }
        return result;

        static VideoRung? ReadRung(string json)
        {
            try { return JsonSerializer.Deserialize<VideoRung>(json, ProtocolJson.Options); }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>Replaces the VMAF of an output; false when the output no longer exists.</summary>
    public bool SaveVmaf(string outputId, IReadOnlyList<OutputVmaf> values)
    {
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            using (var check = Command(connection, "SELECT 1 FROM TranscodeOutput WHERE Id = $out", ("$out", outputId)))
            {
                if (check.ExecuteScalar() == null)
                    return false;
            }
            Run(connection, "DELETE FROM OutputVmaf WHERE OutputId = $out", ("$out", outputId));
            foreach (var v in values)
                Run(connection, "INSERT INTO OutputVmaf (OutputId, VideoId, Min, Mean, Max, CreatedAt) VALUES ($out, $id, $min, $mean, $max, $now)",
                    ("$out", outputId), ("$id", v.VideoId), ("$min", v.Min), ("$mean", v.Mean), ("$max", v.Max), ("$now", Now()));
            transaction.Commit();
        }
        Notify(progressOnly: true);
        return true;
    }

    /// <summary>A file with no library item (replaced or orphaned) gets a video in 未分类 so it stays reachable.</summary>
    internal static void AdoptUnsorted(SqliteConnection connection, string sha, string fileName, long now)
    {
        using (var exists = Command(connection, "SELECT 1 FROM ItemFile WHERE Sha256 = $sha", ("$sha", sha)))
        {
            if (exists.ExecuteScalar() != null)
                return;
        }
        string? title;
        using (var command = Command(connection,
                   "SELECT Value FROM MediaEdit WHERE Sha256 = $sha AND Stream = 'file' AND TrackIndex = 0 AND Field = 'title'", ("$sha", sha)))
            title = command.ExecuteScalar() as string;
        var name = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(fileName) : title;
        if (string.IsNullOrWhiteSpace(name))
            name = fileName;
        var itemId = Guid.NewGuid().ToString();
        Run(connection,
            "INSERT INTO Item (Id, LibraryId, ParentId, Kind, Name, SortOrder, DateCreated, DateModified) " +
            "VALUES ($id, $library, NULL, 'Video', $name, " +
            "(SELECT coalesce(max(SortOrder) + 1, 0) FROM Item WHERE LibraryId = $library AND ParentId IS NULL), $now, $now)",
            ("$id", itemId), ("$library", LibraryStore.UnsortedId), ("$name", name), ("$now", now));
        Run(connection, "INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ($id, $role, $sha)",
            ("$id", itemId), ("$role", LibraryStore.SourceRole), ("$sha", sha));
    }

    /// <summary>
    /// The worker reports a failure: the job fails, the active stage is Failed and nothing is queued again (a retry is the
    /// user's call). The source is deleted from the bucket by the caller, so Bucket goes back to not started.
    /// </summary>
    public bool Fail(string id, string workerId, string error, string? log) =>
        Transact(c => FailRunning(c, id, workerId, error, log, sourceDeleted: true)) > 0;

    /// <summary>A heartbeat keeps the jobs the worker says it runs alive.</summary>
    public void TouchJobs(string workerId, IEnumerable<string> running)
    {
        foreach (var id in running)
            Execute("UPDATE TranscodeJob SET LastReportAt = $now WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
                ("$now", Now()), ("$id", id), ("$worker", workerId), ("$quiet", 1));
    }

    /// <summary>
    /// Fails (never requeues) the running jobs with no report since <paramref name="cutoff"/>, and those this worker
    /// (if given) no longer lists although it claimed them before <paramref name="claimedBefore"/> (it restarted).
    /// The active stage is marked Failed with "Worker 失联". Returns the jobs that failed, as they were before.
    /// </summary>
    public IReadOnlyList<TranscodeJobRecord> FailLost(DateTimeOffset cutoff, string? workerId = null, IReadOnlyCollection<string>? running = null,
        DateTimeOffset? claimedBefore = null)
    {
        var failed = new List<TranscodeJobRecord>();
        foreach (var job in QueryJobs("WHERE j.State = 'Running' AND coalesce(j.LastReportAt, j.ClaimedAt, 0) < $cutoff",
                     ("$cutoff", cutoff.ToUnixTimeMilliseconds())))
        {
            if (Transact(c => FailRunning(c, job.Id, null, "Worker 失联：长时间没有进度上报", null, sourceDeleted: false)) > 0)
                failed.Add(job);
        }
        if (workerId != null && running != null && claimedBefore is { } before)
        {
            foreach (var job in QueryJobs("WHERE j.State = 'Running' AND j.WorkerId = $worker AND j.ClaimedAt < $before",
                         ("$worker", workerId), ("$before", before.ToUnixTimeMilliseconds())))
            {
                if (!running.Contains(job.Id) &&
                    Transact(c => FailRunning(c, job.Id, null, "Worker 失联：重启后不再运行此任务", null, sourceDeleted: false)) > 0)
                    failed.Add(job);
            }
        }
        return failed;
    }

    public IReadOnlyList<TranscodeOutputRecord> ListOutputs()
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT f.Sha256, o.JobId, o.Manifest, o.CompletedAt, coalesce(j.FileName, f.Sha256), o.Prefix, o.StorageId FROM File f " +
            "JOIN TranscodeOutput o ON o.Id = f.OutputId LEFT JOIN TranscodeJob j ON j.Id = o.JobId ORDER BY o.CompletedAt");
        using var reader = command.ExecuteReader();
        var list = new List<TranscodeOutputRecord>();
        while (reader.Read())
            list.Add(new TranscodeOutputRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), reader.GetString(4), reader.GetString(5), Text(reader, 6)));
        return list;
    }

    public void SetSourceStorage(string id, string? storageId) =>
        Execute("UPDATE TranscodeJob SET SourceStorageId = $storage WHERE Id = $id AND SourceStorageId IS NOT $storage",
            ("$id", id), ("$storage", storageId));

    public void SetOutputStorage(string id, string storageId) =>
        Execute("UPDATE TranscodeJob SET OutputStorageId = $storage WHERE Id = $id AND OutputStorageId IS NOT $storage",
            ("$id", id), ("$storage", storageId));

    // Helpers

    /// <summary>
    /// Runs one statement; raises <see cref="Changed"/> when rows changed, unless a "$quiet" value is passed
    /// (<see cref="ProgressOnly"/> raises Changed but not <see cref="ContentChanged"/>).
    /// </summary>
    private int Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        var quiet = values.Any(v => v.Name == "$quiet");
        var progressOnly = values.Any(v => v.Name == ProgressOnly);
        var count = Run(connection, sql, values.Where(v => v.Name != "$quiet" && v.Name != ProgressOnly).ToArray());
        if (count > 0 && !quiet)
            Notify(progressOnly);
        return count;
    }

    private static int Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary><paramref name="tail"/> is what follows the FROM clause (WHERE / ORDER BY / LIMIT).</summary>
    private List<TranscodeJobRecord> QueryJobs(string tail, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        var list = new List<TranscodeJobRecord>();
        using (var command = Command(connection, $"SELECT {JobColumns} {JobFrom} {tail}", values))
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new TranscodeJobRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), reader.GetString(4),
                    reader.GetString(5), Enum.Parse<JobState>(reader.GetString(6)), Text(reader, 7), Real(reader, 8), Real(reader, 9),
                    Text(reader, 10), reader.GetInt32(11), Text(reader, 12), Text(reader, 13), Time(reader, 14)!.Value,
                    Time(reader, 15)!.Value, Time(reader, 16), Time(reader, 17), Time(reader, 18), reader.GetInt64(19))
                {
                    Duration = reader.IsDBNull(20) ? null : reader.GetInt64(20) / 1000.0,
                    SourceStorageId = Text(reader, 21),
                    OutputStorageId = Text(reader, 22),
                    FrameRate = Real(reader, 23),
                });
            }
        }
        if (list.Count == 0)
            return list;

        // Stage rows of the same jobs; a job with no rows (made before stages existed) gets them derived from its state.
        var rows = new Dictionary<string, List<StageRecord>>();
        using (var command = Command(connection,
                   $"SELECT s.JobId, {StageColumns} FROM JobStage s WHERE s.JobId IN (SELECT j.Id {JobFrom} {tail})", values))
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!rows.TryGetValue(reader.GetString(0), out var stages))
                    rows[reader.GetString(0)] = stages = [];
                stages.Add(ReadStage(reader, 1));
            }
        }
        for (var i = 0; i < list.Count; i++)
        {
            var job = list[i];
            list[i] = job with
            {
                Stages = rows.TryGetValue(job.Id, out var stored)
                    ? Enum.GetValues<JobStage>().Select(s => stored.FirstOrDefault(r => r.Stage == s) ?? new StageRecord(s, StageState.NotStarted)).ToList()
                    : DeriveStages(job.State, job.Phase, job.WorkerId, job.Progress, job.Speed, job.Error),
            };
        }
        return list;
    }

    /// <summary>Runs <paramref name="work"/> in a transaction; raises <see cref="Changed"/> if it changed any row. Returns the count.</summary>
    private int Transact(Func<SqliteConnection, int> work, bool progressOnly = false)
    {
        int count;
        using (var connection = database.Open())
        {
            using var transaction = connection.BeginTransaction();
            count = work(connection);
            transaction.Commit();
        }
        if (count > 0)
            Notify(progressOnly);
        return count;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    private static double? Real(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
    private static DateTimeOffset? Time(SqliteDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(i));
}
