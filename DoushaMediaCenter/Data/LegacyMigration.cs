using System.Runtime.Versioning;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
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

    /// <summary>
    /// resource.db v17 moved the one default streaming storage into each library: libraries from before keep streaming where
    /// they did. Runs once, right after the upgrade.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void MigrateLibraryStreaming(StorageStore storages, ResourceDatabase resource)
    {
        if (resource.UpgradedFrom is null or >= 17 || storages.ImageStorage is not { } previous)
            return;
        var library = new LibraryStore(resource);
        foreach (var l in library.ListLibraries().Where(l => l.StreamingStorageId == null))
            library.SetLibraryStreamingStorage(l.Id, previous.Id);
    }

    /// <summary>
    /// Turns the old pipeline settings (ArchiveRoot, Distribution, Media) into Storage rows and fills the File / job /
    /// output storage columns. Database rows only: archive files and buckets are never touched. Idempotent: storages are
    /// found before they are created, and the legacy settings are cleared last, so a run that stopped half way continues
    /// on the next start. Secrets are re-protected by <see cref="StorageStore"/> and never logged.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void MigrateStorages(StorageStore storages, ResourceDatabase resource, JsonSettings<PipelineSettings> pipeline)
    {
        try
        {
            var legacy = pipeline.Value.Storage;
            var root = string.IsNullOrWhiteSpace(legacy.ArchiveRoot) ? null : legacy.ArchiveRoot.Trim();
            var media = legacy.Media.IsConfigured ? legacy.Media : null;
            var distribution = legacy.Distribution.IsConfigured ? legacy.Distribution : null;
            var hasLegacy = root != null || media != null || distribution != null;
            // Nothing (left) to convert: also the exit of every run after the first.
            if (!hasLegacy)
                return;

            var archive = root == null ? null : FindOrAdd(storages, StorageRecord.New(StorageKind.Local) with { Path = root });
            var mediaStorage = media == null ? null : FindOrAdd(storages, FromLocation(media) with
            {
                AccessMode = AccessMode.Backend,
                Delivery = Delivery.Hmac,
            });
            if (mediaStorage != null && storages.ImageStorage == null)
                storages.SetImageStorage(mediaStorage.Id);
            // Added storages become the archive only when none exists: without ArchiveRoot the media bucket must not.
            if (root == null && mediaStorage != null && storages.Get(mediaStorage.Id) is { IsArchive: true } current)
                storages.Update(current with { IsArchive = false });
            var sameBucket = media != null && distribution != null && SameLocation(media, distribution);
            var distributionStorage = distribution == null ? null
                : sameBucket ? mediaStorage
                : FindOrAdd(storages, FromLocation(distribution));

            using var connection = resource.Open();
            using var transaction = connection.BeginTransaction();
            var files = 0;
            var jobs = 0;
            var outputs = 0;
            foreach (var job in new TranscodeStore(resource).List())
            {
                // Archived files: the old layout is <sha 2>/<sha>.<ext>.
                if (archive != null && job.Stage(JobStage.Archive).State == StageState.Done)
                    files += Execute(connection, transaction,
                        "UPDATE File SET ArchiveStorageId = $storage, ArchivePath = $path WHERE Sha256 = $sha AND ArchivePath IS NULL",
                        ("$storage", archive.Id), ("$path", Transcode.Archive.RelativePath(job.Sha256, job.FileName)), ("$sha", job.Sha256));
                // Sources already in the distribution bucket and still needed by a running job.
                if (distributionStorage != null && !job.IsFinished && job.SourceStorageId == null &&
                    job.Stage(JobStage.Bucket).State == StageState.Done)
                    jobs += Execute(connection, transaction,
                        "UPDATE TranscodeJob SET SourceStorageId = $storage WHERE Id = $id AND SourceStorageId IS NULL",
                        ("$storage", distributionStorage.Id), ("$id", job.Id));
            }
            if (mediaStorage != null)
                outputs = Execute(connection, transaction, "UPDATE TranscodeOutput SET StorageId = $storage WHERE StorageId IS NULL",
                    ("$storage", mediaStorage.Id));
            transaction.Commit();

            // Last step: the old values go only after everything above is committed.
            legacy.ArchiveRoot = null;
            legacy.Distribution = new();
            legacy.Media = new();
            pipeline.Save();
            Logging.Log.Info("Database", $"Migrated pipeline storages: {files} archived file(s), {jobs} job(s), {outputs} output(s)");
        }
        catch (Exception e)
        {
            Logging.Log.Error("Database", $"Storage migration failed: {e.Message}");
        }
    }

    /// <summary>The existing storage describing the same place, else the new one.</summary>
    [SupportedOSPlatform("windows")]
    private static StorageRecord FindOrAdd(StorageStore storages, StorageRecord wanted)
    {
        var existing = storages.List().FirstOrDefault(s => s.Kind == wanted.Kind && (wanted.Kind == StorageKind.Local
            ? string.Equals(s.Path, wanted.Path, StringComparison.OrdinalIgnoreCase)
            : s.Bucket == wanted.Bucket && string.Equals(s.Endpoint, wanted.Endpoint, StringComparison.OrdinalIgnoreCase) &&
              s.AccessKeyId == wanted.AccessKeyId));
        return existing ?? storages.Add(wanted);
    }

    [SupportedOSPlatform("windows")]
    private static StorageRecord FromLocation(S3Location location)
    {
        var endpoint = string.IsNullOrWhiteSpace(location.Endpoint) ? "s3.amazonaws.com" : location.Endpoint.Trim();
        var useHttp = endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (useHttp)
            endpoint = endpoint["http://".Length..];
        else if (endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            endpoint = endpoint["https://".Length..];
        var record = StorageRecord.New(StorageKind.S3) with
        {
            Bucket = location.Bucket?.Trim(),
            Endpoint = endpoint.TrimEnd('/'),
            UseHttp = useHttp,
            Region = location.Region,
            ForcePathStyle = location.ForcePathStyle,
            AccessKeyId = location.AccessKeyId,
            SecretAccessKey = location.SecretAccessKey,
        };
        return record with { Name = StorageStore.DefaultName(record) };
    }

    [SupportedOSPlatform("windows")]
    private static bool SameLocation(S3Location a, S3Location b) =>
        FromLocation(a) is var x && FromLocation(b) is var y &&
        x.Bucket == y.Bucket && string.Equals(x.Endpoint, y.Endpoint, StringComparison.OrdinalIgnoreCase) && x.AccessKeyId == y.AccessKeyId;

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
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
