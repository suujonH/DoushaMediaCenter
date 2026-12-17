using System.Security.Cryptography;
using System.Text.Json;
using DoushaMediaCenter.Data;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Catalog;

/// <summary>The media libraries of resource.db as input for catalog.db; <see cref="ReadImage"/> returns image bytes by SHA-256.</summary>
public sealed record CatalogLibraries(
    IReadOnlyList<LibraryRecord> Libraries,
    IReadOnlyList<ItemRecord> Items,
    IReadOnlyList<ItemFileRecord> Files,
    IReadOnlyList<ItemImageRecord> Images,
    Func<string, byte[]?> ReadImage)
{
    public static CatalogLibraries Empty { get; } = new([], [], [], [], _ => null);
}

/// <summary>Writes libraries and items (with media and downscaled images) into an open catalog.db transaction.</summary>
internal sealed class LibraryWriter(SqliteConnection connection, IReadOnlyList<CatalogEntry> entries, CatalogLibraries source)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Dictionary<string, CatalogEntry> _entries = entries.GroupBy(e => e.Sha256).ToDictionary(g => g.Key, g => g.First());
    private readonly Dictionary<string, string> _sources = source.Files.Where(f => f.Role == LibraryStore.SourceRole)
        .GroupBy(f => f.ItemId).ToDictionary(g => g.Key, g => g.First().Sha256);
    // (source sha, max side) → catalog image id, or null when unreadable.
    private readonly Dictionary<(string, int), string?> _written = [];

    public void Write()
    {
        var libraries = source.Libraries.Select(l => l.Id).ToHashSet();
        var items = source.Items.Where(i => libraries.Contains(i.LibraryId)).ToList();
        var children = items.ToLookup(i => i.ParentId);
        var kept = new HashSet<string>();
        foreach (var root in children[null])
            Keep(root, children, kept);

        // 「未分类」 is only published while it holds something playable.
        var unsortedUsed = items.Any(i => i.LibraryId == LibraryStore.UnsortedId && kept.Contains(i.Id));
        foreach (var library in source.Libraries.Where(l => l.Id != LibraryStore.UnsortedId || unsortedUsed))
        {
            CatalogWriter.Run(connection, "INSERT INTO Library (Id, Name, Category, SortOrder) VALUES ($id, $name, $category, $order)",
                ("$id", library.Id), ("$name", library.Name), ("$category", library.Category.ToString()), ("$order", library.SortOrder));
        }

        // Parents before children (foreign keys), siblings in order.
        var queue = new Queue<ItemRecord>(children[null].Where(i => kept.Contains(i.Id)));
        while (queue.TryDequeue(out var item))
        {
            WriteItem(item);
            foreach (var child in children[item.Id].Where(c => kept.Contains(c.Id)))
                queue.Enqueue(child);
        }
    }

    /// <summary>True if the item is playable or contains something that is; records the kept ids.</summary>
    private bool Keep(ItemRecord item, ILookup<string?, ItemRecord> children, HashSet<string> kept)
    {
        var any = false;
        foreach (var child in children[item.Id])
            any |= Keep(child, children, kept);
        var playable = item.Kind switch
        {
            ItemKind.Video or ItemKind.Audio => _sources.TryGetValue(item.Id, out var sha) && _entries.ContainsKey(sha),
            ItemKind.Image => _sources.TryGetValue(item.Id, out var sha) && ImageId(sha, ImageScaler.PhotoSide) != null,
            _ => any,
        };
        if (playable)
            kept.Add(item.Id);
        return playable;
    }

    private void WriteItem(ItemRecord item)
    {
        // A playable item also carries its file's tags (Extra).
        var file = item.Kind is ItemKind.Video or ItemKind.Audio && _sources.TryGetValue(item.Id, out var sha)
            && _entries.TryGetValue(sha, out var e) ? e : null;
        CatalogWriter.Run(connection,
            "INSERT INTO Item (Id, LibraryId, ParentId, Kind, Name, SortName, SortOrder, Overview, Year, PremiereDate, OfficialRating, " +
            "CommunityRating, Genres, Studios, People, ProviderIds, Extra, DateCreated, DateModified) VALUES ($id, $library, $parent, $kind, " +
            "$name, $sortName, $order, $overview, $year, $premiere, $rating, $community, $genres, $studios, $people, $providers, $extra, $created, $modified)",
            ("$id", item.Id), ("$library", item.LibraryId), ("$parent", item.ParentId), ("$kind", item.Kind.ToString()), ("$name", item.Name),
            ("$sortName", item.SortName ?? item.Name.ToLowerInvariant()), ("$order", item.SortOrder), ("$overview", item.Overview),
            ("$year", item.Year), ("$premiere", item.PremiereDate?.ToUnixTimeMilliseconds()), ("$rating", item.OfficialRating),
            ("$community", item.CommunityRating), ("$genres", Json(item.Genres)), ("$studios", Json(item.Studios)),
            ("$people", Json(item.People)), ("$providers", Json(item.ProviderIds)), ("$extra", Json(file?.Extra ?? [])),
            ("$created", item.DateCreated.ToUnixTimeMilliseconds()), ("$modified", item.DateModified.ToUnixTimeMilliseconds()));

        if (item.Kind is ItemKind.Video or ItemKind.Audio && _entries.TryGetValue(_sources[item.Id], out var entry))
            CatalogWriter.WriteMedia(connection, item.Id, entry);

        var images = source.Images.Where(i => i.ItemId == item.Id).ToList();
        foreach (var image in images.OrderBy(i => i.Type).ThenBy(i => i.Ordinal))
        {
            if (ImageId(image.Sha256, ImageSizes.SideOf(image.Type, image.Side)) is { } id)
                LinkImage(item.Id, image.Type, image.Ordinal, id);
        }
        // A picture item shows itself unless a poster was chosen for it.
        if (item.Kind == ItemKind.Image && images.All(i => i.Type != ImageType.Primary) &&
            ImageId(_sources[item.Id], ImageScaler.PhotoSide) is { } own)
            LinkImage(item.Id, ImageType.Primary, 0, own);
    }

    private void LinkImage(string itemId, ImageType type, int ordinal, string imageId) =>
        CatalogWriter.Run(connection, "INSERT OR IGNORE INTO ItemImage (ItemId, Type, Ordinal, ImageId) VALUES ($item, $type, $ordinal, $image)",
            ("$item", itemId), ("$type", type.ToString()), ("$ordinal", ordinal), ("$image", imageId));

    /// <summary>Scales and stores an image once; returns its catalog id (sha256 of the stored bytes) or null.</summary>
    private string? ImageId(string sha256, int maxSide)
    {
        if (_written.TryGetValue((sha256, maxSide), out var known))
            return known;
        string? id = null;
        if (source.ReadImage(sha256) is { } bytes && ImageScaler.Scale(bytes, maxSide) is { } scaled)
        {
            id = Convert.ToHexStringLower(SHA256.HashData(scaled.Data));
            CatalogWriter.Run(connection, "INSERT OR IGNORE INTO Image (Id, Mime, Width, Height, Data) VALUES ($id, $mime, $w, $h, $data)",
                ("$id", id), ("$mime", scaled.Mime), ("$w", scaled.Width), ("$h", scaled.Height), ("$data", scaled.Data));
        }
        _written[(sha256, maxSide)] = id;
        return id;
    }

    internal static string? Json<T>(IReadOnlyCollection<T> values) => values.Count == 0 ? null : JsonSerializer.Serialize<object>(values, JsonOptions);
}
