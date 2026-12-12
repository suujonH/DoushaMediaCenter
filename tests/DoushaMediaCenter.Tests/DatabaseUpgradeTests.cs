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

    [Fact]
    public void V13_database_upgrades_to_v14_and_moves_worker_and_log_to_app_db()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "schema"));
        try
        {
            File.Copy(TestDatabase.Locate(), Path.Combine(dir, "schema", ResourceDatabase.FileName));
            File.Copy(TestDatabase.Locate(AppDatabase.FileName), Path.Combine(dir, "schema", AppDatabase.FileName));

            // A v13-shaped file: Worker and Log live in resource.db, outputs are keyed by sha.
            using (var old = new SqliteConnection($"Data Source={Path.Combine(dir, ResourceDatabase.FileName)};Pooling=False"))
            {
                old.Open();
                Run(old, "CREATE TABLE File (Sha256 TEXT NOT NULL PRIMARY KEY, Size INTEGER NOT NULL, LastModified INTEGER NOT NULL, Mime TEXT NOT NULL, Imported INTEGER NOT NULL DEFAULT 0, LocalPath TEXT) WITHOUT ROWID");
                Run(old, "CREATE TABLE TranscodeOutput (Sha256 TEXT NOT NULL PRIMARY KEY, JobId TEXT NOT NULL, Manifest TEXT NOT NULL, CompletedAt INTEGER NOT NULL) WITHOUT ROWID");
                Run(old, "CREATE TABLE Worker (Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL, TokenHash TEXT NOT NULL UNIQUE, Host TEXT, Version TEXT, Slots INTEGER NOT NULL DEFAULT 0, CreatedAt INTEGER NOT NULL, LastSeen INTEGER NOT NULL) WITHOUT ROWID");
                Run(old, "CREATE TABLE Log (Id INTEGER PRIMARY KEY AUTOINCREMENT, Time INTEGER NOT NULL, Level TEXT NOT NULL, Source TEXT NOT NULL, Message TEXT NOT NULL, Session TEXT NOT NULL)");
                Run(old, "INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ('sha-a', 5, 0, 'video/mp4', 1)");
                Run(old, "INSERT INTO TranscodeOutput (Sha256, JobId, Manifest, CompletedAt) VALUES ('sha-a', 'job-a', '{}', 42)");
                Run(old, "INSERT INTO Worker (Id, Name, TokenHash, Host, Slots, CreatedAt, LastSeen) VALUES ('w1', 'box', 'h1', 'host', 2, 1, 2)");
                Run(old, "INSERT INTO Log (Time, Level, Source, Message, Session) VALUES (1, 'Info', 'T', 'first', 's'), (2, 'Warning', 'T', 'second', 's')");
                Run(old, "PRAGMA user_version = 13");
            }

            var app = AppDatabase.Prepare(dir);
            var resource = ResourceDatabase.Prepare(dir);
            Assert.Equal(13L, resource.UpgradedFrom);
            Assert.True(File.Exists(resource.BackupPath(13)));

            LegacyMigration.Run(app, resource);
            LegacyMigration.Run(app, resource); // idempotent

            using (var connection = app.Open())
            {
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM Worker WHERE Id = 'w1' AND Name = 'box' AND Slots = 2"));
                Assert.Equal(["first", "second"], Strings(connection, "SELECT Message FROM Log ORDER BY Id"));
            }
            using (var connection = resource.Open())
            {
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM TranscodeOutput WHERE Id = 'job-a' AND JobId = 'job-a' AND Prefix = 'media/sha-a/' AND CompletedAt = 42"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM File WHERE Sha256 = 'sha-a' AND OutputId = 'job-a' AND length(Uid) = 32"));
                Assert.True(Scalar(connection, "SELECT count(*) FROM ChangeLog WHERE TableName = 'File'") > 0);
                Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE name IN ('Worker', 'Log')"));
                Assert.Equal(15L, Scalar(connection, "PRAGMA user_version"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void V14_database_upgrades_to_v15_keeping_data_and_adding_ImageUpload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "schema"));
        try
        {
            File.Copy(TestDatabase.Locate(), Path.Combine(dir, "schema", ResourceDatabase.FileName));

            var first = ResourceDatabase.Prepare(dir);
            using (var connection = first.Open())
            {
                Run(connection, "INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ('abc', 5, 0, 'video/mp4', 1)");
                Run(connection, "DROP TABLE ImageUpload");
                Run(connection, "PRAGMA user_version = 14");
            }
            SqliteConnection.ClearAllPools();

            var upgraded = ResourceDatabase.Prepare(dir);
            Assert.Equal(14L, upgraded.UpgradedFrom);
            using (var connection = upgraded.Open())
            {
                Assert.Equal(15L, Scalar(connection, "PRAGMA user_version"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM File WHERE Sha256 = 'abc' AND Size = 5"));
                Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'ImageUpload'"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Migration_without_an_upgrade_changes_nothing_in_app_db()
    {
        using var db = new TestDatabase();
        LegacyMigration.Run(db.App, db.Database);
        using var connection = db.App.Open();
        Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM Worker"));
        Assert.Equal(0L, Scalar(connection, "SELECT count(*) FROM Log"));
    }

    [Fact]
    public void Triggers_log_item_changes_but_not_local_only_file_columns()
    {
        using var db = new TestDatabase();
        using var connection = db.Database.Open();
        Run(connection, "INSERT INTO File (Sha256, Size, LastModified, Mime) VALUES ('s', 1, 0, 'video/mp4')");
        var baseline = Scalar(connection, "SELECT count(*) FROM ChangeLog");
        Run(connection, "UPDATE File SET LocalPath = 'C:\\x.mp4', ArchiveStorageId = 'a', ArchivePath = 'p', Imported = 1 WHERE Sha256 = 's'");
        Assert.Equal(baseline, Scalar(connection, "SELECT count(*) FROM ChangeLog"));
        Run(connection, "UPDATE File SET Size = 2 WHERE Sha256 = 's'");
        Assert.Equal(baseline + 1, Scalar(connection, "SELECT count(*) FROM ChangeLog"));

        Run(connection, "INSERT INTO Library (Id, Name, Category) VALUES ('l', 'L', 'Movie')");
        var before = Scalar(connection, "SELECT count(*) FROM ChangeLog WHERE TableName = 'Item'");
        Run(connection, "INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified) VALUES ('i', 'l', 'Movie', 'M', 0, 0)");
        Run(connection, "UPDATE Item SET Name = 'N' WHERE Id = 'i'");
        Run(connection, "DELETE FROM Item WHERE Id = 'i'");
        Assert.Equal(before + 3, Scalar(connection, "SELECT count(*) FROM ChangeLog WHERE TableName = 'Item'"));
        Assert.Equal(1L, Scalar(connection, "SELECT count(*) FROM ChangeLog WHERE TableName = 'Item' AND Op = 'D'"));
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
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

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
