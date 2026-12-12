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
        foreach (var table in Strings(connection, "SELECT name FROM main.sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'"))
        {
            var newColumns = Strings(connection, $"SELECT name FROM pragma_table_info('{table}', 'main')");
            var oldColumns = Strings(connection, $"SELECT name FROM pragma_table_info('{table}', 'old')").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var shared = string.Join(", ", newColumns.Where(oldColumns.Contains).Select(c => $"\"{c}\""));
            if (shared.Length == 0)
                continue;
            try
            {
                Execute(connection, $"INSERT INTO main.\"{table}\" ({shared}) SELECT {shared} FROM old.\"{table}\"");
            }
            catch (SqliteException e)
            {
                Logging.Log.Warning("Database", $"Rows of {table} were not carried over to the new schema: {e.Message}");
            }
        }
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
