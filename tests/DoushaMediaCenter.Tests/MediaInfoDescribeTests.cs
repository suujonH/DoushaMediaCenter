using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Tests;

public class MediaInfoDescribeTests
{
    [Fact]
    public void DescribesRecordedInfoWithoutTheFile()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        db.Execute("UPDATE MediaInfo SET Interlaced = 1, Tags = '{\"title\":\"测试\",\"comment\":\"\"}' WHERE Sha256 = $sha", ("$sha", sha));

        var rows = new MediaInfoStore(db.Database).Describe(sha, "a.mkv");
        Assert.Equal(["文件", "视频", "音频", "额外数据"], rows.Where(e => e.IsHeader).Select(e => e.Name));
        var entries = rows.Where(e => !e.IsHeader).ToDictionary(e => e.Name, e => e.Value);

        Assert.Equal("1920×1080", entries["分辨率"]);
        Assert.Equal("0:01:00", entries["时长"]);
        Assert.Equal("23.976 fps", entries["帧率"]);
        Assert.Equal("隔行", entries["扫描"]);
        Assert.Equal("测试", entries["标题"]);
        Assert.True(rows.Single(e => e.Name == "注释").IsUnset);  // editable, shown though empty
        Assert.Equal("是", entries["　默认"]);
        Assert.True(rows.Single(e => e.Name == "发行商").IsUnset);
        // Absent fixed field: name in italics; present (even empty) or with a value: normal.
        Assert.True(rows.Single(e => e.Name == "发行商").IsMissing);
        Assert.False(rows.Single(e => e.Name == "注释").IsMissing);
        Assert.False(rows.Single(e => e.Name == "标题").IsMissing);
        // Track fields follow the same rule: the fixture's audio track has neither a language nor a title tag.
        Assert.True(rows.Single(e => e.EditKey == "audio:0:language").IsMissing);
        Assert.True(rows.Single(e => e.EditKey == "audio:0:title").IsMissing);
        Assert.False(rows.Single(e => e.EditKey == "audio:0:default").IsMissing);

        db.Execute("UPDATE AudioInfo SET Language = 'und' WHERE Sha256 = $sha", ("$sha", sha));
        var und = new MediaInfoStore(db.Database).Describe(sha).Single(e => e.EditKey == "audio:0:language");
        Assert.Equal(("", false), (und.Value, und.IsMissing));
        Assert.True(rows.Single(e => e.Name == "额外数据").CanAdd);
        // Tags live under 额外数据, file facts under 文件.
        var extra = rows.SkipWhile(e => e.Name != "额外数据").ToList();
        Assert.Contains(extra, e => e.Name == "标题");
        Assert.DoesNotContain(rows, e => e.Name == "SHA-256");
        Assert.Equal("", entries["音轨 1"]);  // no language, no title
        Assert.Equal("stereo", entries["　声道"]);
        Assert.Equal("48 kHz", entries["　采样率"]);
        Assert.Equal("SDR", entries["HDR"]);
    }

    [Fact]
    public void EditsOverrideProbedValuesAndCanBeReverted()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new MediaInfoStore(db.Database);
        var edits = new MediaEditStore(db.Database);
        edits.Set(sha, new MediaField("audio", 0, "language"), "chi");
        edits.Set(sha, new MediaField("audio", 0, "default"), "0");

        var rows = store.Describe(sha);
        var language = rows.Single(e => e.EditKey == "audio:0:language");
        Assert.Equal(("chi", ""), (language.Value, language.Original));
        Assert.Equal("chi", rows.Single(e => e.Name == "音轨 1").Value);
        edits.Set(sha, new MediaField("audio", 0, "title"), "国语");
        Assert.Equal("chi - 国语", store.Describe(sha).Single(e => e.Name == "音轨 1").Value);
        edits.Set(sha, new MediaField("audio", 0, "title"), null);
        Assert.True(store.Describe(sha).Single(e => e.Name == "音轨 1").IsNotDefault);  // default edited to "0"
        Assert.False(language.IsMissing);  // set by the user
        var flag = rows.Single(e => e.EditKey == "audio:0:default");
        Assert.True(flag.IsFlagEdit);
        Assert.Equal(("否", "是"), (flag.Value, flag.Original));

        edits.Set(sha, new MediaField("file", 0, "出品年份"), "2023");
        Assert.Equal("2023", store.Describe(sha).Single(e => e.EditKey == "file:0:出品年份").Value);
        Assert.Equal("publisher", MediaInfoStore.TagKey("发行商"));
        var tagRows = store.Describe(sha);
        Assert.True(tagRows.Single(e => e.EditKey == "file:0:出品年份").Removable);
        Assert.False(tagRows.Single(e => e.EditKey == "file:0:title").Removable);
        Assert.True(tagRows.Single(e => e.Name == "额外数据").CanClear);
        edits.Set(sha, new MediaField("file", 0, "出品年份"), "");
        Assert.DoesNotContain(store.Describe(sha), e => e.EditKey == "file:0:出品年份");
        edits.Set(sha, new MediaField("file", 0, "title"), "");
        Assert.Contains(store.Describe(sha), e => e.EditKey == "file:0:title");

        edits.Set(sha, new MediaField("audio", 0, "language"), null);
        Assert.False(store.Describe(sha).Single(e => e.EditKey == "audio:0:language").IsEdited);
    }

    [Fact]
    public void PublishedTracksUseTheEdits()
    {
        var manifest = new Manifest("j", "s", 1000, [], [new ManifestAudio(0, "aac", 2, 128000, "und", null, false, "k", "p", null)],
            [new ManifestSubtitle(0, "webvtt", null, null, false, false, "k")], null);
        var entry = new CatalogEntry("s", "clip", manifest, DateTimeOffset.UnixEpoch, []);
        var edited = CatalogWriter.ApplyEdits(entry, new Dictionary<MediaField, string>
        {
            [new MediaField("audio", 0, "language")] = "chi",
            [new MediaField("audio", 0, "title")] = "国语",
            [new MediaField("audio", 0, "default")] = "1",
            [new MediaField("subtitle", 0, "language")] = "eng",
            [new MediaField("file", 0, "title")] = "封神第一部",
        });
        Assert.Equal(("chi", "国语", true), (edited.Manifest.Audio![0].Language, edited.Manifest.Audio[0].Title, edited.Manifest.Audio[0].IsDefault));
        Assert.Equal("eng", edited.Manifest.Subtitles![0].Language);
        Assert.Equal("封神第一部", edited.Name);
    }

    [Fact]
    public void PublisherAndUserTagsArePublished()
    {
        var manifest = new Manifest("j", "s", 1000, [], [], [], null);
        var entry = new CatalogEntry("s", "clip", manifest, DateTimeOffset.UnixEpoch, []);
        var probed = new Dictionary<string, string> { ["publisher"] = "华夏", ["encoder"] = "x" };
        var edits = new Dictionary<MediaField, string>
        {
            [new MediaField("file", 0, "title")] = "封神",
            [new MediaField("file", 0, "出品年份")] = "2023",
            [new MediaField("file", 0, "artist")] = "",
        };
        var published = CatalogWriter.ApplyEdits(entry, edits, probed);
        Assert.Equal([new CatalogField("发行商", "华夏"), new CatalogField("出品年份", "2023")], published.Extra);

        edits[new MediaField("file", 0, "publisher")] = "";
        Assert.DoesNotContain(CatalogWriter.ApplyEdits(entry, edits, probed).Extra, f => f.Name == "发行商");

        var path = Path.Combine(Path.GetTempPath(), $"catalog-{Guid.NewGuid():N}.db");
        try
        {
            CatalogWriter.Write(path, [published], 1, DateTimeOffset.UnixEpoch, null);
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Studios, Extra FROM Item";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(0));
            Assert.Contains("\"出品年份\"", reader.GetString(1));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SubtitleTracksFoldLikeAudio()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        db.Execute("INSERT INTO SubtitleInfo (Sha256, TrackIndex, Format, IsDefault, IsForced, IsHearingImpaired, Language, Tags) " +
                   "VALUES ($sha, 0, 'subrip', 1, 0, 0, 'chi', '{\"title\":\"简体\"}')", ("$sha", sha));
        var rows = new MediaInfoStore(db.Database).Describe(sha);
        var head = rows.Single(e => e.Name == "字幕 1");
        var names = rows.Where(e => e.IsHeader).Select(e => e.Name).ToList();
        Assert.Equal(names.IndexOf("音频") + 1, names.IndexOf("字幕"));  // its own group, after 音频
        Assert.Equal(("chi - 简体", true), (head.Value, head.IsGroupHead));
        Assert.Equal((false, false), (head.IsNotDefault, head.IsForced));  // default, not forced
        var details = rows.Where(e => e.Group == head.Group && !e.IsGroupHead).Select(e => (e.Name, e.Value)).ToList();
        Assert.Equal([("　格式", "subrip"), ("　语言", "chi"), ("　标题", "简体"), ("　默认", "是"), ("　强制", "否"), ("　听障", "否")], details);
    }

    [Fact]
    public void OutputSettingsAreCheckedAndTracksCanBeLeftOut()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var store = new MediaInfoStore(db.Database);
        var edits = new MediaEditStore(db.Database);
        edits.Set(sha, new MediaField("video", 0, "resolution"), "1280×720");
        edits.Set(sha, new MediaField("video", 0, "codec"), "av1");
        edits.Set(sha, new MediaField("audio", 0, "channels"), "5.1");
        var rows = store.Describe(sha);
        Assert.Null(rows.Single(e => e.Name == "分辨率").Warning);
        Assert.NotNull(rows.Single(e => e.Name == "编码" && e.Group == null).Warning);
        Assert.Equal("不会增加声道，原为 2", rows.Single(e => e.Name == "　声道").Warning);
        Assert.True(rows.Single(e => e.Name == "音轨 1").IsKept);

        edits.Set(sha, new MediaField("audio", 0, "keep"), "0");
        rows = store.Describe(sha);
        Assert.All(rows.Where(e => e.Group != null), e => Assert.True(e.IsDropped));
        Assert.Null(rows.Single(e => e.Name == "　声道").Warning);  // a left-out track is not checked
    }

    [Fact]
    public void WarnsAboutWhatTheOutputCannotKeep()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        db.Execute("INSERT INTO SubtitleInfo (Sha256, TrackIndex, Format, IsDefault, IsForced, IsHearingImpaired) " +
                   "VALUES ($sha, 0, 'VobSub', 0, 0, 0), ($sha, 1, 'SRT', 0, 0, 0)", ("$sha", sha));
        var store = new MediaInfoStore(db.Database);
        var formats = store.Describe(sha).Where(e => e.Name == "　格式").ToList();
        Assert.NotNull(formats[0].Warning);  // a picture format the transcode skips
        Assert.Null(formats[1].Warning);

        var forced = store.Describe(sha).Single(e => e.EditKey == "audio:0:forced");
        Assert.True(forced.IsMissing);  // analyzed before IsForced was recorded
        new MediaEditStore(db.Database).Set(sha, new MediaField("audio", 0, "forced"), "1");
        rowsForced();
        void rowsForced()
        {
            var rows = store.Describe(sha);
            Assert.NotNull(rows.Single(e => e.EditKey == "audio:0:forced").Warning);  // HLS has no forced audio
            Assert.True(rows.Single(e => e.Name == "音轨 1").IsForced);
        }
    }

    [Fact]
    public void PreviewShowsTheFileAsItIsAndEditsNothing()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        new MediaEditStore(db.Database).Set(sha, new MediaField("audio", 0, "language"), "chi");
        new MediaEditStore(db.Database).Set(sha, new MediaField("audio", 0, "keep"), "0");
        var rows = new MediaInfoStore(db.Database).Describe(sha, preview: true);
        Assert.All(rows, e => Assert.False(e.IsEditable || e.CanDrop || e.CanAdd || e.IsDropped));
        Assert.Equal("", rows.Single(e => e.Name == "音轨 1").Value);  // the edit to chi is not shown
        Assert.True(rows.Single(e => e.Name == "发行商").IsMissing);  // grey italic, as the file has none
    }

    [Fact]
    public void ChaptersHaveTheirOwnSection()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        using (var c = db.Database.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO Chapter (Sha256, ChapterIndex, Start, Tags) VALUES ($s, 0, 0, '{\"title\":\"片头\"}'), ($s, 1, 3723000, NULL)";
            cmd.Parameters.AddWithValue("$s", sha);
            cmd.ExecuteNonQuery();
        }
        var rows = new MediaInfoStore(db.Database).Describe(sha, preview: true).ToList();
        var header = rows.FindIndex(e => e.IsHeader && e.Name == "章节");
        Assert.True(header > rows.FindIndex(e => e.IsHeader && e.Name == "音频"));
        Assert.Equal(("0:00:00", "片头"), (rows[header + 1].Name, rows[header + 1].Value));
        Assert.Equal(("1:02:03", ""), (rows[header + 2].Name, rows[header + 2].Value));
        Assert.True(rows[header + 2].IsMissing);  // untitled: grey italic, like other missing fields
        Assert.True(rows[header + 1].InSection);

        var editable = new MediaInfoStore(db.Database).Describe(sha, "a.mkv", DescribeMode.Metadata,
            new Dictionary<MediaField, string?> { [new MediaField("chapter", 1, "title")] = "新标题" });
        Assert.Equal("chapter:0:title", editable.Single(e => e.Name == "0:00:00").EditKey);
        Assert.Equal("新标题", editable.Single(e => e.Name == "1:02:03").Value);
    }

    [Fact]
    public void MetadataModeIgnoresStoredEditsAndAppliesPending()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        new MediaEditStore(db.Database).Set(sha, new MediaField("audio", 0, "language"), "chi");
        new MediaEditStore(db.Database).Set(sha, new MediaField("audio", 0, "keep"), "0");
        var store = new MediaInfoStore(db.Database);

        var rows = store.Describe(sha, "a.mkv", DescribeMode.Metadata);
        Assert.Equal("", rows.Single(e => e.EditKey == "audio:0:language").Value);  // stored edit not applied
        Assert.All(rows, e => Assert.False(e.CanDrop || e.IsDropped || e.HasWarning));

        var pending = new Dictionary<MediaField, string?>
        {
            [new MediaField("audio", 0, "language")] = "jpn",
            [new MediaField("audio", 0, "default")] = "0",
            [new MediaField("file", 0, "title")] = "新标题",
            [new MediaField("video", 0, "codec")] = "av1",  // not a metadata field: ignored
        };
        rows = store.Describe(sha, "a.mkv", DescribeMode.Metadata, pending);
        var language = rows.Single(e => e.EditKey == "audio:0:language");
        Assert.Equal(("jpn", "", true), (language.Value, language.Original, language.IsEdited));
        Assert.Equal("jpn", rows.Single(e => e.Name == "音轨 1").Value);
        Assert.True(rows.Single(e => e.Name == "音轨 1").IsNotDefault);
        Assert.Equal("新标题", rows.Single(e => e.EditKey == "file:0:title").Value);
        Assert.NotEqual("av1", rows.Single(e => e.Name == "编码" && e.Group == null).Value);
    }

    [Fact]
    public void OutputSettingsAreReadOnlyInMetadataMode()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var rows = new MediaInfoStore(db.Database).Describe(sha, "a.mkv", DescribeMode.Metadata);
        foreach (var name in new[] { "编码", "分辨率", "码率", "　声道", "　采样率" })
            Assert.All(rows.Where(e => e.Name == name), e => Assert.False(e.IsEditable));
        Assert.True(rows.Single(e => e.EditKey == "video:0:language").IsEditable);
        Assert.True(rows.Single(e => e.EditKey == "audio:0:default").IsFlagEdit);
        Assert.True(rows.Single(e => e.EditKey == "file:0:title").IsEditable);
        Assert.True(rows.Single(e => e.Name == "额外数据").CanAdd);
    }

    [Fact]
    public void HeadersFoldTheirRows()
    {
        using var db = new TestDatabase();
        var sha = db.AddVideo();
        var rows = new MediaInfoStore(db.Database).Describe(sha, "a.mkv");
        var headers = rows.Where(e => e.IsHeader).ToList();
        Assert.All(headers, h =>
        {
            Assert.True(h.IsFoldHeader);
            Assert.True(h.Section!.IsExpanded);  // open by default
        });
        var video = headers.Single(h => h.Name == "视频").Section;
        Assert.Equal("分辨率", rows.Single(e => e.Section == video && e.Name == "分辨率").Name);
        var track = rows.Single(e => e.Name == "音轨 1");
        Assert.Equal(("section:音频", false), (track.Section!.Key, track.Group!.IsExpanded));  // tracks start folded
        Assert.Equal("文件", rows.First(e => e.Section == headers[0].Section).Name);
    }

    [Fact]
    public void UnknownFileHasNoRows()
    {
        using var db = new TestDatabase();
        Assert.Empty(new MediaInfoStore(db.Database).Describe("00"));
    }
}
