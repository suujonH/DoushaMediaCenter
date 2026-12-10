using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Access to resource.db next to the executable. The schema ships with the repository as schema/resource.db; this class
/// never creates tables. <see cref="Prepare"/> copies the template on first start and carries rows over when it changes.
/// </summary>
public sealed class ResourceDatabase
{
    public const string FileName = "resource.db";

    private readonly string _connectionString;

    public ResourceDatabase(string path)
    {
        FilePath = path;
        if (!File.Exists(FilePath))
            throw new FileNotFoundException($"Resource database not found: {FilePath}", FilePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWrite, // never auto-create an empty database
            ForeignKeys = true,
        }.ToString();
    }

    public string FilePath { get; }

    /// <summary>
    /// Opens the live database in <paramref name="directory"/>. Missing: copied from the template. Older user_version than the
    /// template: the old file is kept as resource.v{n}.db and its rows are copied into a fresh template copy, column by
    /// column where names match (renamed or dropped columns lose their data).
    /// </summary>
    public static ResourceDatabase Prepare(string directory)
    {
        var live = Path.Combine(directory, FileName);
        var template = Path.Combine(directory, "schema", FileName);
        if (!File.Exists(template))
            return new ResourceDatabase(live);
        if (!File.Exists(live))
        {
            File.Copy(template, live);
            return new ResourceDatabase(live);
        }
        var oldVersion = UserVersion(live);
        if (oldVersion >= UserVersion(template))
            return new ResourceDatabase(live);

        var backup = Path.Combine(directory, $"resource.v{oldVersion}.db");
        File.Move(live, backup, overwrite: true);
        File.Copy(template, live);
        var database = new ResourceDatabase(live);
        CopyRows(database, backup);
        return database;
    }

    private static long UserVersion(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)command.ExecuteScalar()!;
    }

    private static void CopyRows(ResourceDatabase database, string oldPath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.FilePath, Pooling = false }.ToString());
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
        Logging.Log.Info("Database", $"Upgraded resource.db; the previous file is kept as {Path.GetFileName(oldPath)}");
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

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
