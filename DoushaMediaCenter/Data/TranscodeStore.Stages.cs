using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>Per-stage state of jobs (table JobStage) and the transitions that change a job and its stages together.</summary>
public sealed partial class TranscodeStore
{
    private const string StageColumns = "s.Stage, s.State, s.Progress, s.Speed, s.SpeedIsMultiplier, s.Total, s.Phase, s.Error";

    private static readonly string[] PreWorkerStates = ["Pending", "Archiving", "Queued"];

    private static StageRecord ReadStage(SqliteDataReader reader, int at) => new(
        Enum.Parse<JobStage>(reader.GetString(at)), Enum.Parse<StageState>(reader.GetString(at + 1)), Real(reader, at + 2),
        Real(reader, at + 3), reader.GetInt64(at + 4) != 0, reader.IsDBNull(at + 5) ? null : reader.GetInt64(at + 5),
        Text(reader, at + 6), Text(reader, at + 7));

    /// <summary>
    /// Stages of a job that has no JobStage rows (made before stages existed), worked out from its old state:
    /// Pending = nothing started; Archiving = archiving (Phase "Archiving") or uploading to the bucket (Phase "Uploading"),
    /// already confirmed; Queued = archive, confirm and bucket done; Running = worker stage by Phase; Completed = all done;
    /// Failed = the stage the failure came from (a worker's failure by Phase, else the local archive step); Canceled = none.
    /// </summary>
    public static IReadOnlyList<StageRecord> DeriveStages(JobState state, string? phase, string? workerId, double? progress, double? speed, string? error)
    {
        StageRecord Of(JobStage s, StageState st, double? p = null, double? sp = null, bool multiplier = false, string? ph = null, string? err = null) =>
            new(s, st, p, sp, multiplier, null, ph, err);
        StageRecord Done(JobStage s) => Of(s, StageState.Done, 100);
        StageRecord None(JobStage s) => Of(s, StageState.NotStarted);

        var all = Enum.GetValues<JobStage>();
        switch (state)
        {
            case JobState.Pending:
            case JobState.Canceled:
                return all.Select(None).ToList();
            case JobState.Completed:
                return all.Select(Done).ToList();
            case JobState.Queued:
                return [Done(JobStage.Archive), Done(JobStage.Confirm), Done(JobStage.Bucket), None(JobStage.Transcode), None(JobStage.Process)];
            case JobState.Archiving:
                return phase == "Uploading"
                    ? [Done(JobStage.Archive), Done(JobStage.Confirm), Of(JobStage.Bucket, StageState.Running, progress, null, false, phase),
                       None(JobStage.Transcode), None(JobStage.Process)]
                    : [Of(JobStage.Archive, StageState.Running, phase == "Archiving" ? progress : null, null, false, phase), Done(JobStage.Confirm),
                       None(JobStage.Bucket), None(JobStage.Transcode), None(JobStage.Process)];
            case JobState.Running:
                return phase == "Uploading"
                    ? [Done(JobStage.Archive), Done(JobStage.Confirm), Done(JobStage.Bucket), Done(JobStage.Transcode),
                       Of(JobStage.Process, StageState.Running, progress, speed, false, phase)]
                    : [Done(JobStage.Archive), Done(JobStage.Confirm), Done(JobStage.Bucket),
                       Of(JobStage.Transcode, StageState.Running, progress, speed, phase == "Transcoding", phase), None(JobStage.Process)];
            default:
                if (workerId != null)
                {
                    var uploading = phase == "Uploading";
                    return [Done(JobStage.Archive), Done(JobStage.Confirm), Done(JobStage.Bucket),
                        uploading ? Done(JobStage.Transcode) : Of(JobStage.Transcode, StageState.Failed, progress, null, false, phase, error),
                        uploading ? Of(JobStage.Process, StageState.Failed, progress, null, false, phase, error) : None(JobStage.Process)];
                }
                if (phase == "Uploading" || error?.StartsWith("上传到 S3") == true)
                    return [Done(JobStage.Archive), Done(JobStage.Confirm), Of(JobStage.Bucket, StageState.Failed, progress, null, false, phase, error),
                        None(JobStage.Transcode), None(JobStage.Process)];
                return [Of(JobStage.Archive, StageState.Failed, null, null, false, phase, error), Done(JobStage.Confirm),
                    None(JobStage.Bucket), None(JobStage.Transcode), None(JobStage.Process)];
        }
    }

    /// <summary>Writes the five rows of a job that has none, from its current state. No-op if the job does not exist.</summary>
    private static void EnsureStages(SqliteConnection connection, string id)
    {
        using (var count = Command(connection, "SELECT count(*) FROM JobStage WHERE JobId = $id", ("$id", id)))
        {
            if ((long)count.ExecuteScalar()! > 0)
                return;
        }
        JobState state;
        string? phase, workerId, error;
        double? progress, speed;
        using (var command = Command(connection, "SELECT State, Phase, WorkerId, Progress, Speed, Error FROM TranscodeJob WHERE Id = $id", ("$id", id)))
        {
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return;
            state = Enum.Parse<JobState>(reader.GetString(0));
            phase = Text(reader, 1);
            workerId = Text(reader, 2);
            progress = Real(reader, 3);
            speed = Real(reader, 4);
            error = Text(reader, 5);
        }
        foreach (var stage in DeriveStages(state, phase, workerId, progress, speed, error))
            Upsert(connection, id, stage);
    }

    private static void Upsert(SqliteConnection connection, string id, StageRecord s) =>
        Run(connection,
            "INSERT INTO JobStage (JobId, Stage, State, Progress, Speed, SpeedIsMultiplier, Total, Phase, Error, UpdatedAt) " +
            "SELECT $id, $stage, $state, $progress, $speed, $multiplier, $total, $phase, $error, $now " +
            "WHERE EXISTS (SELECT 1 FROM TranscodeJob WHERE Id = $id) " +
            "ON CONFLICT (JobId, Stage) DO UPDATE SET State = excluded.State, Progress = excluded.Progress, Speed = excluded.Speed, " +
            "SpeedIsMultiplier = excluded.SpeedIsMultiplier, Total = excluded.Total, Phase = excluded.Phase, Error = excluded.Error, " +
            "UpdatedAt = excluded.UpdatedAt",
            ("$id", id), ("$stage", s.Stage.ToString()), ("$state", s.State.ToString()), ("$progress", s.Progress), ("$speed", s.Speed),
            ("$multiplier", s.SpeedIsMultiplier ? 1 : 0), ("$total", s.Total), ("$phase", s.Phase), ("$error", s.Error), ("$now", Now()));

    /// <summary>Replaces a stage row.</summary>
    public void SetStage(string id, StageRecord stage) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            Upsert(c, id, stage);
            return 1;
        });

    /// <summary>Updates the progress of a Running stage; false (nothing written) if it is not Running (e.g. paused meanwhile).</summary>
    public bool UpdateStageProgress(string id, JobStage stage, double? progress, double? speed, long? total) =>
        Execute("UPDATE JobStage SET Progress = $progress, Speed = $speed, Total = coalesce($total, Total), UpdatedAt = $now " +
                "WHERE JobId = $id AND Stage = $stage AND State = 'Running'",
            ("$progress", progress), ("$speed", speed), ("$total", total), ("$now", Now()), ("$id", id), ("$stage", stage.ToString()),
            (ProgressOnly, 1)) > 0;

    /// <summary>Moves a stage from one state to another (progress and speed cleared unless it becomes Done/Failed/Paused); false if it was not in <paramref name="from"/>.</summary>
    public bool EndStage(string id, JobStage stage, StageState from, StageState to, string? error = null, long? total = null) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var keep = to is StageState.Paused or StageState.Failed;
            return Run(c,
                "UPDATE JobStage SET State = $to, Error = $error, Speed = NULL, SpeedIsMultiplier = 0, Phase = NULL, " +
                "Progress = CASE WHEN $to = 'Done' THEN 100 WHEN $keep THEN Progress ELSE NULL END, Total = coalesce($total, Total), " +
                "UpdatedAt = $now WHERE JobId = $id AND Stage = $stage AND State = $from",
                ("$to", to.ToString()), ("$error", error), ("$keep", keep ? 1 : 0), ("$total", total), ("$now", Now()), ("$id", id),
                ("$stage", stage.ToString()), ("$from", from.ToString()));
        }) > 0;

    /// <summary>Stages go back to not started (progress, speed, error cleared).</summary>
    public void ResetStages(string id, params JobStage[] stages) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            foreach (var stage in stages)
                Upsert(c, id, new StageRecord(stage, StageState.NotStarted));
            return 1;
        });

    /// <summary>
    /// Fails the running job: its active stage (Process while uploading, else Transcode) is Failed, earlier worker stages
    /// done. Caller holds a transaction. <paramref name="workerId"/> null = whichever worker has it.
    /// </summary>
    private static int FailRunning(SqliteConnection c, string id, string? workerId, string error, string? log, bool sourceDeleted)
    {
        EnsureStages(c, id);
        string? phase;
        using (var command = Command(c, "SELECT Phase FROM TranscodeJob WHERE Id = $id AND State = 'Running' AND ($worker IS NULL OR WorkerId = $worker)",
                   ("$id", id), ("$worker", workerId)))
        {
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return 0;
            phase = Text(reader, 0);
        }
        var now = Now();
        Run(c, "UPDATE TranscodeJob SET State = 'Failed', Error = $error, ErrorLog = $log, Speed = NULL, FinishedAt = $now, UpdatedAt = $now WHERE Id = $id",
            ("$error", error), ("$log", log), ("$now", now), ("$id", id));
        var uploading = phase == "Uploading";
        if (uploading)
            Run(c, "UPDATE JobStage SET State = 'Done', Progress = 100, Speed = NULL, Error = NULL, UpdatedAt = $now WHERE JobId = $id AND Stage = 'Transcode'",
                ("$now", now), ("$id", id));
        Run(c, "UPDATE JobStage SET State = 'Failed', Error = $error, Speed = NULL, UpdatedAt = $now WHERE JobId = $id AND Stage = $stage",
            ("$error", error), ("$now", now), ("$id", id), ("$stage", (uploading ? JobStage.Process : JobStage.Transcode).ToString()));
        if (sourceDeleted)
            Upsert(c, id, new StageRecord(JobStage.Bucket, StageState.NotStarted));
        return 1;
    }

    /// <summary>
    /// Pauses a job a worker is running: the job is held (Pending, no worker) so the worker's next report or completion is
    /// refused with a conflict, and the active stage is Paused. Returns that stage, or null if the job was not running.
    /// </summary>
    public JobStage? PauseWorkerJob(string id)
    {
        JobStage? paused = null;
        Transact(c =>
        {
            EnsureStages(c, id);
            string? phase;
            using (var command = Command(c, "SELECT Phase FROM TranscodeJob WHERE Id = $id AND State = 'Running'", ("$id", id)))
            {
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    return 0;
                phase = Text(reader, 0);
            }
            Run(c, "UPDATE TranscodeJob SET State = 'Pending', WorkerId = NULL, Phase = NULL, Progress = NULL, Speed = NULL, UpdatedAt = $now WHERE Id = $id",
                ("$now", Now()), ("$id", id));
            paused = phase == "Uploading" ? JobStage.Process : JobStage.Transcode;
            Run(c, "UPDATE JobStage SET State = 'Paused', Speed = NULL, UpdatedAt = $now WHERE JobId = $id AND Stage = $stage",
                ("$now", Now()), ("$id", id), ("$stage", paused.ToString()!));
            return 1;
        });
        return paused;
    }

    /// <summary>Hands a claimed job back (e.g. it could not be presented to the worker): Queued, worker stages not started.</summary>
    public void Unclaim(string id, string? error) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET State = 'Queued', WorkerId = NULL, Phase = NULL, Progress = NULL, Speed = NULL, Error = $error, UpdatedAt = $now WHERE Id = $id",
                ("$error", error), ("$now", Now()), ("$id", id));
            if (n > 0)
            {
                Upsert(c, id, new StageRecord(JobStage.Transcode, StageState.NotStarted));
                Upsert(c, id, new StageRecord(JobStage.Process, StageState.NotStarted));
            }
            return n;
        });

    /// <summary>
    /// Sets the state of a job that no worker has: Pending, Archiving or Queued (or Failed, e.g. the bucket upload failed).
    /// Does nothing for a job in another state. False if nothing changed.
    /// </summary>
    public bool MoveTo(string id, JobState state, string? error = null) =>
        Execute("UPDATE TranscodeJob SET State = $state, Error = $error, UpdatedAt = $now, FinishedAt = $finished, WorkerId = NULL, " +
                "Phase = NULL, Progress = NULL, Speed = NULL " +
                "WHERE Id = $id AND State IN ('Pending', 'Archiving', 'Queued') AND (State <> $state OR Error IS NOT $error)",
            ("$state", state.ToString()), ("$error", error), ("$now", Now()), ("$finished", state == JobState.Failed ? Now() : null), ("$id", id)) > 0;

    /// <summary>
    /// A job failed as "Worker 失联" runs again because that worker's result arrived late (same worker and attempt): the job
    /// and its failed worker stages go back to Running. False if the job is not in that state. Raises ContentChanged.
    /// </summary>
    public bool ReviveLost(string id, string workerId, int attempts) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var now = Now();
            var n = Run(c, "UPDATE TranscodeJob SET State = 'Running', Error = NULL, ErrorLog = NULL, FinishedAt = NULL, UpdatedAt = $now, LastReportAt = $now " +
                           "WHERE Id = $id AND WorkerId = $worker AND Attempts = $attempts AND State = 'Failed' AND Error LIKE 'Worker 失联%'",
                ("$now", now), ("$id", id), ("$worker", workerId), ("$attempts", attempts));
            if (n == 1)
                Run(c, "UPDATE JobStage SET State = 'Running', Error = NULL, UpdatedAt = $now WHERE JobId = $id AND State = 'Failed' AND Stage IN ('Transcode', 'Process')",
                    ("$now", now), ("$id", id));
            return n;
        }) == 1;

    /// <summary>
    /// A job failed as "Worker 失联" gets the real error and log its worker reported late (same worker and attempt); the
    /// job stays Failed. False if the job is not in that state (canceled, retried since, other worker or attempt).
    /// </summary>
    public bool ReplaceLostError(string id, string workerId, int attempts, string error, string? log) =>
        Transact(c =>
        {
            var now = Now();
            var n = Run(c, "UPDATE TranscodeJob SET Error = $error, ErrorLog = $log, UpdatedAt = $now " +
                           "WHERE Id = $id AND WorkerId = $worker AND Attempts = $attempts AND State = 'Failed' AND Error LIKE 'Worker 失联%'",
                ("$error", error), ("$log", log), ("$now", now), ("$id", id), ("$worker", workerId), ("$attempts", attempts));
            if (n == 1)
                Run(c, "UPDATE JobStage SET Error = $error, UpdatedAt = $now WHERE JobId = $id AND State = 'Failed' AND Error LIKE 'Worker 失联%'",
                    ("$error", error), ("$now", now), ("$id", id));
            return n;
        }) == 1;

    /// <summary>This computer encoded and uploaded the started job: it is completed, its worker stages are done.</summary>
    public bool CompleteLocal(string id) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET State = 'Completed', Progress = 100, Phase = NULL, Speed = NULL, Error = NULL, ErrorLog = NULL, " +
                           "WorkerId = NULL, FinishedAt = $now, UpdatedAt = $now WHERE Id = $id AND State IN ('Pending', 'Archiving', 'Queued')",
                ("$now", Now()), ("$id", id));
            if (n > 0)
            {
                Upsert(c, id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
                Upsert(c, id, new StageRecord(JobStage.Process, StageState.Done, 100));
            }
            return n;
        }) > 0;

    /// <summary>Encoding or uploading on this computer failed: the job and that stage are Failed. Not for jobs a worker has.</summary>
    public bool FailLocal(string id, JobStage stage, string error) =>
        Transact(c =>
        {
            EnsureStages(c, id);
            var n = Run(c, "UPDATE TranscodeJob SET State = 'Failed', Error = $error, ErrorLog = NULL, Phase = NULL, Speed = NULL, " +
                           "FinishedAt = $now, UpdatedAt = $now WHERE Id = $id AND State IN ('Pending', 'Archiving', 'Queued')",
                ("$error", error), ("$now", Now()), ("$id", id));
            if (n > 0)
                Upsert(c, id, new StageRecord(stage, StageState.Failed, Error: error));
            return n;
        }) > 0;

    /// <summary>A failed or canceled job becomes active again (Archiving; the service then settles the real state).</summary>
    public bool Reopen(string id) =>
        Execute("UPDATE TranscodeJob SET State = 'Archiving', Error = NULL, ErrorLog = NULL, FinishedAt = NULL, WorkerId = NULL, " +
                "Phase = NULL, Progress = NULL, Speed = NULL, UpdatedAt = $now WHERE Id = $id AND State IN ('Failed', 'Canceled')",
            ("$now", Now()), ("$id", id)) > 0;
}
