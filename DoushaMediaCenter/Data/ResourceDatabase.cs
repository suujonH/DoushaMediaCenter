using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Access to resource.db next to the executable. The schema ships with the repository; this class never creates it.
/// </summary>
public sealed class ResourceDatabase
{
    public const string FileName = "resource.db";

    private readonly string _connectionString;

    public ResourceDatabase(string? path = null)
    {
        FilePath = path ?? Path.Combine(AppContext.BaseDirectory, FileName);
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

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
