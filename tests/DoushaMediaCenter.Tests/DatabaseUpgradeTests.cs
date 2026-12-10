using DoushaMediaCenter.Data;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

public class DatabaseUpgradeTests
{
    [Fact]
    public void Prepare_copies_template_then_carries_rows_over_a_schema_change()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "schema"));
        try
        {
            File.Copy(TestDatabase.Locate(), Path.Combine(dir, "schema", ResourceDatabase.FileName));

            var first = ResourceDatabase.Prepare(dir);
            Assert.True(File.Exists(first.FilePath));
            using (var connection = first.Open())
            {
                Run(connection, "INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ('abc', 5, 0, 'video/mp4', 1)");
                Run(connection, "PRAGMA user_version = 1"); // pretend this file predates the template
            }
            SqliteConnection.ClearAllPools();

            var upgraded = ResourceDatabase.Prepare(dir);
            using (var connection = upgraded.Open())
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Size FROM File WHERE Sha256 = 'abc'";
                Assert.Equal(5L, command.ExecuteScalar());
                command.CommandText = "PRAGMA user_version";
                Assert.NotEqual(1L, command.ExecuteScalar());
            }
            Assert.True(File.Exists(Path.Combine(dir, "resource.v1.db")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
