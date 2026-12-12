using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

public sealed record WorkerRecord(
    string Id, string Name, string? Host, string? Version, int Slots, DateTimeOffset CreatedAt, DateTimeOffset LastSeen);

/// <summary>
/// Rows of the Worker table in app.db (the registry of transcode workers). Called from the UI and the dispatch
/// server's request threads; every write raises <see cref="Changed"/> (on the writing thread).
/// </summary>
public sealed class WorkerStore(AppDatabase database)
{
    public event Action? Changed;

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void AddWorker(string id, string name, string tokenHash, string? host)
    {
        var now = Now();
        Execute("INSERT INTO Worker (Id, Name, TokenHash, Host, CreatedAt, LastSeen) VALUES ($id, $name, $token, $host, $now, $now)",
            ("$id", id), ("$name", name), ("$token", tokenHash), ("$host", host), ("$now", now));
    }

    public WorkerRecord? FindWorkerByToken(string tokenHash) =>
        QueryWorkers("SELECT Id, Name, Host, Version, Slots, CreatedAt, LastSeen FROM Worker WHERE TokenHash = $token",
            ("$token", tokenHash)).FirstOrDefault();

    public IReadOnlyList<(string Id, string Name, string TokenHash)> ListTokenHashes()
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT Id, Name, TokenHash FROM Worker ORDER BY CreatedAt");
        using var reader = command.ExecuteReader();
        var list = new List<(string, string, string)>();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    }

    public IReadOnlyList<WorkerRecord> ListWorkers() =>
        QueryWorkers("SELECT Id, Name, Host, Version, Slots, CreatedAt, LastSeen FROM Worker ORDER BY Name");

    public void Heartbeat(string id, int slots, string? host, string? version) =>
        Execute("UPDATE Worker SET Slots = $slots, Host = coalesce($host, Host), Version = coalesce($version, Version), LastSeen = $now WHERE Id = $id",
            ("$slots", slots), ("$host", host), ("$version", version), ("$now", Now()), ("$id", id));

    /// <summary>Records that the worker made a request; does not raise <see cref="Changed"/>.</summary>
    public void TouchWorker(string id) =>
        Execute("UPDATE Worker SET LastSeen = $now WHERE Id = $id", ("$now", Now()), ("$id", id), ("$quiet", 1));

    public void DeleteWorker(string id) => Execute("DELETE FROM Worker WHERE Id = $id", ("$id", id));

    /// <summary>Runs one statement; raises <see cref="Changed"/> when rows changed, unless a "$quiet" value is passed.</summary>
    private int Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        var quiet = values.Any(v => v.Name == "$quiet");
        using var command = Command(connection, sql, values.Where(v => v.Name != "$quiet").ToArray());
        var count = command.ExecuteNonQuery();
        if (count > 0 && !quiet)
            Changed?.Invoke();
        return count;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private List<WorkerRecord> QueryWorkers(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<WorkerRecord>();
        while (reader.Read())
            list.Add(new WorkerRecord(reader.GetString(0), reader.GetString(1), Text(reader, 2), Text(reader, 3), reader.GetInt32(4),
                Time(reader, 5), Time(reader, 6)));
        return list;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
    private static DateTimeOffset Time(SqliteDataReader reader, int i) => DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(i));
}
