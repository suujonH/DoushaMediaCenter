namespace DoushaMediaCenter.Data;

/// <summary>A file identified by its content hash.</summary>
public sealed record FileRecord(string Sha256, long Size, DateTimeOffset LastModified);

/// <summary>Rows of the File table.</summary>
public sealed class FileStore(ResourceDatabase database)
{
    public void Upsert(FileRecord file)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO File (Sha256, Size, LastModified) VALUES ($sha256, $size, $lastModified) " +
            "ON CONFLICT (Sha256) DO UPDATE SET Size = excluded.Size, LastModified = excluded.LastModified";
        command.Parameters.AddWithValue("$sha256", file.Sha256);
        command.Parameters.AddWithValue("$size", file.Size);
        command.Parameters.AddWithValue("$lastModified", file.LastModified.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The hash of the only recorded file with this size and last-write time (ms), letting an unchanged file skip
    /// hashing. Null if none or several match.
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

    public FileRecord? Find(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Sha256, Size, LastModified FROM File WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new FileRecord(reader.GetString(0), reader.GetInt64(1), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)))
            : null;
    }
}
