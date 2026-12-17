using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Sync;

/// <summary>
/// Uploads scaled copies of the pictures in use (of items, library covers, image items) to the image location of their
/// library (<c>images/&lt;sha256&gt;/&lt;side&gt;</c>); a picture used by two libraries may go to two storages. Nothing is
/// deleted when a location changes. Upload failures propagate; the next sync retries.
/// </summary>
/// <param name="scaledRoot">Where the scaled copies are kept; null = beside the image cache.</param>
[SupportedOSPlatform("windows")]
public sealed class ImagePublisher(ResourceDatabase database, StorageStore storages, Func<StorageRecord, IStorageClient> factory,
    Func<string, byte[]?> readImage, string? scaledRoot = null) : ISyncImages
{
    public const string CacheControl = "public, max-age=31536000, immutable";

    private static int _warnedNoStorage;

    private readonly ImageUploadStore _uploads = new(database);
    private readonly LibraryStore _library = new(database);
    private readonly ScaledImages _scaled = new(readImage, scaledRoot);

    /// <param name="Library">Id of the library that uses the picture; "" when unknown: the default location.</param>
    private readonly record struct Need(string Sha, int Side, string Library);

    public static string Key(string sha256, int side) => $"images/{sha256}/{side}";

    public Task EnsureForChangesAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct) => EnsureAsync(needs =>
    {
        foreach (var change in changes)
            if (change.Op == "U" && change.Row is { } row)
                Collect(needs, change.Table, row);
    }, ct);

    public Task EnsureForRowsAsync(string table, IReadOnlyList<JsonObject> rows, CancellationToken ct) => EnsureAsync(needs =>
    {
        foreach (var row in rows)
            Collect(needs, table, row);
    }, ct);

    public Task EnsureAllAsync(CancellationToken ct) => EnsureAsync(needs => InUse(needs), ct);

    private Task EnsureAsync(Action<HashSet<Need>> collect, CancellationToken ct)
    {
        var needs = new HashSet<Need>();
        collect(needs);
        return UploadAsync(needs, ct);
    }

    private void Collect(HashSet<Need> needs, string table, JsonObject row)
    {
        switch (table)
        {
            case "ItemImage":
                if (Text(row, "Sha256") is { } image)
                    needs.Add(new(image, ImageScaler.ItemImageSide, LibraryOf(Text(row, "ItemId"))));
                // The size it is wanted in stays on this computer, so the row does not have it.
                if (Text(row, "ItemId") is { } owner)
                    InUse(needs, "i.Id = $id", owner);
                break;
            case "ItemFile":
                if (Text(row, "Role") == LibraryStore.SourceRole && Text(row, "Sha256") is { } sha && Text(row, "ItemId") is { } itemId
                    && _library.GetItem(itemId) is { Kind: ItemKind.Image } item)
                    AddPhoto(needs, sha, item.LibraryId);
                break;
            // An item may have moved to a library with another image location, and a library may have got another one.
            case "Item":
                if (Text(row, "Id") is { } id)
                    InUse(needs, "i.Id = $id", id);
                break;
            case "Library":
                if (Text(row, "Id") is { } library)
                    InUse(needs, "i.LibraryId = $id", library, covers: true);
                break;
        }
    }

    /// <summary>The pictures in use, of all libraries or of the items and the library that fit.</summary>
    private void InUse(HashSet<Need> needs, string items = "1", string? id = null, bool covers = false)
    {
        using var connection = database.Open();
        foreach (var (sha, library) in Pairs(connection, $"SELECT m.Sha256, i.LibraryId FROM ItemImage m JOIN Item i ON i.Id = m.ItemId WHERE {items}", id))
            needs.Add(new(sha, ImageScaler.ItemImageSide, library));
        // In the size chosen for it, unless that is the same picture again.
        foreach (var type in Enum.GetValues<ImageType>())
            foreach (var side in ImageSizes.Of(type).Where(s => s != ImageScaler.ItemImageSide))
                foreach (var (sha, library) in Pairs(connection,
                             "SELECT m.Sha256, i.LibraryId FROM ItemImage m JOIN Item i ON i.Id = m.ItemId JOIN ImageInfo f ON f.Sha256 = m.Sha256 " +
                             $"WHERE m.Type = '{type}' AND coalesce(m.Side, {ImageSizes.Of(type)[0]}) = {side} AND max(f.Width, f.Height) > {Math.Min(side, ImageScaler.ItemImageSide)} AND {items}", id))
                    needs.Add(new(sha, side, library));
        foreach (var (sha, library) in Pairs(connection,
                     "SELECT f.Sha256, i.LibraryId FROM ItemFile f JOIN Item i ON i.Id = f.ItemId " +
                     $"WHERE f.Role = 'Source' AND i.Kind = 'Image' AND {items}", id))
            AddPhoto(needs, sha, library);
        if (id == null || covers)
            foreach (var (sha, library) in Pairs(connection, "SELECT Sha256, LibraryId FROM LibraryImage WHERE $id IS NULL OR LibraryId = $id", id))
                needs.Add(new(sha, ImageScaler.ItemImageSide, library));
    }

    private static void AddPhoto(HashSet<Need> needs, string sha, string library)
    {
        needs.Add(new(sha, ImageScaler.ItemImageSide, library));
        needs.Add(new(sha, ImageScaler.PhotoSide, library));
    }

    private static List<(string Sha, string Library)> Pairs(SqliteConnection connection, string sql, string? id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var result = new List<(string, string)>();
        while (reader.Read())
            result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }

    private string LibraryOf(string? itemId) => itemId == null ? "" : _library.GetItem(itemId)?.LibraryId ?? "";

    private static string? Text(JsonObject row, string name) =>
        row[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private async Task UploadAsync(HashSet<Need> needs, CancellationToken ct)
    {
        // What is in 未分类 stays local; moving the item to a library changes its row, which brings its pictures here again.
        needs.RemoveWhere(n => n.Library == LibraryStore.UnsortedId);
        if (needs.Count == 0)
            return;
        var targets = needs.Select(n => n.Library).Distinct()
            .ToDictionary(l => l, l => StreamingTarget.ForLibrary(storages, l.Length == 0 ? null : _library.GetLibrary(l), x => x.Image));
        if (targets.Values.Any(t => t == null) && Interlocked.Exchange(ref _warnedNoStorage, 1) == 0)
            Log.Warning("Sync", "有媒体库没有可用的图片存储，图片未上传");

        var clients = new Dictionary<string, IStorageClient>();
        try
        {
            foreach (var (sha, side, storage) in needs.Where(n => targets[n.Library] != null)
                         .Select(n => (n.Sha, n.Side, Storage: targets[n.Library]!)).DistinctBy(n => (n.Sha, n.Side, n.Storage.Id))
                         .OrderBy(n => n.Sha, StringComparer.Ordinal).ThenBy(n => n.Side))
            {
                ct.ThrowIfCancellationRequested();
                if (_uploads.Has(sha, side, storage.Id))
                    continue;
                if (_scaled.Get(sha, side, out var missing) is not { } scaled)
                {
                    if (missing)
                        Log.Warning("Sync", $"图片 {sha} 不在本地缓存，跳过");
                    continue;
                }
                if (!clients.TryGetValue(storage.Id, out var client))
                    clients[storage.Id] = client = factory(storage);
                await client.PutBytesAsync(Key(sha, side), scaled.Data, scaled.Mime, CacheControl, ct);
                _uploads.Mark(sha, side, storage.Id, scaled.Mime, scaled.Width, scaled.Height);
            }
        }
        finally
        {
            foreach (var client in clients.Values)
                client.Dispose();
        }
    }
}
