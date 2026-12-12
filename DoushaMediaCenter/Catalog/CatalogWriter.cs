using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Catalog;

// Manifest as uploaded by the worker (ARCHITECTURE §4); only what the catalog needs.
public sealed record Manifest(string? JobId, string SourceSha256, long DurationMs, List<ManifestVideo>? Video,
    List<ManifestAudio>? Audio, List<ManifestSubtitle>? Subtitles, string? BitrateKey);

public sealed record ManifestVideo(string Id, string Codec, int Width, int Height, double FrameRate, long BitRate,
    long PeakBitRate, string Key, string PlaylistKey, string? Codecs);

public sealed record ManifestAudio(int TrackIndex, string Codec, int Channels, long BitRate, string? Language, string? Title,
    bool IsDefault, string Key, string PlaylistKey, string? Codecs);

public sealed record ManifestSubtitle(int TrackIndex, string Format, string? Language, string? Title, bool IsDefault,
    bool IsForced, string Key);

/// <summary>One finished video for the catalog.</summary>
public sealed record CatalogEntry(string Sha256, string Name, Manifest Manifest, DateTimeOffset Created,
    IReadOnlyList<(long Start, string? Title)> Chapters)
{
    /// <summary>File tags shown on the item (Item.Extra): 发行商 and what the user set in 额外数据.</summary>
    public IReadOnlyList<CatalogField> Extra { get; init; } = [];

    /// <summary>Storage prefix of the output (Media.StoragePrefix); empty means the legacy <c>media/&lt;sha&gt;/</c>.</summary>
    public string Prefix { get; init; } = "";
}

/// <summary>One Item.Extra entry: display name and value.</summary>
public sealed record CatalogField(string Name, string Value);

/// <summary>
/// Creates catalog.db (ARCHITECTURE §6), the backend's read-only database. Unlike resource.db this file is made by code.
/// Ids are derived from content hashes so they stay the same across publishes (the backend keys play state on them).
/// </summary>
public static class CatalogWriter
{
    public const int SchemaVersion = 2;

    public const string DefaultLibraryName = "未分类";

    /// <summary>The §6 schema, statement for statement.</summary>
    public const string Schema = """
        CREATE TABLE CatalogInfo (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL) WITHOUT ROWID;

        CREATE TABLE Library (
            Id        TEXT    NOT NULL PRIMARY KEY,
            Name      TEXT    NOT NULL,
            Category  TEXT    NOT NULL,
            SortOrder INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;

        CREATE TABLE Item (
            Id           TEXT    NOT NULL PRIMARY KEY,
            LibraryId    TEXT    NOT NULL REFERENCES Library (Id) ON DELETE CASCADE,
            ParentId     TEXT    REFERENCES Item (Id) ON DELETE CASCADE,
            Kind         TEXT    NOT NULL,
            Name         TEXT    NOT NULL,
            SortName     TEXT,
            SortOrder    INTEGER NOT NULL DEFAULT 0,
            Overview     TEXT,
            Year         INTEGER,
            PremiereDate INTEGER,
            OfficialRating TEXT,
            CommunityRating REAL,
            Genres       TEXT,
            Studios      TEXT,
            People       TEXT,
            ProviderIds  TEXT,
            Extra        TEXT,
            DateCreated  INTEGER NOT NULL,
            DateModified INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX Item_Parent ON Item (ParentId, SortOrder);
        CREATE INDEX Item_Library ON Item (LibraryId, SortOrder);

        CREATE TABLE Media (
            ItemId         TEXT    NOT NULL PRIMARY KEY REFERENCES Item (Id) ON DELETE CASCADE,
            SourceSha256   TEXT    NOT NULL,
            Duration       INTEGER NOT NULL,
            StoragePrefix  TEXT    NOT NULL,
            BitrateKey     TEXT
        ) WITHOUT ROWID;

        CREATE TABLE VideoRendition (
            ItemId      TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            RenditionId TEXT    NOT NULL,
            Codec       TEXT    NOT NULL,
            Codecs      TEXT    NOT NULL,
            Width       INTEGER NOT NULL,
            Height      INTEGER NOT NULL,
            FrameRate   REAL    NOT NULL,
            BitRate     INTEGER NOT NULL,
            PeakBitRate INTEGER NOT NULL,
            Key         TEXT    NOT NULL,
            PlaylistKey TEXT    NOT NULL,
            PRIMARY KEY (ItemId, RenditionId)
        ) WITHOUT ROWID;

        CREATE TABLE AudioTrack (
            ItemId      TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            TrackIndex  INTEGER NOT NULL,
            Codec       TEXT    NOT NULL,
            Codecs      TEXT    NOT NULL,
            Channels    INTEGER NOT NULL,
            BitRate     INTEGER NOT NULL,
            Language    TEXT,
            Title       TEXT,
            IsDefault   INTEGER NOT NULL,
            Key         TEXT    NOT NULL,
            PlaylistKey TEXT    NOT NULL,
            PRIMARY KEY (ItemId, TrackIndex)
        ) WITHOUT ROWID;

        CREATE TABLE SubtitleTrack (
            ItemId     TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            TrackIndex INTEGER NOT NULL,
            Format     TEXT    NOT NULL,
            Language   TEXT,
            Title      TEXT,
            IsDefault  INTEGER NOT NULL,
            IsForced   INTEGER NOT NULL,
            Key        TEXT    NOT NULL,
            PRIMARY KEY (ItemId, TrackIndex)
        ) WITHOUT ROWID;

        CREATE TABLE Chapter (
            ItemId       TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            ChapterIndex INTEGER NOT NULL,
            Start        INTEGER NOT NULL,
            Name         TEXT,
            ImageId      TEXT    REFERENCES Image (Id) ON DELETE SET NULL,
            PRIMARY KEY (ItemId, ChapterIndex)
        ) WITHOUT ROWID;

        CREATE TABLE Image (
            Id     TEXT    NOT NULL PRIMARY KEY,
            Mime   TEXT    NOT NULL,
            Width  INTEGER NOT NULL,
            Height INTEGER NOT NULL,
            Data   BLOB    NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE ItemImage (
            ItemId    TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            Type      TEXT    NOT NULL,
            Ordinal   INTEGER NOT NULL DEFAULT 0,
            ImageId   TEXT    NOT NULL REFERENCES Image (Id),
            PRIMARY KEY (ItemId, Type, Ordinal)
        ) WITHOUT ROWID;

        CREATE TABLE Trickplay (
            ItemId     TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
            Width      INTEGER NOT NULL,
            TileIndex  INTEGER NOT NULL,
            IntervalMs INTEGER NOT NULL,
            TileColumns INTEGER NOT NULL,
            TileRows   INTEGER NOT NULL,
            ImageId    TEXT    NOT NULL REFERENCES Image (Id),
            PRIMARY KEY (ItemId, Width, TileIndex)
        ) WITHOUT ROWID;
        """;

    /// <summary>Finished outputs as catalog entries; outputs whose manifest cannot be read are skipped.</summary>
    public static List<CatalogEntry> EntriesFrom(IEnumerable<TranscodeOutputRecord> outputs,
        Func<string, IReadOnlyList<(long Start, string? Title)>> chapters, Action<string>? warn = null)
    {
        var entries = new List<CatalogEntry>();
        foreach (var output in outputs)
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<Manifest>(output.Manifest, ProtocolJson.Options)
                               ?? throw new JsonException("empty manifest");
                entries.Add(new CatalogEntry(output.Sha256, Path.GetFileNameWithoutExtension(output.FileName),
                    manifest with { SourceSha256 = output.Sha256 }, output.CompletedAt, chapters(output.Sha256))
                {
                    Prefix = string.IsNullOrEmpty(output.Prefix) ? StorageKeys.LegacyMediaPrefix(output.Sha256) : output.Prefix,
                });
            }
            catch (JsonException e)
            {
                warn?.Invoke($"Skipped unreadable manifest of {output.FileName}: {e.Message}");
            }
        }
        return entries;
    }

    /// <summary>
    /// Applies the user's metadata edits (MediaEdit) to an entry: track language/title/default, the file title as
    /// the name used when the video is in no library, and the file tags: 发行商 (edited, else probed) and every other
    /// tag the user set (not title, not deleted) go into Extra, which clients do not show (kept for later processing).
    /// </summary>
    public static CatalogEntry ApplyEdits(CatalogEntry entry, IReadOnlyDictionary<Data.MediaField, string> edits,
        IReadOnlyDictionary<string, string>? probedTags = null)
    {
        var tags = new List<CatalogField>();
        var publisher = edits.TryGetValue(new Data.MediaField("file", 0, "publisher"), out var p) ? p
            : probedTags?.GetValueOrDefault("publisher")?.Trim();
        if (!string.IsNullOrEmpty(publisher))
            tags.Add(new CatalogField(Data.MediaInfoStore.TagName("publisher"), publisher));
        foreach (var (field, value) in edits.Where(e => e.Key.Stream == "file").OrderBy(e => e.Key.Field, StringComparer.Ordinal))
        {
            if (value.Length > 0 && !string.Equals(field.Field, "title", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(field.Field, "publisher", StringComparison.OrdinalIgnoreCase))
                tags.Add(new CatalogField(Data.MediaInfoStore.TagName(field.Field), value));
        }
        entry = entry with { Extra = tags };
        if (edits.Count == 0)
            return entry;
        string? Get(string stream, int track, string field) =>
            edits.TryGetValue(new Data.MediaField(stream, track, field), out var v) ? v : null;
        static string? OrNull(string value) => value.Length == 0 ? null : value;
        var m = entry.Manifest;
        var audio = m.Audio?.Select(a => a with
        {
            Language = Get("audio", a.TrackIndex, "language") is { } l ? OrNull(l) : a.Language,
            Title = Get("audio", a.TrackIndex, "title") is { } t ? OrNull(t) : a.Title,
            IsDefault = Get("audio", a.TrackIndex, "default") is { } d ? d == "1" : a.IsDefault,
        }).ToList();
        var subtitles = m.Subtitles?.Select(s => s with
        {
            Language = Get("subtitle", s.TrackIndex, "language") is { } l ? OrNull(l) : s.Language,
            Title = Get("subtitle", s.TrackIndex, "title") is { } t ? OrNull(t) : s.Title,
            IsDefault = Get("subtitle", s.TrackIndex, "default") is { } d ? d == "1" : s.IsDefault,
            IsForced = Get("subtitle", s.TrackIndex, "forced") is { } f ? f == "1" : s.IsForced,
        }).ToList();
        return entry with
        {
            Name = Get("file", 0, "title") is { Length: > 0 } title ? title : entry.Name,
            Manifest = m with { Audio = audio, Subtitles = subtitles },
        };
    }

    /// <summary>
    /// Writes a new catalog.db at <paramref name="path"/> (replacing it); written to a temp file first. Items of
    /// <paramref name="libraries"/> are written when playable (videos and audio with a finished transcode, images
    /// whose picture is in the cache, containers holding any of those); finished videos used by no item go into
    /// the library "未分类".
    /// </summary>
    public static void Write(string path, IReadOnlyList<CatalogEntry> entries, long version, DateTimeOffset generatedAt, string? mediaBaseUrl,
        CatalogLibraries? libraries = null)
    {
        libraries ??= CatalogLibraries.Empty;
        var temp = path + ".tmp";
        File.Delete(temp);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = temp,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false, // release the file at once: it is uploaded and moved right after
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            Run(connection, Schema);
            Run(connection, $"PRAGMA user_version = {SchemaVersion}");
            using (var transaction = connection.BeginTransaction())
            {
                Run(connection, "INSERT INTO CatalogInfo (Key, Value) VALUES ('Version', $v), ('GeneratedAt', $g)",
                    ("$v", version.ToString()), ("$g", generatedAt.ToUnixTimeMilliseconds().ToString()));
                if (!string.IsNullOrWhiteSpace(mediaBaseUrl))
                    Run(connection, "INSERT INTO CatalogInfo (Key, Value) VALUES ('MediaBaseUrl', $u)", ("$u", mediaBaseUrl.Trim()));

                new LibraryWriter(connection, entries, libraries).Write();

                var used = libraries.Files.Select(f => f.Sha256).ToHashSet();
                var unclassified = entries.Where(e => !used.Contains(e.Sha256)).ToList();
                if (unclassified.Count > 0)
                {
                    // 未分类 is a normal (seeded) library, written by LibraryWriter only while it holds something; add the
                    // row when it was not written, so the catalog never holds two of them.
                    var libraryId = LibraryStore.UnsortedId;
                    using var exists = connection.CreateCommand();
                    exists.CommandText = "SELECT 1 FROM Library WHERE Id = $id";
                    exists.Parameters.AddWithValue("$id", libraryId);
                    if (exists.ExecuteScalar() == null)
                    {
                        var seeded = libraries.Libraries.FirstOrDefault(l => l.Id == libraryId);
                        var libraryOrder = seeded?.SortOrder
                            ?? (libraries.Libraries.Count == 0 ? 0 : libraries.Libraries.Max(l => l.SortOrder) + 1);
                        Run(connection, "INSERT INTO Library (Id, Name, Category, SortOrder) VALUES ($id, $name, 'Video', $order)",
                            ("$id", libraryId), ("$name", DefaultLibraryName), ("$order", libraryOrder));
                    }
                    var order = 0;
                    foreach (var entry in unclassified.OrderBy(e => e.Name, StringComparer.CurrentCulture))
                        WriteItem(connection, libraryId, entry, order++);
                }
                transaction.Commit();
            }
            Run(connection, "VACUUM");
        }
        File.Move(temp, path, overwrite: true);
    }

    private static void WriteItem(SqliteConnection connection, string libraryId, CatalogEntry entry, int order)
    {
        var itemId = StableId("item", entry.Sha256);
        var created = entry.Created.ToUnixTimeMilliseconds();
        Run(connection,
            "INSERT INTO Item (Id, LibraryId, ParentId, Kind, Name, SortName, SortOrder, Extra, DateCreated, DateModified) " +
            "VALUES ($id, $library, NULL, 'Video', $name, $sort, $order, $extra, $created, $created)",
            ("$id", itemId), ("$library", libraryId), ("$name", entry.Name), ("$sort", entry.Name.ToLowerInvariant()),
            ("$order", order), ("$extra", LibraryWriter.Json(entry.Extra)),
            ("$created", created));
        WriteMedia(connection, itemId, entry);
    }

    /// <summary>Media, renditions, tracks and chapters of one playable item.</summary>
    internal static void WriteMedia(SqliteConnection connection, string itemId, CatalogEntry entry)
    {
        var m = entry.Manifest;
        Run(connection, "INSERT INTO Media (ItemId, SourceSha256, Duration, StoragePrefix, BitrateKey) VALUES ($id, $sha, $duration, $prefix, $bitrate)",
            ("$id", itemId), ("$sha", entry.Sha256), ("$duration", m.DurationMs), ("$prefix", entry.Prefix.Length > 0 ? entry.Prefix : StorageKeys.LegacyMediaPrefix(entry.Sha256)),
            ("$bitrate", m.BitrateKey));

        foreach (var v in m.Video ?? [])
        {
            Run(connection,
                "INSERT INTO VideoRendition (ItemId, RenditionId, Codec, Codecs, Width, Height, FrameRate, BitRate, PeakBitRate, Key, PlaylistKey) " +
                "VALUES ($id, $rendition, $codec, $codecs, $w, $h, $fps, $bitrate, $peak, $key, $playlist)",
                ("$id", itemId), ("$rendition", v.Id), ("$codec", v.Codec), ("$codecs", v.Codecs ?? DefaultCodecs(v.Codec)),
                ("$w", v.Width), ("$h", v.Height), ("$fps", v.FrameRate), ("$bitrate", v.BitRate), ("$peak", Math.Max(v.PeakBitRate, v.BitRate)),
                ("$key", v.Key), ("$playlist", v.PlaylistKey));
        }
        foreach (var a in m.Audio ?? [])
        {
            Run(connection,
                "INSERT INTO AudioTrack (ItemId, TrackIndex, Codec, Codecs, Channels, BitRate, Language, Title, IsDefault, Key, PlaylistKey) " +
                "VALUES ($id, $track, $codec, $codecs, $channels, $bitrate, $lang, $title, $default, $key, $playlist)",
                ("$id", itemId), ("$track", a.TrackIndex), ("$codec", a.Codec), ("$codecs", a.Codecs ?? DefaultCodecs(a.Codec)),
                ("$channels", a.Channels), ("$bitrate", a.BitRate), ("$lang", a.Language), ("$title", a.Title),
                ("$default", a.IsDefault ? 1 : 0), ("$key", a.Key), ("$playlist", a.PlaylistKey));
        }
        foreach (var s in m.Subtitles ?? [])
        {
            Run(connection,
                "INSERT INTO SubtitleTrack (ItemId, TrackIndex, Format, Language, Title, IsDefault, IsForced, Key) " +
                "VALUES ($id, $track, $format, $lang, $title, $default, $forced, $key)",
                ("$id", itemId), ("$track", s.TrackIndex), ("$format", s.Format), ("$lang", s.Language), ("$title", s.Title),
                ("$default", s.IsDefault ? 1 : 0), ("$forced", s.IsForced ? 1 : 0), ("$key", s.Key));
        }
        var index = 0;
        foreach (var (start, title) in entry.Chapters)
        {
            Run(connection, "INSERT INTO Chapter (ItemId, ChapterIndex, Start, Name, ImageId) VALUES ($id, $index, $start, $name, NULL)",
                ("$id", itemId), ("$index", index++), ("$start", start), ("$name", title));
        }
    }

    /// <summary>A UUID-formatted id derived from a kind and a key, the same on every publish.</summary>
    public static string StableId(string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"dousha:{kind}:{key}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5-style marker
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true).ToString();
    }

    private static string DefaultCodecs(string codec) => codec switch
    {
        "h264" => "avc1.640028",
        "h265" => "hvc1.2.4.L120.90",
        "aac" => "mp4a.40.2",
        _ => codec,
    };

    internal static void Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
