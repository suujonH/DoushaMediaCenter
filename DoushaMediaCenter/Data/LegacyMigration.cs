using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// One-time moves from the v13 layout (Worker/Log inside resource.db) to the split databases. Nothing is deleted: the old
/// resource.v{n}.db stays on disk as the backup, and every copy is committed before the next step starts.
/// </summary>
public static class LegacyMigration
{
    /// <summary>After both databases are prepared: moves Worker and Log rows out of an upgraded resource.db and fills the v14 output columns. Idempotent.</summary>
    public static void Run(AppDatabase app, ResourceDatabase resource)
    {
        try
        {
            var backup = FindBackup(app, resource);
            if (backup != null)
                CopyWorkerAndLog(app, backup);
            FillOutputColumns(resource);
        }
        catch (Exception e)
        {
            // The app starts anyway; the old file is still there for a retry by hand.
            Logging.Log.Error("Database", $"Legacy migration failed: {e.Message}");
        }
    }

    /// <summary>
    /// The backup to copy from: the one just made by an upgrade, or (when a previous start crashed between the upgrade and
    /// this step) the newest pre-v14 backup while app.db still has no Worker and no Log rows.
    /// </summary>
    private static string? FindBackup(AppDatabase app, ResourceDatabase resource)
    {
        if (resource.UpgradedFrom is { } version && version < 14)
        {
            var backup = resource.BackupPath(version);
            if (File.Exists(backup))
                return backup;
            Logging.Log.Warning("Database", $"Old resource database {Path.GetFileName(backup)} not found; Worker and Log rows were not moved");
            return null;
        }
        using (var connection = app.Open())
        {
            if (Scalar(connection, "SELECT EXISTS (SELECT 1 FROM Worker) OR EXISTS (SELECT 1 FROM Log)") != 0)
                return null;
        }
        var directory = Path.GetDirectoryName(resource.FilePath)!;
        string? newest = null;
        long newestVersion = -1;
        foreach (var file in Directory.EnumerateFiles(directory, "resource.v*.db"))
        {
            var text = Path.GetFileNameWithoutExtension(file)["resource.v".Length..];
            if (long.TryParse(text, out var n) && n < 14 && n > newestVersion)
            {
                newest = file;
                newestVersion = n;
            }
        }
        return newest;
    }

    private static void CopyWorkerAndLog(AppDatabase app, string backupPath)
    {
        using var connection = app.Open();
        using (var attach = connection.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $path AS old";
            attach.Parameters.AddWithValue("$path", backupPath);
            attach.ExecuteNonQuery();
        }
        try
        {
            var hasWorker = HasTable(connection, "Worker");
            var hasLog = HasTable(connection, "Log");
            // Re-running must not duplicate history: Log is only copied into an empty table (app logging starts after this).
            var logEmpty = Scalar(connection, "SELECT NOT EXISTS (SELECT 1 FROM main.Log)") == 1;

            using var transaction = connection.BeginTransaction();
            var workers = hasWorker ? Execute(connection, transaction,
                "INSERT OR IGNORE INTO main.Worker (Id, Name, TokenHash, Host, Version, Slots, CreatedAt, LastSeen) " +
                "SELECT Id, Name, TokenHash, Host, Version, Slots, CreatedAt, LastSeen FROM old.Worker") : 0;
            var logs = hasLog && logEmpty ? Execute(connection, transaction,
                "INSERT INTO main.Log (Time, Level, Source, Message, Session) " +
                "SELECT Time, Level, Source, Message, Session FROM old.Log ORDER BY Id") : 0;
            transaction.Commit();
            Logging.Log.Info("Database", $"Moved {workers} worker(s) and {logs} log line(s) from {Path.GetFileName(backupPath)} to app.db");
        }
        finally
        {
            using var detach = connection.CreateCommand();
            detach.CommandText = "DETACH DATABASE old";
            detach.ExecuteNonQuery();
        }
    }

    private static void FillOutputColumns(ResourceDatabase resource)
    {
        using var connection = resource.Open();
        using var transaction = connection.BeginTransaction();
        // v13 outputs were keyed by sha; v14 keys them by job and records where the HLS files are.
        Execute(connection, transaction, "UPDATE TranscodeOutput SET Id = JobId, Prefix = 'media/' || Sha256 || '/' WHERE Prefix = ''");
        Execute(connection, transaction,
            "UPDATE File SET OutputId = (SELECT o.Id FROM TranscodeOutput o WHERE o.Sha256 = File.Sha256 AND o.Retired = 0 ORDER BY o.CompletedAt DESC LIMIT 1) " +
            "WHERE OutputId IS NULL AND EXISTS (SELECT 1 FROM TranscodeOutput o WHERE o.Sha256 = File.Sha256 AND o.Retired = 0)");
        transaction.Commit();
    }

    private static bool HasTable(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM old.sqlite_master WHERE type = 'table' AND name = $name";
        command.Parameters.AddWithValue("$name", name);
        return (long)command.ExecuteScalar()! > 0;
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }
}
