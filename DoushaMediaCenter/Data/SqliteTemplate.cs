using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Template handling shared by all databases. The schema ships with the repository as schema/{name}; code never creates tables.
/// </summary>
public static class SqliteTemplate
{
    /// <summary>
    /// Copies schema/<paramref name="fileName"/> when the live file is missing; upgrades it when the template's user_version is
    /// higher: the old file is kept as {name}.v{n}.db and its rows are copied into a fresh template copy, column by column where
    /// names match (renamed or dropped columns lose their data). Returns the old version when upgraded, else null.
    /// </summary>
    public static long? Prepare(string directory, string fileName)
    {
        var live = Path.Combine(directory, fileName);
        var template = Path.Combine(directory, "schema", fileName);
        if (!File.Exists(template))
            return null;
        if (!File.Exists(live))
        {
            File.Copy(template, live);
            return null;
        }
        var oldVersion = UserVersion(live);
        if (oldVersion >= UserVersion(template))
            return null;

        var backup = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(fileName)}.v{oldVersion}.db");
        File.Move(live, backup, overwrite: true);
        File.Copy(template, live);
        CopyRows(live, backup, fileName);
        return oldVersion;
    }

    private static long UserVersion(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }

    private static void CopyRows(string livePath, string oldPath, string fileName)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = livePath, Pooling = false }.ToString());
        connection.Open();
        Execute(connection, "PRAGMA foreign_keys = OFF");
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS old";
            attach.Parameters.AddWithValue("$path", oldPath);
            attach.ExecuteNonQuery();
        }
        // Triggers (e.g. the sync ChangeLog ones) must not fire while rows are carried over: they would log every copied row and
        // collide with the copied ChangeLog. They are dropped for the copy and recreated from the template's own SQL.
        var triggers = Strings(connection, "SELECT sql FROM main.sqlite_master WHERE type = 'trigger' AND sql IS NOT NULL");
        foreach (var name in Strings(connection, "SELECT name FROM main.sqlite_master WHERE type = 'trigger'"))
            Execute(connection, $"DROP TRIGGER main.\"{name}\"");
        foreach (var table in Strings(connection, "SELECT name FROM main.sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'"))
        {
            var newColumns = Strings(connection, $"SELECT name FROM pragma_table_info('{table}', 'main')");
            var oldColumns = Strings(connection, $"SELECT name FROM pragma_table_info('{table}', 'old')").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var shared = string.Join(", ", newColumns.Where(oldColumns.Contains).Select(c => $"\"{c}\""));
            if (shared.Length == 0)
                continue;
            try
            {
                // The old file's rows win over the template's seed rows (e.g. 未分类, SyncState 1); a key clash would otherwise
                // drop the whole table.
                Execute(connection, "SAVEPOINT copy");
                Execute(connection, $"DELETE FROM main.\"{table}\"");
                Execute(connection, $"INSERT INTO main.\"{table}\" ({shared}) SELECT {shared} FROM old.\"{table}\"");
                Execute(connection, "RELEASE copy");
            }
            catch (SqliteException e)
            {
                Execute(connection, "ROLLBACK TO copy");
                Execute(connection, "RELEASE copy");
                Logging.Log.Warning("Database", $"Rows of {table} were not carried over to the new schema: {e.Message}");
            }
        }
        // AUTOINCREMENT counters (ChangeLog.Seq) must never go backwards, or sync would reuse sequence numbers.
        if (Strings(connection, "SELECT name FROM old.sqlite_master WHERE name = 'sqlite_sequence'").Count > 0
            && Strings(connection, "SELECT name FROM main.sqlite_master WHERE name = 'sqlite_sequence'").Count > 0)
        {
            Execute(connection, "DELETE FROM main.sqlite_sequence WHERE name IN (SELECT name FROM old.sqlite_sequence)");
            Execute(connection, "INSERT INTO main.sqlite_sequence (name, seq) SELECT name, seq FROM old.sqlite_sequence " +
                                "WHERE name IN (SELECT name FROM main.sqlite_master WHERE type = 'table')");
        }
        foreach (var sql in triggers)
            Execute(connection, sql);
        Execute(connection, "DETACH DATABASE old");
        Logging.Log.Info("Database", $"Upgraded {fileName}; the previous file is kept as {Path.GetFileName(oldPath)}");
    }

    private static List<string> Strings(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
