using System.Text.Json;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

public sealed class CatalogWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dmc-tests", Guid.NewGuid().ToString("N"));

    public CatalogWriterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static TranscodeOutputRecord Output(string sha, string fileName) => new(sha, Guid.NewGuid().ToString(),
        JsonSerializer.Serialize(new
        {
            jobId = "j", sourceSha256 = sha, durationMs = 1_234_567,
            video = new[]
            {
                new { id = "1080-h265", codec = "h265", width = 1920, height = 1080, frameRate = 23.976, bitRate = 4_800_000L,
                    peakBitRate = 9_000_000L, key = $"media/{sha}/video/1080-h265.mp4", playlistKey = $"media/{sha}/video/1080-h265.m3u8",
                    codecs = "hvc1.2.4.L120.90", size = 1 },
            },
            audio = new[]
            {
                new { trackIndex = 0, codec = "aac", channels = 2, bitRate = 192000, language = "jpn", title = (string?)null, isDefault = true,
                    key = $"media/{sha}/audio/0.mp4", playlistKey = $"media/{sha}/audio/0.m3u8", codecs = "mp4a.40.2", loudness = -16.0, size = 1 },
            },
            subtitles = new[]
            {
                new { trackIndex = 0, format = "webvtt", language = "chi", title = "简体", isDefault = false, isForced = false,
                    key = $"media/{sha}/subs/0.vtt", size = 1 },
            },
            bitrateKey = $"media/{sha}/bitrate.json",
            files = Array.Empty<object>(),
        }, ProtocolJson.Options), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), fileName);

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void Schema_matches_the_architecture_document()
    {
        var path = Path.Combine(_dir, "catalog.db");
        CatalogWriter.Write(path, [], 1, DateTimeOffset.UtcNow, null);
        using var c = Open(path);
        Assert.Equal(2L, Scalar(c, "PRAGMA user_version"));

        var expected = new Dictionary<string, string[]>
        {
            ["CatalogInfo"] = ["Key", "Value"],
            ["Library"] = ["Id", "Name", "Category", "SortOrder"],
            ["Item"] = ["Id", "LibraryId", "ParentId", "Kind", "Name", "SortName", "SortOrder", "Overview", "Year", "PremiereDate",
                "OfficialRating", "CommunityRating", "Genres", "Studios", "People", "ProviderIds", "Extra", "DateCreated", "DateModified"],
            ["Media"] = ["ItemId", "SourceSha256", "Duration", "StoragePrefix", "BitrateKey"],
            ["VideoRendition"] = ["ItemId", "RenditionId", "Codec", "Codecs", "Width", "Height", "FrameRate", "BitRate", "PeakBitRate", "Key", "PlaylistKey"],
            ["AudioTrack"] = ["ItemId", "TrackIndex", "Codec", "Codecs", "Channels", "BitRate", "Language", "Title", "IsDefault", "Key", "PlaylistKey"],
            ["SubtitleTrack"] = ["ItemId", "TrackIndex", "Format", "Language", "Title", "IsDefault", "IsForced", "Key"],
            ["Chapter"] = ["ItemId", "ChapterIndex", "Start", "Name", "ImageId"],
            ["Image"] = ["Id", "Mime", "Width", "Height", "Data"],
            ["ItemImage"] = ["ItemId", "Type", "Ordinal", "ImageId"],
            ["Trickplay"] = ["ItemId", "Width", "TileIndex", "IntervalMs", "TileColumns", "TileRows", "ImageId"],
        };
        using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
            using var reader = command.ExecuteReader();
            var tables = new List<string>();
            while (reader.Read())
                tables.Add(reader.GetString(0));
            Assert.Equal(expected.Keys.Order(), tables);
        }
        foreach (var (table, columns) in expected)
        {
            using var command = c.CreateCommand();
            command.CommandText = $"SELECT name FROM pragma_table_info('{table}') ORDER BY cid";
            using var reader = command.ExecuteReader();
            var actual = new List<string>();
            while (reader.Read())
                actual.Add(reader.GetString(0));
            Assert.Equal(columns, actual);
        }
        Assert.Equal(2L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name IN ('Item_Parent', 'Item_Library')"));
    }

    [Fact]
    public void Finished_videos_become_items_in_the_default_library_with_stable_ids()
    {
        var sha = new string('a', 64);
        var entries = CatalogWriter.EntriesFrom([Output(sha, "Movie One.mkv"), new TranscodeOutputRecord("b", "j", "{not json", DateTimeOffset.UtcNow, "bad.mkv")],
            _ => [(0, "Opening"), (90_000, null)]);
        Assert.Single(entries);

        var first = Path.Combine(_dir, "first.db");
        var second = Path.Combine(_dir, "second.db");
        CatalogWriter.Write(first, entries, 7, DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000), "https://cdn.example");
        CatalogWriter.Write(second, entries, 8, DateTimeOffset.UtcNow, null);

        using var c = Open(first);
        Assert.Equal("7", Scalar(c, "SELECT Value FROM CatalogInfo WHERE Key = 'Version'"));
        Assert.Equal("1800000000000", Scalar(c, "SELECT Value FROM CatalogInfo WHERE Key = 'GeneratedAt'"));
        Assert.Equal("https://cdn.example", Scalar(c, "SELECT Value FROM CatalogInfo WHERE Key = 'MediaBaseUrl'"));
        Assert.Equal("未分类|Video", Scalar(c, "SELECT Name || '|' || Category FROM Library"));
        Assert.Equal("Video|Movie One", Scalar(c, "SELECT Kind || '|' || Name FROM Item"));
        Assert.Equal(1234567L, Scalar(c, "SELECT Duration FROM Media"));
        Assert.Equal($"media/{sha}/", Scalar(c, "SELECT StoragePrefix FROM Media"));
        Assert.Equal("hvc1.2.4.L120.90", Scalar(c, "SELECT Codecs FROM VideoRendition WHERE RenditionId = '1080-h265'"));
        Assert.Equal("jpn", Scalar(c, "SELECT Language FROM AudioTrack"));
        Assert.Equal("webvtt", Scalar(c, "SELECT Format FROM SubtitleTrack"));
        Assert.Equal(2L, Scalar(c, "SELECT count(*) FROM Chapter"));
        Assert.Equal(0L, Scalar(c, "PRAGMA foreign_key_check") is null ? 0L : 1L);

        var itemId = (string)Scalar(c, "SELECT Id FROM Item")!;
        Assert.True(Guid.TryParse(itemId, out _));
        using var c2 = Open(second);
        Assert.Equal(itemId, Scalar(c2, "SELECT Id FROM Item"));
        Assert.Equal(Scalar(c, "SELECT Id FROM Library"), Scalar(c2, "SELECT Id FROM Library"));
    }
}
