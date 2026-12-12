using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

public sealed record PurgeRecord(long Id, string StorageId, string Target, bool IsPrefix, string Reason, int Attempts);

/// <summary>
/// Queue of storage objects to delete later (PendingPurge). Deletion is delayed so nothing still referenced
/// (an old output being watched, an archive that may be restored) disappears early.
/// </summary>
public sealed class PurgeStore(ResourceDatabase database)
{
    /// <param name="afterOutputOf">When a new output of this sha is recorded the row becomes due at once (see <see cref="ReleaseAfterOutput"/>).</param>
    public void Add(string storageId, string target, bool isPrefix, string reason, DateTimeOffset notBefore, string? afterOutputOf = null)
    {
        using var connection = database.Open();
        Insert(connection, storageId, target, isPrefix, reason, notBefore.ToUnixTimeMilliseconds(), afterOutputOf);
    }

    /// <summary>Rows whose NotBefore has passed.</summary>
    public IReadOnlyList<PurgeRecord> Due(DateTimeOffset now)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, StorageId, Target, IsPrefix, Reason, Attempts FROM PendingPurge " +
                              "WHERE NotBefore <= $now ORDER BY NotBefore, Id";
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        using var reader = command.ExecuteReader();
        var list = new List<PurgeRecord>();
        while (reader.Read())
            list.Add(new PurgeRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0,
                reader.GetString(4), reader.GetInt32(5)));
        return list;
    }

    public void Done(long id)
    {
        using var connection = database.Open();
        Run(connection, "DELETE FROM PendingPurge WHERE Id = $id", ("$id", id));
    }

    /// <summary>Drops the queued cleanup of a partial output prefix (its result turned out to be good). False if there was none.</summary>
    public bool CancelPartial(string storageId, string prefix)
    {
        using var connection = database.Open();
        return Run(connection, "DELETE FROM PendingPurge WHERE StorageId = $s AND Target = $t AND IsPrefix = 1 AND Reason = 'partial'",
            ("$s", storageId), ("$t", prefix)) > 0;
    }

    /// <summary>Counts the attempt and backs off: 2^attempts minutes, at most 60.</summary>
    public void Failed(long id, string error)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        int attempts;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Attempts FROM PendingPurge WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            if (command.ExecuteScalar() is not { } value)
                return;
            attempts = Convert.ToInt32(value) + 1;
        }
        var delay = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, attempts), 60));
        Run(connection, "UPDATE PendingPurge SET Attempts = $attempts, LastError = $error, NotBefore = $next WHERE Id = $id",
            ("$attempts", attempts), ("$error", error), ("$next", (DateTimeOffset.UtcNow + delay).ToUnixTimeMilliseconds()), ("$id", id));
        transaction.Commit();
    }

    /// <summary>Makes the rows held for this sha's next output due now. Call inside the transaction that records the output.</summary>
    public static void ReleaseAfterOutput(SqliteConnection connection, string sha256, long now) =>
        Run(connection, "UPDATE PendingPurge SET NotBefore = $now, AfterOutputOf = NULL WHERE AfterOutputOf = $sha",
            ("$now", now), ("$sha", sha256));

    public static void Insert(SqliteConnection connection, string storageId, string target, bool isPrefix, string reason, long notBefore) =>
        Insert(connection, storageId, target, isPrefix, reason, notBefore, null);

    private static void Insert(SqliteConnection connection, string storageId, string target, bool isPrefix, string reason, long notBefore,
        string? afterOutputOf) =>
        Run(connection,
            "INSERT INTO PendingPurge (StorageId, Target, IsPrefix, Reason, NotBefore, AfterOutputOf) " +
            "VALUES ($storage, $target, $prefix, $reason, $notBefore, $after)",
            ("$storage", storageId), ("$target", target), ("$prefix", isPrefix ? 1 : 0), ("$reason", reason),
            ("$notBefore", notBefore), ("$after", afterOutputOf));

    private static int Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }
}
