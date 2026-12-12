namespace DoushaMediaCenter.Data;

/// <summary>
/// Rows of ImageUpload (local only): which scaled images were already uploaded to a streaming storage.
/// Side is the longest edge in pixels (1280 or 2560).
/// </summary>
public sealed class ImageUploadStore(ResourceDatabase database)
{
    public bool Has(string sha256, int side, string storageId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM ImageUpload WHERE Sha256 = $sha256 AND Side = $side AND StorageId = $storageId";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.Parameters.AddWithValue("$side", side);
        command.Parameters.AddWithValue("$storageId", storageId);
        return command.ExecuteScalar() is not null;
    }

    public void Mark(string sha256, int side, string storageId, string mime, int width, int height)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO ImageUpload (Sha256, Side, StorageId, Mime, Width, Height, UploadedAt) " +
            "VALUES ($sha256, $side, $storageId, $mime, $width, $height, $uploadedAt) " +
            "ON CONFLICT (Sha256, Side, StorageId) DO UPDATE SET Mime = excluded.Mime, Width = excluded.Width, " +
            "Height = excluded.Height, UploadedAt = excluded.UploadedAt";
        command.Parameters.AddWithValue("$sha256", sha256);
        command.Parameters.AddWithValue("$side", side);
        command.Parameters.AddWithValue("$storageId", storageId);
        command.Parameters.AddWithValue("$mime", mime);
        command.Parameters.AddWithValue("$width", width);
        command.Parameters.AddWithValue("$height", height);
        command.Parameters.AddWithValue("$uploadedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }
}
