using System.Text.Json;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

public enum AdoptionState
{
    Packaging,
    Ready,
    Uploading,
    Uploaded,
    Superseded,
    Failed,
}

/// <summary>A whole-file local encode a user set as the output of a file (CRF and encoder are kept with it).</summary>
public sealed record AdoptionRecord(string Sha256, string Id, string? JobId, bool AutoConfirm, string Quality, VideoRung Rung,
    int SegmentSeconds, double Crf, ProbeEncoder Encoder, string EncodePath, string PackagePath, AdoptionState State,
    string? Error, string? OutputId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Rows of AdoptedEncode (local only), one per file. Every state change carries the setting's Id.</summary>
public sealed class AdoptionStore(ResourceDatabase database)
{
    private const string Columns =
        "Sha256, Id, JobId, AutoConfirm, Quality, Rung, SegmentSeconds, Crf, Encoder, EncodePath, PackagePath, State, Error, " +
        "OutputId, CreatedAt, UpdatedAt";

    public event Action? Changed;

    public AdoptionRecord? Get(string sha256)
    {
        using var connection = database.Open();
        using var command = Command(connection, $"SELECT {Columns} FROM AdoptedEncode WHERE Sha256 = $sha", ("$sha", sha256));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public IReadOnlyList<AdoptionRecord> List()
    {
        using var connection = database.Open();
        using var command = Command(connection, $"SELECT {Columns} FROM AdoptedEncode ORDER BY CreatedAt");
        using var reader = command.ExecuteReader();
        var list = new List<AdoptionRecord>();
        while (reader.Read())
        {
            try
            {
                list.Add(Read(reader));
            }
            catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidCastException)
            {
                Log.Warning("Adopt", $"Skipped an unreadable adopted encode: {e.Message}");
            }
        }
        return list;
    }

    public void Put(AdoptionRecord record)
    {
        using (var connection = database.Open())
        {
            Run(connection,
                $"INSERT INTO AdoptedEncode ({Columns}) VALUES ($sha, $id, $job, $auto, $quality, $rung, $seg, $crf, $encoder, " +
                "$encode, $package, $state, $error, $output, $created, $updated) " +
                "ON CONFLICT (Sha256) DO UPDATE SET Id = excluded.Id, JobId = excluded.JobId, AutoConfirm = excluded.AutoConfirm, " +
                "Quality = excluded.Quality, Rung = excluded.Rung, SegmentSeconds = excluded.SegmentSeconds, Crf = excluded.Crf, " +
                "Encoder = excluded.Encoder, EncodePath = excluded.EncodePath, PackagePath = excluded.PackagePath, " +
                "State = excluded.State, Error = excluded.Error, OutputId = excluded.OutputId, CreatedAt = excluded.CreatedAt, " +
                "UpdatedAt = excluded.UpdatedAt",
                ("$sha", record.Sha256), ("$id", record.Id), ("$job", record.JobId), ("$auto", record.AutoConfirm ? 1 : 0),
                ("$quality", record.Quality), ("$rung", JsonSerializer.Serialize(record.Rung, ProtocolJson.Options)),
                ("$seg", record.SegmentSeconds), ("$crf", record.Crf), ("$encoder", record.Encoder.ToString()),
                ("$encode", record.EncodePath), ("$package", record.PackagePath), ("$state", record.State.ToString()),
                ("$error", record.Error), ("$output", record.OutputId), ("$created", record.CreatedAt.ToUnixTimeMilliseconds()),
                ("$updated", record.UpdatedAt.ToUnixTimeMilliseconds()));
        }
        Changed?.Invoke();
    }

    /// <summary>Moves the setting <paramref name="id"/> to <paramref name="to"/> (only from <paramref name="from"/> when given).</summary>
    public bool SetState(string sha256, string id, AdoptionState? from, AdoptionState to, string? error = null)
    {
        int updated;
        using (var connection = database.Open())
        {
            var sql = "UPDATE AdoptedEncode SET State = $to, Error = $error, UpdatedAt = $now WHERE Sha256 = $sha AND Id = $id";
            var values = new List<(string, object?)>
            {
                ("$to", to.ToString()), ("$error", error), ("$now", Now()), ("$sha", sha256), ("$id", id),
            };
            if (from is { } f)
            {
                sql += " AND State = $from";
                values.Add(("$from", f.ToString()));
            }
            updated = Run(connection, sql, [.. values]);
        }
        if (updated > 0)
            Changed?.Invoke();
        return updated > 0;
    }

    public bool ClearAutoConfirm(string sha256, string id)
    {
        int updated;
        using (var connection = database.Open())
            updated = Run(connection,
                "UPDATE AdoptedEncode SET AutoConfirm = 0, UpdatedAt = $now WHERE Sha256 = $sha AND Id = $id AND AutoConfirm = 1",
                ("$now", Now()), ("$sha", sha256), ("$id", id));
        if (updated > 0)
            Changed?.Invoke();
        return updated > 0;
    }

    /// <summary>Jobs that wait for their file to be placed in a library (shown as 入库后开始).</summary>
    public IReadOnlySet<string> WaitingJobIds()
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT JobId FROM AdoptedEncode WHERE AutoConfirm = 1 AND JobId IS NOT NULL");
        using var reader = command.ExecuteReader();
        var set = new HashSet<string>();
        while (reader.Read())
            set.Add(reader.GetString(0));
        return set;
    }

    /// <summary>After a restart: uploads go back to Ready; the interrupted packagings are returned to be redone.</summary>
    public IReadOnlyList<AdoptionRecord> ResetInterrupted()
    {
        var list = new List<AdoptionRecord>();
        bool changed;
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            changed = Run(connection, "UPDATE AdoptedEncode SET State = 'Ready', UpdatedAt = $now WHERE State = 'Uploading'",
                ("$now", Now())) > 0;
            // Holds of uploads that died with the previous session become due after the normal delay.
            Run(connection,
                "UPDATE PendingPurge SET NotBefore = $next WHERE Reason = 'partial' AND IsPrefix = 1 AND Target LIKE 'media/adopt-%' AND NotBefore > $far",
                ("$next", (DateTimeOffset.UtcNow + ReleaseAfter).ToUnixTimeMilliseconds()),
                ("$far", (DateTimeOffset.UtcNow + HoldFor / 2).ToUnixTimeMilliseconds()));
            using (var command = Command(connection, $"SELECT {Columns} FROM AdoptedEncode WHERE State = 'Packaging' ORDER BY CreatedAt"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    try
                    {
                        list.Add(Read(reader));
                    }
                    catch (Exception e) when (e is JsonException or ArgumentException or FormatException or InvalidCastException)
                    {
                        Log.Warning("Adopt", $"Skipped an unreadable adopted encode: {e.Message}");
                    }
                }
            }
            transaction.Commit();
        }
        if (changed)
            Changed?.Invoke();
        return list;
    }

    /// <summary>Far future: a held prefix is never due until released (or recovered after a crash, see ResetInterrupted).</summary>
    private static readonly TimeSpan HoldFor = TimeSpan.FromDays(365 * 100);

    private static readonly TimeSpan ReleaseAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Registers an upload prefix for deletion that cannot fire yet, before anything is uploaded: a crash mid-upload leaves
    /// this row instead of orphaned objects. A successful <see cref="CommitUpload"/> removes it.
    /// </summary>
    public void HoldPartial(string storageId, string prefix)
    {
        using var connection = database.Open();
        PurgeStore.Insert(connection, storageId, prefix, true, "partial", (DateTimeOffset.UtcNow + HoldFor).ToUnixTimeMilliseconds());
    }

    /// <summary>The upload did not become the output: its held prefix is deleted after the normal delay.</summary>
    public void ReleasePartial(string storageId, string prefix)
    {
        using var connection = database.Open();
        Run(connection,
            "UPDATE PendingPurge SET NotBefore = $next WHERE StorageId = $s AND Target = $t AND IsPrefix = 1 AND Reason = 'partial'",
            ("$next", (DateTimeOffset.UtcNow + ReleaseAfter).ToUnixTimeMilliseconds()), ("$s", storageId), ("$t", prefix));
    }

    /// <summary>
    /// Records the uploaded package as the file's current output and marks the setting Uploaded, in one transaction.
    /// False (no output written) when the setting was replaced or is no longer Uploading, or when the file already has a
    /// Worker output or the job completed: the interim package is then Superseded. The caller deletes the package and
    /// releases the held prefix.
    /// </summary>
    public bool CommitUpload(string sha256, string id, string outputId, string jobId, string storageId, string prefix,
        string manifest, string fileName, TranscodeStore transcode)
    {
        bool superseded;
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            using (var check = Command(connection,
                       "SELECT 1 FROM AdoptedEncode WHERE Sha256 = $sha AND Id = $id AND State = 'Uploading'", ("$sha", sha256), ("$id", id)))
            {
                if (check.ExecuteScalar() == null)
                    return false;
            }
            var now = Now();
            string? current, jobState;
            using (var command = Command(connection,
                       "SELECT f.OutputId FROM File f JOIN TranscodeOutput o ON o.Id = f.OutputId WHERE f.Sha256 = $sha", ("$sha", sha256)))
                current = command.ExecuteScalar() as string;
            using (var command = Command(connection, "SELECT State FROM TranscodeJob WHERE Id = $job", ("$job", jobId)))
                jobState = command.ExecuteScalar() as string;
            // A Worker output (whenever it completed) or a completed job beats the interim package.
            superseded = (current != null && !current.StartsWith("adopt-", StringComparison.Ordinal)) || jobState == "Completed";
            if (superseded)
            {
                Run(connection,
                    "UPDATE AdoptedEncode SET State = 'Superseded', Error = NULL, UpdatedAt = $now WHERE Sha256 = $sha AND Id = $id",
                    ("$now", now), ("$sha", sha256), ("$id", id));
            }
            else
            {
                TranscodeStore.ReplaceOutput(connection, sha256, outputId, jobId, storageId, prefix, manifest, fileName, now,
                    releaseHeldPurges: false);
                Run(connection,
                    "UPDATE AdoptedEncode SET State = 'Uploaded', OutputId = $out, Error = NULL, UpdatedAt = $now WHERE Sha256 = $sha AND Id = $id",
                    ("$out", outputId), ("$now", now), ("$sha", sha256), ("$id", id));
                // The upload is the output now: its held prefix must not be purged.
                Run(connection, "DELETE FROM PendingPurge WHERE StorageId = $s AND Target = $t AND IsPrefix = 1 AND Reason = 'partial'",
                    ("$s", storageId), ("$t", prefix));
            }
            transaction.Commit();
        }
        // Committed: a failing listener must not turn this into a failed upload.
        try
        {
            Changed?.Invoke();
            if (!superseded)
                transcode.NotifyContentChanged();
        }
        catch (Exception e)
        {
            Log.Warning("Adopt", $"A change listener failed after committing an upload: {e.Message}");
        }
        return !superseded;
    }

    private static AdoptionRecord Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), Text(r, 2), r.GetInt32(3) != 0, r.GetString(4),
        JsonSerializer.Deserialize<VideoRung>(r.GetString(5), ProtocolJson.Options) ?? throw new JsonException("empty rung"),
        r.GetInt32(6), r.GetDouble(7), Enum.Parse<ProbeEncoder>(r.GetString(8)), r.GetString(9), r.GetString(10),
        Enum.Parse<AdoptionState>(r.GetString(11)), Text(r, 12), Text(r, 13),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(14)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(15)));

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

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
}
