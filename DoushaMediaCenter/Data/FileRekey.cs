using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Moves everything recorded for a file to a new hash, for when its content was rewritten (the hash is the key of every
/// table that describes it).
/// </summary>
public static class FileRekey
{
    /// <summary>
    /// In one transaction: adds the new File row (keeping Imported), points every column that references File (found
    /// through the foreign keys) and MediaEdit at it, drops the edits that are now in the file, resets the file's unfinished
    /// transcode jobs to "awaiting confirmation", and deletes the old File row.
    /// </summary>
    /// <param name="archivePath">Archive key of the rewritten file; null keeps the old one.</param>
    /// <param name="localPath">Where the rewritten file is; null if the app has no local copy.</param>
    public static void Run(ResourceDatabase database, string oldSha256, FileRecord newFile, string? localPath, string newFileName,
        IEnumerable<MediaField> appliedEdits, string? archivePath = null)
    {
        if (oldSha256 == newFile.Sha256)
            throw new InvalidOperationException("新旧 SHA-256 相同");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        string uid, archiveStorageId, archiveKey, outputId;
        bool imported;
        using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Uid, Imported, ArchiveStorageId, ArchivePath, OutputId FROM File WHERE Sha256 = $old";
            select.Parameters.AddWithValue("$old", oldSha256);
            using var reader = select.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("数据库中没有这个文件的记录");
            uid = reader.GetString(0);
            imported = reader.GetInt64(1) != 0;
            archiveStorageId = reader.IsDBNull(2) ? null! : reader.GetString(2);
            archiveKey = reader.IsDBNull(3) ? null! : reader.GetString(3);
            outputId = reader.IsDBNull(4) ? null! : reader.GetString(4);
        }

        // Frees the unique Uid / archive slots for the new row.
        Run(connection, "UPDATE File SET Uid = Uid || '-old', ArchivePath = NULL WHERE Sha256 = $old", ("$old", oldSha256));
        Run(connection,
            "INSERT INTO File (Sha256, Uid, Size, LastModified, Mime, Imported, LocalPath, ArchiveStorageId, ArchivePath, OutputId) " +
            "VALUES ($new, $uid, $size, $modified, $mime, $imported, $path, $storage, $archive, $output)",
            ("$new", newFile.Sha256), ("$uid", uid), ("$size", newFile.Size), ("$modified", newFile.LastModified.ToUnixTimeMilliseconds()),
            ("$mime", newFile.Mime), ("$imported", imported ? 1 : 0), ("$path", localPath), ("$storage", archiveStorageId),
            ("$archive", archivePath ?? archiveKey), ("$output", outputId));

        foreach (var field in appliedEdits)
        {
            Run(connection, "DELETE FROM MediaEdit WHERE Sha256 = $old AND Stream = $stream AND TrackIndex = $track AND Field = $field",
                ("$old", oldSha256), ("$stream", field.Stream), ("$track", field.TrackIndex), ("$field", field.Field));
        }

        // Every column that references File(Sha256), whatever table it is in; MediaEdit has no foreign key.
        var references = new List<(string Table, string Column)> { ("MediaEdit", "Sha256") };
        foreach (var table in Strings(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'File'"))
        {
            foreach (var column in Strings(connection, "SELECT \"from\" FROM pragma_foreign_key_list($table) WHERE lower(\"table\") = 'file'", ("$table", table)))
                references.Add((table, column));
        }
        foreach (var (table, column) in references.Distinct())
            Run(connection, $"UPDATE \"{table}\" SET \"{column}\" = $new WHERE \"{column}\" = $old", ("$new", newFile.Sha256), ("$old", oldSha256));

        var now = TranscodeStore.Now();
        Run(connection, "UPDATE TranscodeJob SET FileName = $name, SourcePath = $path, UpdatedAt = $now WHERE Sha256 = $new",
            ("$name", newFileName), ("$path", localPath), ("$now", now), ("$new", newFile.Sha256));
        // Stage rows describe the old content; without rows a Pending job shows every stage as not started.
        Run(connection, "DELETE FROM JobStage WHERE JobId IN (SELECT Id FROM TranscodeJob WHERE Sha256 = $new AND State <> 'Completed')",
            ("$new", newFile.Sha256));
        Run(connection,
            "UPDATE TranscodeJob SET State = 'Pending', Phase = NULL, Progress = NULL, Speed = NULL, WorkerId = NULL, Attempts = 0, " +
            "Error = NULL, ErrorLog = NULL, ClaimedAt = NULL, LastReportAt = NULL, FinishedAt = NULL " +
            "WHERE Sha256 = $new AND State <> 'Completed'", ("$new", newFile.Sha256));

        Run(connection, "DELETE FROM File WHERE Sha256 = $old", ("$old", oldSha256));

        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA foreign_key_check";
            using var reader = check.ExecuteReader();
            if (reader.Read())
                throw new InvalidOperationException($"外键检查未通过（{reader.GetString(0)}），已撤销更改");
        }
        transaction.Commit();
    }

    private static int Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static List<string> Strings(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }
}
