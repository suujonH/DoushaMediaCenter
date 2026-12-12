using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Access to resource.db next to the executable. The schema ships with the repository as schema/resource.db; this class
/// never creates tables. <see cref="Prepare"/> copies the template on first start and carries rows over when it changes.
/// </summary>
public sealed class ResourceDatabase : ISqliteDatabase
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
        var from = SqliteTemplate.Prepare(directory, FileName);
        return new ResourceDatabase(Path.Combine(directory, FileName)) { UpgradedFrom = from };
    }

    /// <summary>The previous user_version when <see cref="Prepare"/> upgraded the file, else null.</summary>
    public long? UpgradedFrom { get; private init; }

    public string BackupPath(long version) => Path.Combine(Path.GetDirectoryName(FilePath)!, $"resource.v{version}.db");

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
