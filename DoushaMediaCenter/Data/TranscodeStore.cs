using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

public enum JobState
{
    /// <summary>In the list, waiting for 确认编码.</summary>
    Pending,
    /// <summary>Being copied to the NAS archive and uploaded to the distribution bucket.</summary>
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
}

public sealed record WorkerRecord(
    string Id, string Name, string? Host, string? Version, int Slots, DateTimeOffset CreatedAt, DateTimeOffset LastSeen);

public sealed record TranscodeOutputRecord(string Sha256, string JobId, string Manifest, DateTimeOffset CompletedAt, string FileName);

/// <summary>
/// Rows of TranscodeJob, TranscodeOutput and Worker. Called from the UI, tasks and the dispatch server's request
/// threads; every write raises <see cref="Changed"/> (on the writing thread).
/// </summary>
public sealed class TranscodeStore(ResourceDatabase database)
{
    private const string JobColumns =
        "j.Id, j.Sha256, j.FileName, j.SourcePath, j.Preset, j.Plan, j.State, j.Phase, j.Progress, j.Speed, j.WorkerId, " +
        "j.Attempts, j.Error, j.ErrorLog, j.CreatedAt, j.UpdatedAt, j.ClaimedAt, j.LastReportAt, j.FinishedAt, f.Size";

    private const string JobFrom = "FROM TranscodeJob j JOIN File f ON f.Sha256 = j.Sha256";

    // Claims must not hand one job to two workers.
    private readonly Lock _claimGate = new();

    public event Action? Changed;

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Add(string id, string sha256, string fileName, string? sourcePath, string preset, string plan, JobState state)
    {
        var now = Now();
        Execute("INSERT INTO TranscodeJob (Id, Sha256, FileName, SourcePath, Preset, Plan, State, CreatedAt, UpdatedAt) " +
                "VALUES ($id, $sha, $name, $path, $preset, $plan, $state, $now, $now)",
            ("$id", id), ("$sha", sha256), ("$name", fileName), ("$path", sourcePath), ("$preset", preset), ("$plan", plan),
            ("$state", state.ToString()), ("$now", now));
    }

    public IReadOnlyList<TranscodeJobRecord> List() => QueryJobs($"SELECT {JobColumns} {JobFrom} ORDER BY j.CreatedAt DESC");

    public TranscodeJobRecord? Get(string id) =>
        QueryJobs($"SELECT {JobColumns} {JobFrom} WHERE j.Id = $id", ("$id", id)).FirstOrDefault();

    /// <summary>A job of this file that has not finished, if any.</summary>
    public TranscodeJobRecord? FindActive(string sha256) =>
        QueryJobs($"SELECT {JobColumns} {JobFrom} WHERE j.Sha256 = $sha AND j.State NOT IN ('Completed', 'Failed', 'Canceled') LIMIT 1",
            ("$sha", sha256)).FirstOrDefault();

    /// <summary>Sets the state, clearing worker progress; an error (or null) replaces the previous one.</summary>
    public void SetState(string id, JobState state, string? error = null, string? errorLog = null)
    {
        var finished = state is JobState.Completed or JobState.Failed or JobState.Canceled;
        Execute("UPDATE TranscodeJob SET State = $state, Error = $error, ErrorLog = $log, UpdatedAt = $now, " +
                "FinishedAt = $finished, Phase = CASE WHEN $keep THEN Phase ELSE NULL END, Speed = NULL, " +
                "Progress = CASE WHEN $keep THEN Progress ELSE NULL END, " +
                "WorkerId = CASE WHEN $keep THEN WorkerId ELSE NULL END WHERE Id = $id",
            ("$state", state.ToString()), ("$error", error), ("$log", errorLog), ("$now", Now()),
            ("$finished", finished ? Now() : null), ("$keep", finished ? 1 : 0), ("$id", id));
    }

    /// <summary>Sets where the original is and the name shown for the job.</summary>
    public void SetSource(string id, string path, string fileName) =>
        Execute("UPDATE TranscodeJob SET SourcePath = $path, FileName = $name, UpdatedAt = $now WHERE Id = $id",
            ("$path", path), ("$name", fileName), ("$now", Now()), ("$id", id));

    /// <summary>Replaces the plan of a job that has not been handed to a worker.</summary>
    public void SetPlan(string id, string preset, string plan) =>
        Execute("UPDATE TranscodeJob SET Preset = $preset, Plan = $plan, UpdatedAt = $now WHERE Id = $id AND State IN ('Pending', 'Failed', 'Canceled')",
            ("$preset", preset), ("$plan", plan), ("$now", Now()), ("$id", id));

    /// <summary>Shows upload progress of 确认编码 (Archiving) in the job list.</summary>
    public void SetLocalProgress(string id, string phase, double? percent) =>
        Execute("UPDATE TranscodeJob SET Phase = $phase, Progress = $percent, UpdatedAt = $now WHERE Id = $id AND State = 'Archiving'",
            ("$phase", phase), ("$percent", percent), ("$now", Now()), ("$id", id));

    public void Delete(string id) => Execute("DELETE FROM TranscodeJob WHERE Id = $id", ("$id", id));

    /// <summary>Hands the oldest queued job to <paramref name="workerId"/>; null if none is queued.</summary>
    public TranscodeJobRecord? TryClaim(string workerId)
    {
        lock (_claimGate)
        {
            var job = QueryJobs($"SELECT {JobColumns} {JobFrom} WHERE j.State = 'Queued' ORDER BY j.CreatedAt LIMIT 1").FirstOrDefault();
            if (job == null)
                return null;
            var now = Now();
            Execute("UPDATE TranscodeJob SET State = 'Running', WorkerId = $worker, ClaimedAt = $now, LastReportAt = $now, " +
                    "UpdatedAt = $now, Attempts = Attempts + 1, Phase = NULL, Progress = 0, Speed = NULL, Error = NULL, ErrorLog = NULL " +
                    "WHERE Id = $id AND State = 'Queued'",
                ("$worker", workerId), ("$now", now), ("$id", job.Id));
            return Get(job.Id);
        }
    }

    /// <summary>False if the job is not running on this worker (canceled, reclaimed, or someone else's).</summary>
    public bool ReportProgress(string id, string workerId, string phase, double percent, double? speed) =>
        Execute("UPDATE TranscodeJob SET Phase = $phase, Progress = $percent, Speed = $speed, LastReportAt = $now, UpdatedAt = $now " +
                "WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
            ("$phase", phase), ("$percent", percent), ("$speed", speed), ("$now", Now()), ("$id", id), ("$worker", workerId)) > 0;

    /// <summary>Marks the job completed and stores its manifest as the file's output (replacing an older one).</summary>
    public bool Complete(string id, string workerId, string manifest)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        var updated = Run(connection,
            "UPDATE TranscodeJob SET State = 'Completed', Progress = 100, Phase = NULL, Speed = NULL, Error = NULL, " +
            "FinishedAt = $now, UpdatedAt = $now, LastReportAt = $now WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
            ("$now", now), ("$id", id), ("$worker", workerId));
        if (updated == 0)
            return false;
        Run(connection,
            "INSERT INTO TranscodeOutput (Sha256, JobId, Manifest, CompletedAt) SELECT Sha256, Id, $manifest, $now FROM TranscodeJob WHERE Id = $id " +
            "ON CONFLICT (Sha256) DO UPDATE SET JobId = excluded.JobId, Manifest = excluded.Manifest, CompletedAt = excluded.CompletedAt",
            ("$manifest", manifest), ("$now", now), ("$id", id));
        transaction.Commit();
        Changed?.Invoke();
        return true;
    }

    public bool Fail(string id, string workerId, string error, string? log) =>
        Execute("UPDATE TranscodeJob SET State = 'Failed', Error = $error, ErrorLog = $log, Speed = NULL, FinishedAt = $now, UpdatedAt = $now " +
                "WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
            ("$error", error), ("$log", log), ("$now", Now()), ("$id", id), ("$worker", workerId)) > 0;

    /// <summary>A heartbeat keeps the jobs the worker says it runs alive.</summary>
    public void TouchJobs(string workerId, IEnumerable<string> running)
    {
        foreach (var id in running)
            Execute("UPDATE TranscodeJob SET LastReportAt = $now WHERE Id = $id AND WorkerId = $worker AND State = 'Running'",
                ("$now", Now()), ("$id", id), ("$worker", workerId), ("$quiet", 1));
    }

    /// <summary>
    /// Puts back in the queue the running jobs with no report since <paramref name="cutoff"/>, and those this worker
    /// (if given) no longer lists although it claimed them before <paramref name="claimedBefore"/> (it restarted).
    /// </summary>
    public int Requeue(DateTimeOffset cutoff, string? workerId = null, IReadOnlyCollection<string>? running = null,
        DateTimeOffset? claimedBefore = null)
    {
        var count = Execute(
            "UPDATE TranscodeJob SET State = 'Queued', WorkerId = NULL, Phase = NULL, Progress = NULL, Speed = NULL, " +
            "Error = 'Worker 无响应，已重新排队', UpdatedAt = $now WHERE State = 'Running' AND coalesce(LastReportAt, ClaimedAt, 0) < $cutoff",
            ("$now", Now()), ("$cutoff", cutoff.ToUnixTimeMilliseconds()));
        if (workerId != null && running != null && claimedBefore is { } before)
        {
            foreach (var job in QueryJobs($"SELECT {JobColumns} {JobFrom} WHERE j.State = 'Running' AND j.WorkerId = $worker AND j.ClaimedAt < $before",
                         ("$worker", workerId), ("$before", before.ToUnixTimeMilliseconds())))
            {
                if (running.Contains(job.Id))
                    continue;
                count += Execute("UPDATE TranscodeJob SET State = 'Queued', WorkerId = NULL, Phase = NULL, Progress = NULL, Speed = NULL, " +
                                 "Error = 'Worker 重启，已重新排队', UpdatedAt = $now WHERE Id = $id AND State = 'Running'",
                    ("$now", Now()), ("$id", job.Id));
            }
        }
        return count;
    }

    public IReadOnlyList<TranscodeOutputRecord> ListOutputs()
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT o.Sha256, o.JobId, o.Manifest, o.CompletedAt, coalesce(j.FileName, o.Sha256) FROM TranscodeOutput o " +
            "LEFT JOIN TranscodeJob j ON j.Id = o.JobId ORDER BY o.CompletedAt");
        using var reader = command.ExecuteReader();
        var list = new List<TranscodeOutputRecord>();
        while (reader.Read())
            list.Add(new TranscodeOutputRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), reader.GetString(4)));
        return list;
    }

    // Workers

    public void AddWorker(string id, string name, string tokenHash, string? host)
    {
        var now = Now();
        Execute("INSERT INTO Worker (Id, Name, TokenHash, Host, CreatedAt, LastSeen) VALUES ($id, $name, $token, $host, $now, $now)",
            ("$id", id), ("$name", name), ("$token", tokenHash), ("$host", host), ("$now", now));
    }

    public WorkerRecord? FindWorkerByToken(string tokenHash) =>
        QueryWorkers("SELECT Id, Name, Host, Version, Slots, CreatedAt, LastSeen FROM Worker WHERE TokenHash = $token",
            ("$token", tokenHash)).FirstOrDefault();

    public IReadOnlyList<WorkerRecord> ListWorkers() =>
        QueryWorkers("SELECT Id, Name, Host, Version, Slots, CreatedAt, LastSeen FROM Worker ORDER BY Name");

    public void Heartbeat(string id, int slots, string? host, string? version) =>
        Execute("UPDATE Worker SET Slots = $slots, Host = coalesce($host, Host), Version = coalesce($version, Version), LastSeen = $now WHERE Id = $id",
            ("$slots", slots), ("$host", host), ("$version", version), ("$now", Now()), ("$id", id));

    /// <summary>Records that the worker made a request; does not raise <see cref="Changed"/>.</summary>
    public void TouchWorker(string id) =>
        Execute("UPDATE Worker SET LastSeen = $now WHERE Id = $id", ("$now", Now()), ("$id", id), ("$quiet", 1));

    public void DeleteWorker(string id) => Execute("DELETE FROM Worker WHERE Id = $id", ("$id", id));

    // Helpers

    /// <summary>Runs one statement; raises <see cref="Changed"/> when rows changed, unless a "$quiet" value is passed.</summary>
    private int Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        var quiet = values.Any(v => v.Name == "$quiet");
        var count = Run(connection, sql, values.Where(v => v.Name != "$quiet").ToArray());
        if (count > 0 && !quiet)
            Changed?.Invoke();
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

    private List<TranscodeJobRecord> QueryJobs(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<TranscodeJobRecord>();
        while (reader.Read())
        {
            list.Add(new TranscodeJobRecord(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), reader.GetString(4),
                reader.GetString(5), Enum.Parse<JobState>(reader.GetString(6)), Text(reader, 7), Real(reader, 8), Real(reader, 9),
                Text(reader, 10), reader.GetInt32(11), Text(reader, 12), Text(reader, 13), Time(reader, 14)!.Value,
                Time(reader, 15)!.Value, Time(reader, 16), Time(reader, 17), Time(reader, 18), reader.GetInt64(19)));
        }
        return list;
    }

    private List<WorkerRecord> QueryWorkers(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<WorkerRecord>();
        while (reader.Read())
            list.Add(new WorkerRecord(reader.GetString(0), reader.GetString(1), Text(reader, 2), Text(reader, 3), reader.GetInt32(4),
                Time(reader, 5)!.Value, Time(reader, 6)!.Value));
        return list;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    private static double? Real(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
    private static DateTimeOffset? Time(SqliteDataReader reader, int i) =>
        reader.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(i));
}
