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

    /// <summary>True if a row has this size and last-write time; a cheap "already recorded" check before hashing.</summary>
    public bool Exists(long size, DateTimeOffset lastModified)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM File WHERE Size = $size AND LastModified = $lastModified LIMIT 1";
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$lastModified", lastModified.ToUnixTimeMilliseconds());
        return command.ExecuteScalar() != null;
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
