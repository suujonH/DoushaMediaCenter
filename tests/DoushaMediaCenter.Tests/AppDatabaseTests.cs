using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

public sealed class AppDatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _cleanup = [];

    public AppDatabaseTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "schema"));
        File.Copy(TestDatabase.Locate(AppDatabase.FileName), Path.Combine(_dir, "schema", AppDatabase.FileName));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _cleanup)
        {
            File.Delete(file);
            File.Delete(file + ".migrated");
        }
        Directory.Delete(_dir, recursive: true);
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Prepare_copies_the_template_when_the_file_is_missing()
    {
        Assert.Null(SqliteTemplate.Prepare(_dir, AppDatabase.FileName));
        Assert.True(File.Exists(Path.Combine(_dir, AppDatabase.FileName)));
        var app = AppDatabase.Prepare(_dir);
        using var connection = app.Open();
        Assert.Equal(0, Scalar(connection, "SELECT count(*) FROM Setting"));
        Assert.Equal(1, Scalar(connection, "PRAGMA user_version"));
    }

    [Fact]
    public void Prepare_without_a_template_does_nothing()
    {
        var empty = Path.Combine(_dir, "none");
        Directory.CreateDirectory(empty);
        Assert.Null(SqliteTemplate.Prepare(empty, AppDatabase.FileName));
        Assert.False(File.Exists(Path.Combine(empty, AppDatabase.FileName)));
    }

    [Fact]
    public void Prepare_leaves_a_file_of_the_same_version_alone()
    {
        var app = AppDatabase.Prepare(_dir);
        using (var connection = app.Open())
            Run(connection, "INSERT INTO Setting (Key, Value) VALUES ('k', 'v')");
        SqliteConnection.ClearAllPools();

        Assert.Null(SqliteTemplate.Prepare(_dir, AppDatabase.FileName));
        Assert.False(File.Exists(Path.Combine(_dir, "app.v1.db")));
        using var check = app.Open();
        Assert.Equal(1, Scalar(check, "SELECT count(*) FROM Setting WHERE Key = 'k'"));
    }

    [Fact]
    public void Prepare_upgrades_an_older_file_and_keeps_a_backup_named_by_version()
    {
        var app = AppDatabase.Prepare(_dir);
        using (var connection = app.Open())
            Run(connection, "INSERT INTO Setting (Key, Value) VALUES ('k', 'v')");
        SqliteConnection.ClearAllPools();

        // A newer template: bump its user_version.
        var template = Path.Combine(_dir, "schema", AppDatabase.FileName);
        using (var connection = new SqliteConnection($"Data Source={template};Pooling=False"))
        {
            connection.Open();
            Run(connection, "PRAGMA user_version = 2");
        }

        Assert.Equal(1L, SqliteTemplate.Prepare(_dir, AppDatabase.FileName));
        Assert.True(File.Exists(Path.Combine(_dir, "app.v1.db")));
        using var upgraded = app.Open();
        Assert.Equal(2, Scalar(upgraded, "PRAGMA user_version"));
        Assert.Equal(1, Scalar(upgraded, "SELECT count(*) FROM Setting WHERE Key = 'k' AND Value = 'v'"));
    }

    [Fact]
    public void AppDatabase_requires_an_existing_file()
    {
        Assert.Throws<FileNotFoundException>(() => new AppDatabase(Path.Combine(_dir, "missing.db")));
    }

    [Fact]
    public void Database_mode_settings_round_trip()
    {
        var app = AppDatabase.Prepare(_dir);
        var first = new JsonSettings<AppSettings>(app, "app");
        first.Value.PinnedMetadata = ["a", "b"];
        first.Save();

        var second = new JsonSettings<AppSettings>(app, "app");
        Assert.Equal(["a", "b"], second.Value.PinnedMetadata);
        using var connection = app.Open();
        Assert.Equal(1, Scalar(connection, "SELECT count(*) FROM Setting WHERE Key = 'app'"));
    }

    [Fact]
    public void Unreadable_stored_json_falls_back_to_defaults()
    {
        var app = AppDatabase.Prepare(_dir);
        using (var connection = app.Open())
            Run(connection, "INSERT INTO Setting (Key, Value) VALUES ('pipeline', '{ not json')");
        var settings = new JsonSettings<PipelineSettings>(app, "pipeline");
        Assert.NotNull(settings.Value);
        Assert.NotEmpty(settings.Value.Presets);
    }

    [Fact]
    public void Legacy_file_is_imported_once_renamed_and_keeps_protected_strings()
    {
        var app = AppDatabase.Prepare(_dir);
        var fileName = $"legacy-test-{Guid.NewGuid():N}.json";
        var legacyPath = Path.Combine(AppContext.BaseDirectory, fileName);
        _cleanup.Add(legacyPath);

        var legacy = new JsonSettings<PipelineSettings>(fileName); // file mode
        legacy.Value.Storage.Distribution = new S3Location { Bucket = "b", AccessKeyId = "a", SecretAccessKey = "top-secret" };
        legacy.Value.DefaultPreset = "legacy-preset";
        legacy.Save();
        Assert.Contains("dpapi:", File.ReadAllText(legacyPath));

        var imported = new JsonSettings<PipelineSettings>(app, "pipeline", fileName);
        Assert.Equal("legacy-preset", imported.Value.DefaultPreset);
        Assert.Equal("top-secret", imported.Value.Storage.Distribution.SecretAccessKey);
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(legacyPath + ".migrated"));

        using (var connection = app.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Setting WHERE Key = 'pipeline'";
            var value = (string)command.ExecuteScalar()!;
            Assert.Contains("dpapi:", value);
            Assert.DoesNotContain("top-secret", value);
        }

        // Second load reads the database and never touches the (renamed) file again.
        var again = new JsonSettings<PipelineSettings>(app, "pipeline", fileName);
        Assert.Equal("legacy-preset", again.Value.DefaultPreset);
        Assert.Equal("top-secret", again.Value.Storage.Distribution.SecretAccessKey);
    }

    [Fact]
    public void Missing_row_and_missing_legacy_file_gives_defaults()
    {
        var app = AppDatabase.Prepare(_dir);
        var settings = new JsonSettings<PipelineSettings>(app, "pipeline", $"absent-{Guid.NewGuid():N}.json");
        Assert.Equal(new PipelineSettings().DefaultPreset, settings.Value.DefaultPreset);
    }
}
