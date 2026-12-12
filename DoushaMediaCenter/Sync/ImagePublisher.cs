using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Sync;

/// <summary>
/// Uploads scaled copies of the pictures referenced by synced rows to the default streaming storage
/// (<c>images/&lt;sha256&gt;/&lt;side&gt;</c>) so the remote backend can serve them. Upload failures propagate;
/// the next sync retries.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ImagePublisher(ResourceDatabase database, StorageStore storages, Func<StorageRecord, IStorageClient> factory,
    Func<string, byte[]?> readImage) : ISyncImages
{
    public const string CacheControl = "public, max-age=31536000, immutable";

    private static int _warnedNoStorage;

    private readonly ImageUploadStore _uploads = new(database);

    public static string Key(string sha256, int side) => $"images/{sha256}/{side}";

    public Task EnsureForChangesAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct)
    {
        var needs = new HashSet<(string Sha, int Side)>();
        foreach (var change in changes)
            if (change.Op == "U" && change.Row is { } row)
                Collect(needs, change.Table, row);
        return UploadAsync(needs, ct);
    }

    public Task EnsureForRowsAsync(string table, IReadOnlyList<JsonObject> rows, CancellationToken ct)
    {
        var needs = new HashSet<(string Sha, int Side)>();
        foreach (var row in rows)
            Collect(needs, table, row);
        return UploadAsync(needs, ct);
    }

    public Task EnsureAllAsync(CancellationToken ct)
    {
        var needs = new HashSet<(string Sha, int Side)>();
        using (var connection = database.Open())
        {
            foreach (var sha in Strings(connection, "SELECT Sha256 FROM ItemImage"))
                needs.Add((sha, ImageScaler.ItemImageSide));
            foreach (var sha in Strings(connection,
                         "SELECT f.Sha256 FROM ItemFile f JOIN Item i ON i.Id = f.ItemId WHERE f.Role = 'Source' AND i.Kind = 'Image'"))
                AddPhoto(needs, sha);
        }
        return UploadAsync(needs, ct);
    }

    private void Collect(HashSet<(string Sha, int Side)> needs, string table, JsonObject row)
    {
        switch (table)
        {
            case "ItemImage":
                if (Text(row, "Sha256") is { } image)
                    needs.Add((image, ImageScaler.ItemImageSide));
                break;
            case "ItemFile":
                if (Text(row, "Role") == "Source" && Text(row, "Sha256") is { } sha && Text(row, "ItemId") is { } itemId
                    && ScalarText("SELECT Kind FROM Item WHERE Id = $id", itemId) == "Image")
                    AddPhoto(needs, sha);
                break;
            case "Item":
                if (Text(row, "Kind") == "Image" && Text(row, "Id") is { } id
                    && ScalarText("SELECT Sha256 FROM ItemFile WHERE ItemId = $id AND Role = 'Source'", id) is { } source)
                    AddPhoto(needs, source);
                break;
        }
    }

    private static void AddPhoto(HashSet<(string Sha, int Side)> needs, string sha)
    {
        needs.Add((sha, ImageScaler.ItemImageSide));
        needs.Add((sha, ImageScaler.PhotoSide));
    }

    private static string? Text(JsonObject row, string name) =>
        row[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private string? ScalarText(string sql, string id)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string;
    }

    private static List<string> Strings(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(reader.GetString(0));
        return result;
    }

    private async Task UploadAsync(HashSet<(string Sha, int Side)> needs, CancellationToken ct)
    {
        if (needs.Count == 0)
            return;
        if (storages.DefaultStreaming is not { } storage)
        {
            if (Interlocked.Exchange(ref _warnedNoStorage, 1) == 0)
                Log.Warning("Sync", "未设置默认流媒体存储，图片未上传");
            return;
        }

        IStorageClient? client = null;
        try
        {
            foreach (var (sha, side) in needs.OrderBy(n => n.Sha, StringComparer.Ordinal).ThenBy(n => n.Side))
            {
                ct.ThrowIfCancellationRequested();
                if (_uploads.Has(sha, side, storage.Id))
                    continue;
                if (readImage(sha) is not { } bytes)
                {
                    Log.Warning("Sync", $"图片 {sha} 不在本地缓存，跳过");
                    continue;
                }
                if (ImageScaler.Scale(bytes, side) is not { } scaled)
                    continue;
                client ??= factory(storage);
                await client.PutBytesAsync(Key(sha, side), scaled.Data, scaled.Mime, CacheControl, ct);
                _uploads.Mark(sha, side, storage.Id, scaled.Mime, scaled.Width, scaled.Height);
            }
        }
        finally
        {
            client?.Dispose();
        }
    }
}
