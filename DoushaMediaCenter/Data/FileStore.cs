namespace DoushaMediaCenter.Data;

/// <summary>How a derived file was made from its parent. A captured frame is an upload.</summary>
public enum DerivationKind
{
    /// <summary>Taken out of the parent as is, e.g. embedded cover art.</summary>
    Extract,
    /// <summary>Supplied by the user, e.g. a chosen cover or a captured frame.</summary>
    Upload,
    /// <summary>The same image at another size or format.</summary>
    Transcode,
    /// <summary>The same video or audio encoded again.</summary>
    Encode,
}

/// <summary>A file's content, identified by its hash. Where it lives is not recorded here (tasks track paths).</summary>
public sealed record FileRecord(string Sha256, long Size, DateTimeOffset LastModified, string Mime);

/// <summary>Where a file's archived copy is: the storage and the key inside it.</summary>
public sealed record FileArchive(string StorageId, string Key);

/// <summary>
/// Rows of File and FileDerivation. Deleting a file removes its info rows and its parent/child links; derived files
/// left without a parent are not deleted but listed by the OrphanFile view for the user to clean up.
/// </summary>
public sealed class FileStore(ResourceDatabase database)
{
    /// <param name="imported">True for a file the user added; never cleared once set.</param>
    public void Upsert(FileRecord file, bool imported)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha256, $size, $lastModified, $mime, $imported) " +
            "ON CONFLICT (Sha256) DO UPDATE SET Size = excluded.Size, LastModified = excluded.LastModified, " +
            "Mime = excluded.Mime, Imported = max(Imported, excluded.Imported)";
        command.Parameters.AddWithValue("$sha256", file.Sha256);
        command.Parameters.AddWithValue("$size", file.Size);
        command.Parameters.AddWithValue("$lastModified", file.LastModified.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$mime", file.Mime);
        command.Parameters.AddWithValue("$imported", imported ? 1 : 0);
        command.ExecuteNonQuery();
    }

    public FileRecord? Get(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Sha256, Size, LastModified, Mime FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new FileRecord(reader.GetString(0), reader.GetInt64(1), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), reader.GetString(3))
            : null;
    }

    /// <summary>Records where the file was last seen (nothing happens for an unknown hash).</summary>
    public void SetLocalPath(string sha256, string? path)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE File SET LocalPath = $path WHERE Sha256 = $sha256 AND LocalPath IS NOT $path";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.Parameters.AddWithValue("$path", (object?)path ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public string? GetLocalPath(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT LocalPath FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Hash of the file archived under a key; null when there is none.</summary>
    public string? FindArchived(string storageId, string key)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Sha256 FROM File WHERE ArchiveStorageId = $storage AND ArchivePath = $key COLLATE NOCASE";
        command.Parameters.AddWithValue("$storage", storageId);
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Where the archived copy lives; null until archived.</summary>
    public FileArchive? GetArchive(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ArchiveStorageId, ArchivePath FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            ? new FileArchive(reader.GetString(0), reader.GetString(1))
            : null;
    }

    public void SetArchive(string sha256, string storageId, string key)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        // Archived anew after 删除: an older deletion still waiting for the storage must not hit the new copy.
        command.CommandText = "UPDATE File SET ArchiveStorageId = $storage, ArchivePath = $key WHERE Sha256 = $sha256; " +
                              "DELETE FROM PendingPurge WHERE StorageId = $storage AND Target = $key AND IsPrefix = 0";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.Parameters.AddWithValue("$storage", storageId);
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    public void ClearArchive(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE File SET ArchiveStorageId = NULL, ArchivePath = NULL WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.ExecuteNonQuery();
    }

    /// <summary>Forgets the archive location of every file stored in <paramref name="storageId"/>; returns how many.</summary>
    public int ClearArchiveOf(string storageId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE File SET ArchiveStorageId = NULL, ArchivePath = NULL WHERE ArchiveStorageId = $storage";
        command.Parameters.AddWithValue("$storage", storageId);
        return command.ExecuteNonQuery();
    }

    public string? GetUid(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Uid FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Marks an already recorded file as added by the user.</summary>
    /// <summary>The user added it, as opposed to a file the app downloaded or made.</summary>
    public bool IsImported(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM File WHERE Sha256 = $sha256 AND Imported = 1";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() is not null;
    }

    public void MarkImported(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE File SET Imported = 1 WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The hash of the only recorded file with this size and last-write time (ms), letting an unchanged file skip
    /// hashing wherever it now lives. Null if none or several match.
    /// </summary>
    public string? FindHash(long size, DateTimeOffset lastModified)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Sha256 FROM File WHERE Size = $size AND LastModified = $lastModified LIMIT 2";
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$lastModified", lastModified.ToUnixTimeMilliseconds());
        using var reader = command.ExecuteReader();
        var hash = reader.Read() ? reader.GetString(0) : null;
        return hash != null && !reader.Read() ? hash : null;
    }

    /// <summary>Records that <paramref name="child"/> was made from <paramref name="parent"/>.</summary>
    public void AddDerivation(string parent, string child, DerivationKind kind)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO FileDerivation (Parent, Child, Kind) VALUES ($parent, $child, $kind)";
        command.Parameters.AddWithValue("$parent", parent);
        command.Parameters.AddWithValue("$child", child);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.ExecuteNonQuery();
    }

    /// <summary>Children of one kind, e.g. the pictures extracted from a video.</summary>
    public IReadOnlyList<string> ListChildren(string parent, DerivationKind kind)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Child FROM FileDerivation WHERE Parent = $parent AND Kind = $kind ORDER BY Child";
        command.Parameters.AddWithValue("$parent", parent);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    /// <summary>Removes the links to children of one kind (before making them again); the files themselves stay.</summary>
    public void RemoveDerivations(string parent, DerivationKind kind)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM FileDerivation WHERE Parent = $parent AND Kind = $kind";
        command.Parameters.AddWithValue("$parent", parent);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.ExecuteNonQuery();
    }
}
