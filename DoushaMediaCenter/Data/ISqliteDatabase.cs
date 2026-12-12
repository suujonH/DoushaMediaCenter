using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>A SQLite file that stores open connections on demand (resource.db, app.db).</summary>
public interface ISqliteDatabase
{
    string FilePath { get; }
    SqliteConnection Open();
}
