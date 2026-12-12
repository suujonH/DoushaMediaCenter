using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// app.db next to the executable: settings, storages, workers and logs (nothing media related). The schema ships as
/// schema/app.db; see <see cref="SqliteTemplate"/>.
/// </summary>
public sealed class AppDatabase : ISqliteDatabase
{
    public const string FileName = "app.db";

    private readonly string _connectionString;

    public AppDatabase(string path)
    {
        FilePath = path;
        if (!File.Exists(FilePath))
            throw new FileNotFoundException($"App database not found: {FilePath}", FilePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWrite, // never auto-create an empty database
            ForeignKeys = true,
        }.ToString();
    }

    public string FilePath { get; }

    public static AppDatabase Prepare(string directory)
    {
        SqliteTemplate.Prepare(directory, FileName);
        return new AppDatabase(Path.Combine(directory, FileName));
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
