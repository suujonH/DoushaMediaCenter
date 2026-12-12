using System.Text.Json;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Data;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Sync;

/// <summary>
/// Reads the local ChangeLog (filled by the Sync_* triggers) as sync changes, pages whole tables for snapshots and applies
/// remote changes. Table/key/column layout comes from <see cref="SyncSchema"/>.
/// </summary>
public sealed class ChangeReader(ResourceDatabase database)
{
    public long LastSeq()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        // Pushed rows are pruned, so max(Seq) can drop to 0; the AUTOINCREMENT counter never goes back.
        command.CommandText = "SELECT max(coalesce((SELECT max(Seq) FROM ChangeLog), 0), " +
                              "coalesce((SELECT seq FROM sqlite_sequence WHERE name = 'ChangeLog'), 0))";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>
    /// Reads at most <paramref name="limit"/> ChangeLog rows after <paramref name="afterSeq"/>, keeps only the last entry per
    /// (table, key) and returns each change with the row's current content; a row that no longer exists becomes "D".
    /// UpToSeq is the highest ChangeLog Seq consumed (afterSeq when nothing is pending).
    /// </summary>
    public (IReadOnlyList<SyncChange> Changes, long UpToSeq) Read(long afterSeq, int limit = 2000)
    {
        using var connection = database.Open();

        var last = new Dictionary<(string Table, string Key), long>();
        var upTo = afterSeq;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Seq, TableName, RowKey FROM ChangeLog WHERE Seq > $after ORDER BY Seq LIMIT $limit";
            command.Parameters.AddWithValue("$after", afterSeq);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                upTo = reader.GetInt64(0);
                var table = reader.GetString(1);
                if (!SyncSchema.Tables.ContainsKey(table))
                    continue;
                last[(table, Normalize(reader.GetString(2)))] = upTo; // later entries overwrite earlier ones
            }
        }

        var changes = new List<SyncChange>(last.Count);
        foreach (var ((table, keyText), _) in last.OrderBy(pair => pair.Value))
        {
            var key = (JsonArray)JsonNode.Parse(keyText)!;
            var row = ReadRow(connection, table, key);
            changes.Add(new SyncChange(table, key, row is null ? "D" : "U", row));
        }

        return (changes, upTo);
    }

    /// <summary>Drops ChangeLog rows that have been pushed.</summary>
    public void Prune(long upToSeq)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ChangeLog WHERE Seq <= $seq";
        command.Parameters.AddWithValue("$seq", upToSeq);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// All synced rows, table by table, in pages. Each page is read completely on its own short-lived connection (keyset
    /// paging on the primary key) before it is yielded, so no database lock is held while the caller sends it over the
    /// network. Pages are therefore not one consistent view; callers capture <see cref="LastSeq"/> first and push the
    /// ChangeLog from there, which covers whatever changed meanwhile.
    /// </summary>
    public IEnumerable<(string Table, List<JsonObject> Rows)> Snapshot(int pageSize = 500)
    {
        foreach (var (table, (key, columns)) in SyncSchema.Tables)
        {
            JsonObject? lastRow = null;
            while (true)
            {
                var page = ReadPage(table, key, columns, lastRow, pageSize);
                if (page.Count == 0)
                    break;
                lastRow = page[^1];
                yield return (table, page);
                if (page.Count < pageSize)
                    break;
            }
        }
    }

    private List<JsonObject> ReadPage(string table, string[] key, string[] columns, JsonObject? after, int pageSize)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        var where = "";
        if (after is not null)
        {
            where = $" WHERE ({Columns(key)}) > ({string.Join(", ", key.Select((_, i) => "$k" + i))})";
            for (var i = 0; i < key.Length; i++)
                command.Parameters.AddWithValue("$k" + i, ToParameter(after[key[i]]));
        }

        command.CommandText = $"SELECT {Columns(columns)} FROM \"{table}\"{where} ORDER BY {Columns(key)} LIMIT $limit";
        command.Parameters.AddWithValue("$limit", pageSize);
        var page = new List<JsonObject>(pageSize);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            page.Add(ToObject(reader, columns));
        return page;
    }

    /// <summary>
    /// Applies remote changes (local wins: a key with a ChangeLog entry above <paramref name="pushedSeq"/> is skipped).
    /// The triggers cannot be switched off per connection, so the whole apply runs in one write-locked transaction and the
    /// ChangeLog rows it caused (Seq above the value seen at the start) are deleted before commit. Nothing can interleave
    /// because BEGIN IMMEDIATE holds the write lock, and the remote already has these rows, so they must not echo back.
    /// Returns the number of changes applied.
    /// </summary>
    public int ApplyRemote(IReadOnlyList<RemoteChange> changes, long pushedSeq)
    {
        if (changes.Count == 0)
            return 0;

        using var connection = database.Open();
        Run(connection, "BEGIN IMMEDIATE");
        try
        {
            Run(connection, "PRAGMA defer_foreign_keys = ON"); // rows may arrive in any order

            long before;
            var pending = new HashSet<(string, string)>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT coalesce(max(Seq), 0) FROM ChangeLog";
                before = Convert.ToInt64(command.ExecuteScalar());
                command.CommandText = "SELECT TableName, RowKey FROM ChangeLog WHERE Seq > $pushed";
                command.Parameters.AddWithValue("$pushed", pushedSeq);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    pending.Add((reader.GetString(0), Normalize(reader.GetString(1))));
            }

            var applied = 0;
            foreach (var change in changes)
            {
                if (!SyncSchema.Tables.TryGetValue(change.Table, out var schema) || change.Key.Count != schema.Key.Length)
                    continue;
                if (pending.Contains((change.Table, Normalize(change.Key.ToJsonString()))))
                    continue;

                if (change.Op == "D")
                    Delete(connection, change.Table, schema.Key, change.Key);
                else if (change.Row is not null)
                    Upsert(connection, change.Table, schema, change.Row);
                else
                    continue;
                applied++;
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM ChangeLog WHERE Seq > $before";
                command.Parameters.AddWithValue("$before", before);
                command.ExecuteNonQuery();
            }

            Run(connection, "COMMIT");
            return applied;
        }
        catch
        {
            try { Run(connection, "ROLLBACK"); } catch { /* connection already rolled back */ }
            throw;
        }
    }

    private static void Upsert(SqliteConnection connection, string table, (string[] Key, string[] Columns) schema, JsonObject row)
    {
        var columns = schema.Columns.Where(row.ContainsKey).ToArray();
        if (schema.Key.Any(k => !columns.Contains(k)))
            return;

        var update = columns.Except(schema.Key).ToArray();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"INSERT INTO \"{table}\" ({Columns(columns)}) VALUES ({string.Join(", ", columns.Select((_, i) => "$p" + i))}) " +
            $"ON CONFLICT ({Columns(schema.Key)}) " +
            (update.Length == 0
                ? "DO NOTHING"
                : "DO UPDATE SET " + string.Join(", ", update.Select(c => $"\"{c}\" = excluded.\"{c}\"")));
        for (var i = 0; i < columns.Length; i++)
            command.Parameters.AddWithValue("$p" + i, ToParameter(row[columns[i]]));
        command.ExecuteNonQuery();
    }

    private static void Delete(SqliteConnection connection, string table, string[] keyColumns, JsonArray key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM \"{table}\" WHERE {KeyFilter(keyColumns)}";
        for (var i = 0; i < keyColumns.Length; i++)
            command.Parameters.AddWithValue("$k" + i, ToParameter(key[i]));
        command.ExecuteNonQuery();
    }

    private static JsonObject? ReadRow(SqliteConnection connection, string table, JsonArray key)
    {
        var (keyColumns, columns) = SyncSchema.Tables[table];
        if (key.Count != keyColumns.Length)
            return null;

        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns(columns)} FROM \"{table}\" WHERE {KeyFilter(keyColumns)}";
        for (var i = 0; i < keyColumns.Length; i++)
            command.Parameters.AddWithValue("$k" + i, ToParameter(key[i]));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ToObject(reader, columns) : null;
    }

    private static JsonObject ToObject(SqliteDataReader reader, string[] columns)
    {
        var row = new JsonObject();
        for (var i = 0; i < columns.Length; i++)
        {
            row[columns[i]] = reader.GetValue(i) switch
            {
                long l => JsonValue.Create(l),
                int n => JsonValue.Create(n),
                double d => JsonValue.Create(d),
                string s => JsonValue.Create(s),
                byte[] b => JsonValue.Create(Convert.ToBase64String(b)),
                _ => null, // DBNull
            };
        }

        return row;
    }

    private static object ToParameter(JsonNode? node)
    {
        if (node is null)
            return DBNull.Value;
        // Nodes built in memory are not backed by a JsonElement; round-trip them so both kinds read the same way.
        var element = node is JsonValue value && value.TryGetValue<JsonElement>(out var e)
            ? e : JsonSerializer.SerializeToElement(node);
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!,
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => 1L,
            JsonValueKind.False => 0L,
            _ => DBNull.Value,
        };
    }

    // Re-serializing both sides with the same serializer makes keys comparable regardless of how SQLite escaped them.
    private static string Normalize(string keyJson) => JsonNode.Parse(keyJson)!.ToJsonString();

    private static string Columns(IEnumerable<string> columns) => string.Join(", ", columns.Select(c => $"\"{c}\""));

    private static string KeyFilter(string[] keyColumns) =>
        string.Join(" AND ", keyColumns.Select((c, i) => $"\"{c}\" = $k{i}"));

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
