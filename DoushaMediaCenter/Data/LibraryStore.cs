using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>Only changes how clients present a library (ARCHITECTURE §6).</summary>
public enum LibraryCategory
{
    Video,
    Music,
    Photo,
    Mixed,
}

/// <summary>Collection (series, box set) › Session (season, album) › Video / Image / Audio.</summary>
public enum ItemKind
{
    Collection,
    Session,
    Video,
    Image,
    Audio,
}

public enum ImageType
{
    Primary,
    Backdrop,
    Thumb,
    Logo,
    Banner,
}

/// <summary>The storages a library's files are uploaded to, by what they are.</summary>
/// <param name="Streaming">What plays through the m3u8: video with the audio tracks and subtitles in it, which cannot be apart.</param>
/// <param name="Audio">Music items.</param>
/// <param name="Subtitle">Separate subtitle and lyric files.</param>
public sealed record LibraryLocations(string? Streaming = null, string? Image = null, string? Audio = null, string? Subtitle = null);

/// <param name="ArchiveField">The metadata field its archived files are named after, see <see cref="Storages.ArchiveFields"/>. Not synced.</param>
/// <param name="NameField">The metadata field its media are shown by in the library tree. Not synced.</param>
public sealed record LibraryRecord(string Id, string Name, LibraryCategory Category, int SortOrder, string? StreamingStorageId = null,
    string? ImageStorageId = null, string? AudioStorageId = null, string? SubtitleStorageId = null, string ArchiveField = Scraping.MetaFields.Title,
    string NameField = Scraping.MetaFields.Title)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public LibraryLocations Locations => new(StreamingStorageId, ImageStorageId, AudioStorageId, SubtitleStorageId);
}

/// <param name="Type">Actor, Director, Writer, Producer, …</param>
/// <param name="Ids">Site → id, see <see cref="ScrapeStore.GetPerson"/>.</param>
public sealed record PersonInfo(string Name, string? Role, string Type, string? ImageUrl = null, IReadOnlyDictionary<string, string>? Ids = null);

/// <summary>An entry of a library. Lists and maps are never null.</summary>
public sealed record ItemRecord(
    string Id, string LibraryId, string? ParentId, ItemKind Kind, string Name, string? SortName, int SortOrder,
    string? Overview, int? Year, DateTimeOffset? PremiereDate, string? OfficialRating, double? CommunityRating,
    IReadOnlyList<string> Genres, IReadOnlyList<string> Studios, IReadOnlyList<PersonInfo> People,
    IReadOnlyDictionary<string, string> ProviderIds, DateTimeOffset DateCreated, DateTimeOffset DateModified,
    int? Number = null, string? StreamingStorageId = null, string? ArchiveFolder = null)
{
    public bool IsContainer => Kind is ItemKind.Collection or ItemKind.Session;

    /// <summary>A new item with a fresh id and no metadata; sort order and dates are set when it is created.</summary>
    public static ItemRecord New(string libraryId, string? parentId, ItemKind kind, string name) =>
        new(Guid.NewGuid().ToString(), libraryId, parentId, kind, name, null, 0, null, null, null, null, null, [], [], [],
            new Dictionary<string, string>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}

/// <summary>A file an item is made of; <see cref="LibraryStore.SourceRole"/> is the media itself.</summary>
public sealed record ItemFileRecord(string ItemId, string Role, string Sha256);

/// <param name="Side">The longest side it is scaled to; null: the highest there is.</param>
public sealed record ItemImageRecord(string ItemId, ImageType Type, int Ordinal, string Sha256, int? Side = null);

/// <summary>
/// Rows of Library, Item, ItemFile and ItemImage in resource.db: the media libraries that catalog.db is built from.
/// Every write raises <see cref="Changed"/> (on the writing thread).
/// </summary>
public sealed class LibraryStore(ResourceDatabase database)
{
    public const string SourceRole = "Source";

    /// <summary>The built-in 未分类 library; it is part of the resource.db template.</summary>
    public const string UnsortedId = "00000000-0000-4000-8000-000000000001";

    private const string LibraryColumns = "Id, Name, Category, SortOrder, StreamingStorageId, ImageStorageId, AudioStorageId, SubtitleStorageId, ArchiveField, NameField";

    private const string ItemColumns =
        "Id, LibraryId, ParentId, Kind, Name, SortName, SortOrder, Overview, Year, PremiereDate, OfficialRating, " +
        "CommunityRating, Genres, Studios, People, ProviderIds, DateCreated, DateModified, Number, StreamingStorageId, ArchiveFolder";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public event Action? Changed;

    /// <summary>Raises <see cref="Changed"/> for rows written behind the store's back (remote sync apply).</summary>
    public void NotifyExternalChange() => Changed?.Invoke();

    // Libraries

    public IReadOnlyList<LibraryRecord> ListLibraries()
    {
        using var connection = database.Open();
        using var command = Command(connection, $"SELECT {LibraryColumns} FROM Library ORDER BY SortOrder, Name");
        using var reader = command.ExecuteReader();
        var list = new List<LibraryRecord>();
        while (reader.Read())
            list.Add(ReadLibrary(reader));
        return list;
    }

    public LibraryRecord? GetLibrary(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, $"SELECT {LibraryColumns} FROM Library WHERE Id = $id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadLibrary(reader) : null;
    }

    /// <summary>Adds a library after the existing ones.</summary>
    public LibraryRecord CreateLibrary(string name, LibraryCategory category)
    {
        using var connection = database.Open();
        var order = Convert.ToInt32(Scalar(connection, "SELECT coalesce(max(SortOrder) + 1, 0) FROM Library"));
        var library = new LibraryRecord(Guid.NewGuid().ToString(), name.Trim(), category, order);
        Run(connection, "INSERT INTO Library (Id, Name, Category, SortOrder) VALUES ($id, $name, $category, $order)",
            ("$id", library.Id), ("$name", library.Name), ("$category", category.ToString()), ("$order", order));
        Changed?.Invoke();
        return library;
    }

    public void UpdateLibrary(string id, string name, LibraryCategory category)
    {
        RequireNotUnsorted(id);
        Execute("UPDATE Library SET Name = $name, Category = $category WHERE Id = $id",
            ("$id", id), ("$name", name.Trim()), ("$category", category.ToString()));
    }

    /// <summary>Where the library's files are uploaded to unless a media streams from its own; null = not set. Not synced.</summary>
    public void SetLocations(string id, LibraryLocations locations)
    {
        RequireNotUnsorted(id);
        Execute("UPDATE Library SET StreamingStorageId = $streaming, ImageStorageId = $image, AudioStorageId = $audio, SubtitleStorageId = $subtitle WHERE Id = $id",
            ("$id", id), ("$streaming", Blank(locations.Streaming)), ("$image", Blank(locations.Image)), ("$audio", Blank(locations.Audio)),
            ("$subtitle", Blank(locations.Subtitle)));
    }

    public void SetArchiveField(string id, string field)
    {
        RequireNotUnsorted(id);
        Execute("UPDATE Library SET ArchiveField = $field WHERE Id = $id", ("$id", id), ("$field", field));
    }

    public void SetNameField(string id, string field)
    {
        RequireNotUnsorted(id);
        Execute("UPDATE Library SET NameField = $field WHERE Id = $id", ("$id", id), ("$field", field));
    }

    /// <summary>The library's picture (Primary: the cover); null when it has none.</summary>
    public string? GetLibraryImage(string id, ImageType type = ImageType.Primary)
    {
        using var connection = database.Open();
        return Scalar(connection, "SELECT Sha256 FROM LibraryImage WHERE LibraryId = $id AND Type = $type ORDER BY Ordinal LIMIT 1",
            ("$id", id), ("$type", type.ToString())) as string;
    }

    /// <summary>Sets or (null) removes the library's picture. The image must have an ImageInfo row.</summary>
    public void SetLibraryImage(string id, string? sha256, ImageType type = ImageType.Primary)
    {
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            if (sha256 == null)
                Run(connection, "DELETE FROM LibraryImage WHERE LibraryId = $id AND Type = $type", ("$id", id), ("$type", type.ToString()));
            else
                Run(connection, "INSERT INTO LibraryImage (LibraryId, Type, Ordinal, Sha256) VALUES ($id, $type, 0, $sha) " +
                                "ON CONFLICT (LibraryId, Type, Ordinal) DO UPDATE SET Sha256 = excluded.Sha256",
                    ("$id", id), ("$type", type.ToString()), ("$sha", sha256));
            // LibraryImage itself is not in the ChangeLog: the library counts as changed, which uploads its picture.
            Run(connection, "UPDATE Library SET Name = Name WHERE Id = $id", ("$id", id));
            transaction.Commit();
        }
        Changed?.Invoke();
    }

    /// <summary>Where the library's media stream from; null = not set.</summary>
    public void SetLibraryStreamingStorage(string id, string? storageId) =>
        Execute("UPDATE Library SET StreamingStorageId = $storage WHERE Id = $id", ("$storage", Blank(storageId)), ("$id", id));

    /// <summary>The library a file belongs to; a file in no library counts as 未分类.</summary>
    public LibraryRecord? LibraryOf(string sha256) => GetLibrary(PrimaryItemOf(sha256)?.LibraryId ?? UnsortedId);

    /// <summary>The file is in a library; 未分类 is none (see <see cref="FiledFiles"/>).</summary>
    public bool IsFiled(string sha256) => PrimaryItemOf(sha256) is { LibraryId: not UnsortedId };

    /// <summary>Deletes an empty library; one with items is refused.</summary>
    public void DeleteLibrary(string id)
    {
        RequireNotUnsorted(id);
        using (var connection = database.Open())
        {
            if (Run(connection, "DELETE FROM Library WHERE Id = $id AND NOT EXISTS (SELECT 1 FROM Item WHERE LibraryId = $id)", ("$id", id)) == 0)
            {
                if (Scalar(connection, "SELECT 1 FROM Library WHERE Id = $id", ("$id", id)) != null)
                    throw new InvalidOperationException("媒体库里还有项目，不能删除");
                return;
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Gives the libraries the order of <paramref name="ids"/>.</summary>
    public void ReorderLibraries(IReadOnlyList<string> ids)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < ids.Count; i++)
            Run(connection, "UPDATE Library SET SortOrder = $order WHERE Id = $id", ("$order", i), ("$id", ids[i]));
        transaction.Commit();
        Changed?.Invoke();
    }

    // Items

    public ItemRecord? GetItem(string id) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE Id = $id", ("$id", id)).FirstOrDefault();

    /// <summary>All items of a library (every level), in sibling order.</summary>
    public IReadOnlyList<ItemRecord> ListItems(string libraryId) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE LibraryId = $library ORDER BY SortOrder, SortName, Name", ("$library", libraryId));

    /// <summary>Items of all libraries.</summary>
    public IReadOnlyList<ItemRecord> ListAllItems() =>
        QueryItems($"SELECT {ItemColumns} FROM Item ORDER BY LibraryId, SortOrder, SortName, Name");

    /// <summary>Direct children of <paramref name="parentId"/>, or the library's top level when it is null.</summary>
    public IReadOnlyList<ItemRecord> ListChildren(string libraryId, string? parentId) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE LibraryId = $library AND ParentId IS $parent ORDER BY SortOrder, SortName, Name",
            ("$library", libraryId), ("$parent", parentId));

    /// <summary>
    /// Inserts <paramref name="item"/>. A negative sort order puts it after its siblings; dates are set to now.
    /// Returns the item as stored.
    /// </summary>
    public ItemRecord CreateItem(ItemRecord item)
    {
        using var connection = database.Open();
        var stored = Insert(connection, item);
        Changed?.Invoke();
        return stored;
    }

    /// <summary>
    /// Inserts several items (parents before children) and their source files in one transaction. A file that goes
    /// into a library, or into a 媒体 of 未分类, leaves the items it had in 未分类 in the same transaction.
    /// </summary>
    public IReadOnlyList<ItemRecord> CreateItems(IReadOnlyList<(ItemRecord Item, string? SourceSha256)> items)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var stored = new List<ItemRecord>();
        foreach (var (item, source) in items)
        {
            var row = Insert(connection, item);
            if (source != null)
            {
                if (item.LibraryId != UnsortedId || item.ParentId != null)
                    Run(connection, "DELETE FROM Item WHERE LibraryId = $unsorted AND Id IN (SELECT ItemId FROM ItemFile WHERE Sha256 = $sha)",
                        ("$unsorted", UnsortedId), ("$sha", source));
                SetFile(connection, row.Id, SourceRole, source);
            }
            stored.Add(row);
        }
        transaction.Commit();
        Changed?.Invoke();
        return stored;
    }

    /// <summary>
    /// Makes sure the file is in some item: when it is in none, a video is created in 未分类 (same rule as a finished
    /// transcode). Returns true when it was created.
    /// </summary>
    public bool EnsureUnsorted(string sha256, string fileName)
    {
        bool created;
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            created = Scalar(connection, "SELECT 1 FROM ItemFile WHERE Sha256 = $sha", ("$sha", sha256)) == null;
            if (created)
                TranscodeStore.AdoptUnsorted(connection, sha256, fileName, Now());
            transaction.Commit();
        }
        if (created)
            Changed?.Invoke();
        return created;
    }

    /// <summary>
    /// Removes the file's video from 未分类 when nothing is left behind it: no job, no transcoded stream and no archive.
    /// </summary>
    public void DropUnsorted(string sha256) =>
        Execute("DELETE FROM Item WHERE LibraryId = $unsorted AND Id IN (SELECT ItemId FROM ItemFile WHERE Role = $role AND Sha256 = $sha) " +
                "AND NOT EXISTS (SELECT 1 FROM TranscodeJob WHERE Sha256 = $sha) " +
                "AND EXISTS (SELECT 1 FROM File WHERE Sha256 = $sha AND OutputId IS NULL AND ArchivePath IS NULL)",
            ("$unsorted", UnsortedId), ("$role", SourceRole), ("$sha", sha256));

    /// <summary>Deletes the items made from the file, in every library, and the 媒体 and 分组 that are empty after that.</summary>
    public void DeleteItemsOf(string sha256)
    {
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var item in Strings(connection, "SELECT ItemId FROM ItemFile WHERE Role = $role AND Sha256 = $sha", ("$role", SourceRole), ("$sha", sha256)))
            {
                string? next = item;
                do
                {
                    var id = next;
                    next = Scalar(connection, "SELECT ParentId FROM Item WHERE Id = $id", ("$id", id)) as string;
                    Run(connection, "DELETE FROM Item WHERE Id = $id", ("$id", id));
                }
                while (next != null && Scalar(connection, "SELECT 1 FROM Item WHERE ParentId = $id LIMIT 1", ("$id", next)) == null);
            }
            transaction.Commit();
        }
        Changed?.Invoke();
    }

    /// <summary>The source files of these items and everything under them that no other item uses.</summary>
    public IReadOnlyList<string> FilesOnlyIn(IEnumerable<string> itemIds)
    {
        var children = ListAllItems().Where(i => i.ParentId != null).ToLookup(i => i.ParentId!, i => i.Id);
        var ids = new HashSet<string>();
        var open = new Stack<string>(itemIds);
        while (open.TryPop(out var id))
        {
            if (ids.Add(id))
                foreach (var child in children[id])
                    open.Push(child);
        }
        return ListFiles().Where(f => f.Role == SourceRole).GroupBy(f => f.Sha256)
            .Where(g => g.All(f => ids.Contains(f.ItemId))).Select(g => g.Key).ToList();
    }

    /// <summary>
    /// The file has no stream and no archive any more; their objects are queued for deletion. The old output stays recorded
    /// as retired, with its VMAF.
    /// </summary>
    public void DeleteContent(string sha256)
    {
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            var now = Now();
            Run(connection, "INSERT INTO PendingPurge (StorageId, Target, IsPrefix, Reason, NotBefore) " +
                            "SELECT o.StorageId, o.Prefix, 1, 'deleted', $now FROM File f JOIN TranscodeOutput o ON o.Id = f.OutputId " +
                            "WHERE f.Sha256 = $sha AND o.StorageId IS NOT NULL AND o.Prefix <> ''", ("$sha", sha256), ("$now", now));
            Run(connection, "INSERT INTO PendingPurge (StorageId, Target, IsPrefix, Reason, NotBefore) " +
                            "SELECT ArchiveStorageId, ArchivePath, 0, 'deleted', $now FROM File " +
                            "WHERE Sha256 = $sha AND ArchiveStorageId IS NOT NULL AND ArchivePath IS NOT NULL", ("$sha", sha256), ("$now", now));
            Run(connection, "UPDATE TranscodeOutput SET Retired = 1 WHERE Id = (SELECT OutputId FROM File WHERE Sha256 = $sha)", ("$sha", sha256));
            Run(connection, "UPDATE File SET OutputId = NULL, ArchiveStorageId = NULL, ArchivePath = NULL WHERE Sha256 = $sha", ("$sha", sha256));
            transaction.Commit();
        }
        Changed?.Invoke();
    }

    /// <summary>Saves the metadata of an existing item (not its library, parent or order).</summary>
    public void UpdateItem(ItemRecord item) =>
        Execute("UPDATE Item SET Kind = $kind, Name = $name, SortName = $sortName, Overview = $overview, Year = $year, " +
                "PremiereDate = $premiere, OfficialRating = $rating, CommunityRating = $community, Genres = $genres, " +
                "Studios = $studios, People = $people, ProviderIds = $providers, DateModified = $now WHERE Id = $id",
            ("$id", item.Id), ("$kind", item.Kind.ToString()), ("$name", item.Name), ("$sortName", Blank(item.SortName)),
            ("$overview", Blank(item.Overview)), ("$year", item.Year), ("$premiere", item.PremiereDate?.ToUnixTimeMilliseconds()),
            ("$rating", Blank(item.OfficialRating)), ("$community", item.CommunityRating), ("$genres", Json(item.Genres)),
            ("$studios", Json(item.Studios)), ("$people", Json(item.People)), ("$providers", Json(item.ProviderIds)),
            ("$now", Now()));

    /// <summary>Deletes the item, its descendants and their file and image links; transcoded videos do not go back to 未分类.</summary>
    public void DeleteItem(string id)
    {
        Delete("DELETE FROM Item WHERE Id = $id", id);
    }

    /// <summary>
    /// Moves an item under another parent (null = library top level, possibly of another library) at position
    /// <paramref name="index"/> among its new siblings (past the end = last). Descendants follow it.
    /// </summary>
    public void MoveItem(string id, string libraryId, string? parentId, int index)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        if (libraryId == UnsortedId)
        {
            var kind = Scalar(connection, "SELECT Kind FROM Item WHERE Id = $id", ("$id", id)) as string;
            if (kind is not (nameof(ItemKind.Video) or nameof(ItemKind.Collection)))
                throw new InvalidOperationException("「未分类」里只能放媒体和视频");
            if (Scalar(connection, "SELECT 1 FROM Item WHERE ParentId = $id AND Kind IN ('Collection', 'Session') LIMIT 1", ("$id", id)) != null)
                throw new InvalidOperationException("有分组的媒体不能放进「未分类」");
            RequireFitsUnsorted(connection, kind, parentId);
        }
        // Refuse to move an item into itself or one of its descendants.
        for (var p = parentId; p != null; p = Scalar(connection, "SELECT ParentId FROM Item WHERE Id = $id", ("$id", p)) as string)
        {
            if (p == id)
                throw new InvalidOperationException("不能移动到自身或其子项目中");
        }
        var siblings = Strings(connection, "SELECT Id FROM Item WHERE LibraryId = $library AND ParentId IS $parent AND Id <> $id " +
                                           "ORDER BY SortOrder, SortName, Name", ("$library", libraryId), ("$parent", parentId), ("$id", id));
        siblings.Insert(Math.Clamp(index, 0, siblings.Count), id);
        Run(connection, "UPDATE Item SET ParentId = $parent, DateModified = $now WHERE Id = $id", ("$parent", parentId), ("$id", id), ("$now", Now()));
        // Descendants carry the library id too.
        Run(connection, "WITH RECURSIVE Tree (Id) AS (SELECT $id UNION ALL SELECT i.Id FROM Item i JOIN Tree t ON i.ParentId = t.Id) " +
                        "UPDATE Item SET LibraryId = $library WHERE Id IN (SELECT Id FROM Tree)", ("$id", id), ("$library", libraryId));
        for (var i = 0; i < siblings.Count; i++)
            Run(connection, "UPDATE Item SET SortOrder = $order WHERE Id = $id", ("$order", i), ("$id", siblings[i]));
        transaction.Commit();
        Changed?.Invoke();
    }

    /// <summary>Gives the listed siblings the order of <paramref name="ids"/>.</summary>
    public void ReorderItems(IReadOnlyList<string> ids)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < ids.Count; i++)
            Run(connection, "UPDATE Item SET SortOrder = $order WHERE Id = $id", ("$order", i), ("$id", ids[i]));
        transaction.Commit();
        Changed?.Invoke();
    }

    /// <summary>Sets one sort order, e.g. an episode or season number.</summary>
    public void SetSortOrder(string id, int order) =>
        Execute("UPDATE Item SET SortOrder = $order WHERE Id = $id", ("$order", order), ("$id", id));

    /// <summary>Items whose metadata came from <paramref name="provider"/> with this id (e.g. a series added before).</summary>
    public IReadOnlyList<ItemRecord> FindByProviderId(string provider, string providerId) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE json_extract(ProviderIds, '$.' || $provider) = $value",
            ("$provider", provider), ("$value", providerId));

    // Files

    public void SetFile(string itemId, string role, string sha256)
    {
        using var connection = database.Open();
        SetFile(connection, itemId, role, sha256);
        Changed?.Invoke();
    }

    /// <summary>Gives an item that has no file its source; the file leaves 未分类 as in <see cref="CreateItems"/>.</summary>
    public void AttachSource(string itemId, string sha256)
    {
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            Run(connection, "DELETE FROM Item WHERE LibraryId = $unsorted AND Id <> $id AND Id IN (SELECT ItemId FROM ItemFile WHERE Sha256 = $sha)",
                ("$unsorted", UnsortedId), ("$id", itemId), ("$sha", sha256));
            SetFile(connection, itemId, SourceRole, sha256);
            transaction.Commit();
        }
        Changed?.Invoke();
    }

    public void RemoveFile(string itemId, string role) =>
        Execute("DELETE FROM ItemFile WHERE ItemId = $id AND Role = $role", ("$id", itemId), ("$role", role));

    public IReadOnlyList<ItemFileRecord> ListFiles(string? itemId = null)
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT ItemId, Role, Sha256 FROM ItemFile" + (itemId != null ? " WHERE ItemId = $id" : ""), ("$id", itemId));
        using var reader = command.ExecuteReader();
        var list = new List<ItemFileRecord>();
        while (reader.Read())
            list.Add(new ItemFileRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return list;
    }

    /// <summary>The files some library uses; 未分类 is none, its videos still wait to be filed.</summary>
    public IReadOnlySet<string> FiledFiles()
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT DISTINCT f.Sha256 FROM ItemFile f JOIN Item i ON i.Id = f.ItemId WHERE i.LibraryId <> $unsorted",
            ("$unsorted", UnsortedId));
        using var reader = command.ExecuteReader();
        var set = new HashSet<string>();
        while (reader.Read())
            set.Add(reader.GetString(0));
        return set;
    }

    /// <summary>The source file of an item, if any.</summary>
    public string? GetSource(string itemId)
    {
        using var connection = database.Open();
        return Scalar(connection, "SELECT Sha256 FROM ItemFile WHERE ItemId = $id AND Role = $role",
            ("$id", itemId), ("$role", SourceRole)) as string;
    }

    /// <summary>Items that use this file in any role.</summary>
    public IReadOnlyList<ItemRecord> FindByFile(string sha256) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE Id IN (SELECT ItemId FROM ItemFile WHERE Sha256 = $sha)", ("$sha", sha256));

    /// <summary>The item that owns a file: libraries other than 未分类 first, then library order, then item id.</summary>
    public ItemRecord? PrimaryItemOf(string sha256) =>
        QueryItems($"SELECT {Prefixed("i")} FROM Item i JOIN ItemFile f ON f.ItemId = i.Id JOIN Library l ON l.Id = i.LibraryId " +
                   "WHERE f.Sha256 = $sha ORDER BY (i.LibraryId = $unsorted), l.SortOrder, i.Id LIMIT 1",
            ("$sha", sha256), ("$unsorted", UnsortedId)).FirstOrDefault();

    /// <summary>The item and its ancestors, nearest first (the item itself, then up to the top level).</summary>
    public IReadOnlyList<ItemRecord> Chain(string itemId)
    {
        var chain = new List<ItemRecord>();
        var seen = new HashSet<string>();
        for (var id = itemId; id != null && seen.Add(id);)
        {
            var item = GetItem(id);
            if (item == null)
                break;
            chain.Add(item);
            id = item.ParentId;
        }
        return chain;
    }

    /// <summary>1-based position of a video among the video siblings (same library and parent).</summary>
    public int PositionOf(ItemRecord item)
    {
        var siblings = QueryItems($"SELECT {ItemColumns} FROM Item WHERE LibraryId = $library AND ParentId IS $parent AND Kind = $kind " +
                                  "ORDER BY SortOrder, SortName, Name", ("$library", item.LibraryId), ("$parent", item.ParentId),
            ("$kind", nameof(ItemKind.Video)));
        var index = siblings.FindIndex(s => s.Id == item.Id);
        return index < 0 ? 1 : index + 1;
    }

    /// <summary>Videos under the item's parent, the item included.</summary>
    public int VideoCount(ItemRecord item) =>
        QueryItems($"SELECT {ItemColumns} FROM Item WHERE LibraryId = $library AND ParentId IS $parent AND Kind = $kind",
            ("$library", item.LibraryId), ("$parent", item.ParentId), ("$kind", nameof(ItemKind.Video))).Count;

    /// <summary>The streaming storage for a file: the first one set on its owning item or an ancestor, else null (use the library's).</summary>
    public string? StreamingStorageFor(string sha256)
    {
        var item = PrimaryItemOf(sha256);
        return item == null ? null : Chain(item.Id).Select(i => i.StreamingStorageId).FirstOrDefault(s => s != null);
    }

    public void SetNumber(string id, int? number) =>
        Execute("UPDATE Item SET Number = $number WHERE Id = $id", ("$number", number), ("$id", id));

    public void SetStreamingStorage(string id, string? storageId) =>
        Execute("UPDATE Item SET StreamingStorageId = $storage WHERE Id = $id", ("$storage", Blank(storageId)), ("$id", id));

    /// <summary>The folder of a media inside the archive (<see cref="Storages.ArchiveFolder"/>); null = named after the media. This computer only.</summary>
    public void SetArchiveFolder(string id, string? folder) =>
        Execute("UPDATE Item SET ArchiveFolder = $folder WHERE Id = $id", ("$folder", Blank(folder)), ("$id", id));

    // Images

    public IReadOnlyList<ItemImageRecord> ListImages(string? itemId = null)
    {
        using var connection = database.Open();
        using var command = Command(connection,
            "SELECT ItemId, Type, Ordinal, Sha256, Side FROM ItemImage" + (itemId != null ? " WHERE ItemId = $id" : "") +
            " ORDER BY ItemId, Type, Ordinal", ("$id", itemId));
        using var reader = command.ExecuteReader();
        var list = new List<ItemImageRecord>();
        while (reader.Read())
            list.Add(new ItemImageRecord(reader.GetString(0), Enum.Parse<ImageType>(reader.GetString(1)), reader.GetInt32(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4)));
        return list;
    }

    /// <summary>Sets (or replaces) the image at this type and ordinal. The image must have an ImageInfo row.</summary>
    public void SetImage(string itemId, ImageType type, int ordinal, string sha256, int? side = null) =>
        Execute("INSERT INTO ItemImage (ItemId, Type, Ordinal, Sha256, Side) VALUES ($id, $type, $ordinal, $sha, $side) " +
                "ON CONFLICT (ItemId, Type, Ordinal) DO UPDATE SET Sha256 = excluded.Sha256, Side = excluded.Side",
            ("$id", itemId), ("$type", type.ToString()), ("$ordinal", ordinal), ("$sha", sha256), ("$side", side));

    /// <summary>The pictures the user uploaded for the item, used or not, the newest last.</summary>
    public IReadOnlyList<(ImageType Type, string Sha256)> ListUploads(string itemId)
    {
        using var connection = database.Open();
        using var command = Command(connection, "SELECT Type, Sha256 FROM ItemUpload WHERE ItemId = $id ORDER BY Type, Ordinal", ("$id", itemId));
        using var reader = command.ExecuteReader();
        var list = new List<(ImageType, string)>();
        while (reader.Read())
            list.Add((Enum.Parse<ImageType>(reader.GetString(0)), reader.GetString(1)));
        return list;
    }

    public void SetUploads(string itemId, IReadOnlyList<(ImageType Type, string Sha256)> uploads)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        Run(connection, "DELETE FROM ItemUpload WHERE ItemId = $id", ("$id", itemId));
        for (var i = 0; i < uploads.Count; i++)
            Run(connection, "INSERT OR IGNORE INTO ItemUpload (ItemId, Type, Sha256, Ordinal) VALUES ($id, $type, $sha, $ordinal)",
                ("$id", itemId), ("$type", uploads[i].Type.ToString()), ("$sha", uploads[i].Sha256), ("$ordinal", i));
        transaction.Commit();
    }

    /// <summary>Adds an image after the existing ones of its type; returns its ordinal.</summary>
    public int AddImage(string itemId, ImageType type, string sha256)
    {
        using var connection = database.Open();
        var ordinal = Convert.ToInt32(Scalar(connection, "SELECT coalesce(max(Ordinal) + 1, 0) FROM ItemImage WHERE ItemId = $id AND Type = $type",
            ("$id", itemId), ("$type", type.ToString())));
        Run(connection, "INSERT INTO ItemImage (ItemId, Type, Ordinal, Sha256) VALUES ($id, $type, $ordinal, $sha)",
            ("$id", itemId), ("$type", type.ToString()), ("$ordinal", ordinal), ("$sha", sha256));
        Changed?.Invoke();
        return ordinal;
    }

    /// <summary>Removes one image; later images of the same type move up.</summary>
    public void RemoveImage(string itemId, ImageType type, int ordinal)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        Run(connection, "DELETE FROM ItemImage WHERE ItemId = $id AND Type = $type AND Ordinal = $ordinal",
            ("$id", itemId), ("$type", type.ToString()), ("$ordinal", ordinal));
        // One at a time, the lowest first: each moves into a free place.
        var rest = Strings(connection, "SELECT CAST(Ordinal AS TEXT) FROM ItemImage WHERE ItemId = $id AND Type = $type ORDER BY Ordinal",
            ("$id", itemId), ("$type", type.ToString()));
        for (var i = 0; i < rest.Count; i++)
            if (rest[i] != i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                Run(connection, "UPDATE ItemImage SET Ordinal = $new WHERE ItemId = $id AND Type = $type AND Ordinal = $old",
                    ("$id", itemId), ("$type", type.ToString()), ("$new", i), ("$old", int.Parse(rest[i], System.Globalization.CultureInfo.InvariantCulture)));
        transaction.Commit();
        Changed?.Invoke();
    }

    // Helpers

    private static ItemRecord Insert(SqliteConnection connection, ItemRecord item)
    {
        if (item.LibraryId == UnsortedId)
            RequireFitsUnsorted(connection, item.Kind.ToString(), item.ParentId);
        var order = item.SortOrder;
        if (order < 0)
            order = Convert.ToInt32(Scalar(connection, "SELECT coalesce(max(SortOrder) + 1, 0) FROM Item WHERE LibraryId = $library AND ParentId IS $parent",
                ("$library", item.LibraryId), ("$parent", item.ParentId)));
        var now = DateTimeOffset.FromUnixTimeMilliseconds(Now());
        var stored = item with { SortOrder = order, DateCreated = now, DateModified = now };
        Run(connection,
            $"INSERT INTO Item ({ItemColumns}) VALUES ($id, $library, $parent, $kind, $name, $sortName, $order, $overview, $year, " +
            "$premiere, $rating, $community, $genres, $studios, $people, $providers, $now, $now, $number, $streaming, $folder)",
            ("$id", stored.Id), ("$library", stored.LibraryId), ("$parent", stored.ParentId), ("$kind", stored.Kind.ToString()),
            ("$name", stored.Name), ("$sortName", Blank(stored.SortName)), ("$order", order), ("$overview", Blank(stored.Overview)),
            ("$year", stored.Year), ("$premiere", stored.PremiereDate?.ToUnixTimeMilliseconds()), ("$rating", Blank(stored.OfficialRating)),
            ("$community", stored.CommunityRating), ("$genres", Json(stored.Genres)), ("$studios", Json(stored.Studios)),
            ("$people", Json(stored.People)), ("$providers", Json(stored.ProviderIds)), ("$now", now.ToUnixTimeMilliseconds()),
            ("$number", stored.Number), ("$streaming", stored.StreamingStorageId), ("$folder", stored.ArchiveFolder));
        return stored;
    }

    private static void RequireNotUnsorted(string libraryId)
    {
        if (libraryId == UnsortedId)
            throw new InvalidOperationException("「未分类」不能修改或删除");
    }

    /// <summary>未分类 has no 分组: it holds videos, and 媒体 with their videos directly in them.</summary>
    private static void RequireFitsUnsorted(SqliteConnection connection, string kind, string? parentId)
    {
        if (kind == nameof(ItemKind.Session))
            throw new InvalidOperationException("「未分类」里不能有分组");
        if (parentId != null && (kind == nameof(ItemKind.Collection) ||
                                 Scalar(connection, "SELECT 1 FROM Item WHERE Id = $id AND LibraryId = $unsorted AND Kind = 'Collection'",
                                     ("$id", parentId), ("$unsorted", UnsortedId)) == null))
            throw new InvalidOperationException("「未分类」的媒体里只能直接放视频");
    }

    private static string Prefixed(string alias) => string.Join(", ", ItemColumns.Split(", ").Select(c => $"{alias}.{c}"));

    private void Delete(string sql, string id)
    {
        using (var connection = database.Open())
        {
            if (Run(connection, sql, ("$id", id)) == 0)
                return;
        }
        Changed?.Invoke();
    }

    private static void SetFile(SqliteConnection connection, string itemId, string role, string sha256) =>
        Run(connection, "INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ($id, $role, $sha) " +
                        "ON CONFLICT (ItemId, Role) DO UPDATE SET Sha256 = excluded.Sha256",
            ("$id", itemId), ("$role", role), ("$sha", sha256));

    private static LibraryRecord ReadLibrary(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1),
            Enum.TryParse<LibraryCategory>(reader.GetString(2), out var category) ? category : LibraryCategory.Mixed, reader.GetInt32(3),
            Text(reader, 4), Text(reader, 5), Text(reader, 6), Text(reader, 7), reader.GetString(8), reader.GetString(9));

    private List<ItemRecord> QueryItems(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<ItemRecord>();
        while (reader.Read())
        {
            list.Add(new ItemRecord(
                reader.GetString(0), reader.GetString(1), Text(reader, 2), Enum.Parse<ItemKind>(reader.GetString(3)), reader.GetString(4),
                Text(reader, 5), reader.GetInt32(6), Text(reader, 7), reader.IsDBNull(8) ? null : reader.GetInt32(8),
                reader.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)), Text(reader, 10),
                reader.IsDBNull(11) ? null : reader.GetDouble(11),
                FromJson<List<string>>(Text(reader, 12)) ?? [], FromJson<List<string>>(Text(reader, 13)) ?? [],
                FromJson<List<PersonInfo>>(Text(reader, 14)) ?? [], FromJson<Dictionary<string, string>>(Text(reader, 15)) ?? [],
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(16)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(17)),
                reader.IsDBNull(18) ? null : reader.GetInt32(18), Text(reader, 19), Text(reader, 20)));
        }
        return list;
    }

    /// <summary>JSON text, or NULL for an empty list or map.</summary>
    private static string? Json<T>(IReadOnlyCollection<T> values) =>
        values.Count == 0 ? null : JsonSerializer.Serialize<object>(values, JsonOptions);

    private static T? FromJson<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void Execute(string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        if (Run(connection, sql, values) > 0)
            Changed?.Invoke();
    }

    private static int Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteScalar();
    }

    private static List<string> Strings(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<string>();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string? Text(SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
}
