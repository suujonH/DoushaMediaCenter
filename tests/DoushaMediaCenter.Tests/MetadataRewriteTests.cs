using System.Diagnostics;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Tests;

[Collection(TranscodeStatics.Name)]
public sealed class MetadataRewriteTests
{
    private static long Count(TestDatabase db, string sql)
    {
        using var connection = db.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    [Fact]
    public void Rekey_moves_rows_keeps_output_edits_and_drops_applied_ones()
    {
        using var db = new TestDatabase();
        var old = db.AddVideo();
        var child = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()) + Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, 1, 0, 'image/png', 0)", ("$sha", child));
        db.Execute("INSERT INTO FileDerivation (Parent, Child, Kind) VALUES ($p, $c, 'Extract')", ("$p", old), ("$c", child));
        db.Execute("INSERT INTO Library (Id, Name, Category) VALUES ('l', 'L', 'Movie')");
        db.Execute("INSERT INTO Item (Id, LibraryId, Kind, Name, DateCreated, DateModified) VALUES ('i', 'l', 'Movie', 'M', 0, 0)");
        db.Execute("INSERT INTO ItemFile (ItemId, Role, Sha256) VALUES ('i', 'Video', $sha)", ("$sha", old));
        foreach (var (stream, track, field, value) in new[]
                 {
                     ("audio", 0, "language", "jpn"), ("file", 0, "publisher", "x"),  // metadata: written into the file
                     ("audio", 0, "bitrate", "96"), ("video", 0, "codec", "av1"),     // output settings: stay
                 })
        {
            db.Execute("INSERT INTO MediaEdit (Sha256, Stream, TrackIndex, Field, Value) VALUES ($sha, $s, $t, $f, $v)",
                ("$sha", old), ("$s", stream), ("$t", track), ("$f", field), ("$v", value));
        }
        var store = new TranscodeStore(db.Database);
        store.Add("running", old, "a.ts", @"C:\x\a.ts", "p", "{}", JobState.Pending);
        db.Execute("UPDATE TranscodeJob SET State = 'Failed', Error = 'e', Attempts = 2, FinishedAt = 5 WHERE Id = 'running'");

        var newSha = new string('a', 64);
        FileRekey.Run(db.Database, old, new FileRecord(newSha, 2000, DateTimeOffset.UnixEpoch, "video/x-matroska"), @"C:\x\a.mkv", "a.mkv",
            [new MediaField("audio", 0, "language"), new MediaField("file", 0, "publisher")]);

        Assert.Equal(0, Count(db, $"SELECT count(*) FROM File WHERE Sha256 = '{old}'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM File WHERE Sha256 = '{newSha}' AND Imported = 1 AND LocalPath = 'C:\\x\\a.mkv'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM MediaInfo WHERE Sha256 = '{newSha}'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM AudioInfo WHERE Sha256 = '{newSha}'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM FileDerivation WHERE Parent = '{newSha}' AND Child = '{child}'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM ItemFile WHERE Sha256 = '{newSha}'"));
        Assert.Equal(["bitrate", "codec"], new MediaEditStore(db.Database).Load(newSha).Keys.Select(k => k.Field).Order());
        Assert.Empty(new MediaEditStore(db.Database).Load(old));

        var job = store.Get("running")!;
        Assert.Equal((newSha, "a.mkv", @"C:\x\a.mkv", JobState.Pending, 0, null, null), (job.Sha256, job.FileName, job.SourcePath, job.State, job.Attempts, job.Error, job.FinishedAt));

        using var connection = db.Database.Open();
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA foreign_key_check";
        using var reader = check.ExecuteReader();
        Assert.False(reader.Read());
    }

    [Fact]
    public void Rekey_that_breaks_a_foreign_key_is_rolled_back()
    {
        using var db = new TestDatabase();
        var old = db.AddVideo();
        db.Execute("INSERT INTO MediaEdit (Sha256, Stream, TrackIndex, Field, Value) VALUES ($sha, 'file', 0, 'title', 't')", ("$sha", old));
        // A File row with this hash already exists: the insert fails and nothing changes.
        var other = db.AddVideo();
        Assert.ThrowsAny<SqliteException>(() => FileRekey.Run(db.Database, old, new FileRecord(other, 1, DateTimeOffset.UnixEpoch, "video/mp4"), null, "x.mp4", []));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM MediaEdit WHERE Sha256 = '{old}'"));
    }

    /// <summary>A service with a local archive storage that already holds a copy of the clip (as the archive stage leaves it).</summary>
    private static (TranscodeService Service, TestStorages Storages, (string Key, string Path) Archived, StorageRecord Archive) SetUpArchive(
        TestDatabase db, JsonSettings<PipelineSettings> pipeline, string sha, string clip)
    {
        var storages = new TestStorages(db);
        var archive = storages.AddLocalArchive();
        var tasks = new TaskCenter();
        var service = new TranscodeService(db.Database, pipeline, tasks, new FileRegistry(db.Database, tasks), storages.Store)
        {
            StorageFactory = storages.Create,
        };
        var files = new FileStore(db.Database);
        var key = $"未分类/{files.GetUid(sha)}{Path.GetExtension(clip)}";
        var path = Path.Combine(storages.ArchiveRoot, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(clip, path);
        files.SetArchive(sha, archive.Id, key);
        return (service, storages, (key, path), archive);
    }

    [Fact]
    public async Task Ts_is_remuxed_to_mkv_with_changed_language_title_and_default()
    {
        using var db = new TestDatabase();
        var drop = Path.Combine(db.Directory, "drop");
        Directory.CreateDirectory(drop);
        var clip = Path.Combine(drop, "clip.ts");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2:sample_rate=48000", "-f", "lavfi", "-i", "sine=frequency=220:duration=2:sample_rate=48000",
                "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-disposition:a:0", "default", "-disposition:a:1", "0", clip))
            return;  // no ffmpeg on this machine

        var sha = await Archive.HashAsync(clip, (_, _, _) => { }, CancellationToken.None);
        var probe = await Ffprobe.ProbeAsync(clip, CancellationToken.None);
        Assert.NotNull(probe?.Video);
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/mp2t', 1)",
            ("$sha", sha), ("$size", new FileInfo(clip).Length));
        new MediaInfoStore(db.Database).Replace(sha, probe! with
        {
            Video = probe.Video! with { BitRate = 1_234_000, Rotation = 0, IsVariableFrameRate = false, IsInterlaced = false },
            Audio = probe.Audio.Select(a => a with { BitRate = 99_000 + a.TrackIndex, Duration = 2000, ChannelLayout = "mono" }).ToList(),
        });
        LocalPaths.Remember(sha, clip);

        var pipeline = new JsonSettings<PipelineSettings>($"rewrite-test-{Guid.NewGuid():N}.json");
        var (service, storages, oldArchive, archiveRecord) = SetUpArchive(db, pipeline, sha, clip);
        service.Store.Add("job", sha, "clip.ts", clip, pipeline.Value.FindPreset(null).Name, "{}", JobState.Pending);
        var edits = new MediaEditStore(db.Database);
        foreach (var key in new[] { "audio:1:language", "audio:0:bitrate" })
            edits.Set(sha, MediaField.Parse(key), "x");

        var recycled = new List<string>();
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = path =>
        {
            recycled.Add(path);
            File.Delete(path);
        };
        string newSha;
        try
        {
            newSha = await service.SaveMetadataAsync(sha, new Dictionary<string, string?>
            {
                ["audio:1:language"] = "jpn", ["audio:1:title"] = "日语", ["audio:0:default"] = "0", ["audio:1:default"] = "1",
                ["file:0:publisher"] = "测试社", ["audio:0:language"] = null, ["audio:0:bitrate"] = "64",
            });
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        var mkv = Path.Combine(drop, "clip.mkv");
        Assert.NotEqual(sha, newSha);
        Assert.True(File.Exists(mkv));
        Assert.Equal([clip], recycled);
        Assert.False(File.Exists(clip));
        Assert.False(File.Exists(mkv + ".part"));
        Assert.Equal(newSha, await Archive.HashAsync(mkv, (_, _, _) => { }, CancellationToken.None));

        var rewritten = await Ffprobe.ProbeAsync(mkv, CancellationToken.None);
        Assert.NotNull(rewritten);
        Assert.Equal(["eng", "jpn"], rewritten!.Audio.Select(a => a.Language));
        Assert.Equal([false, true], rewritten.Audio.Select(a => a.IsDefault));
        Assert.Equal("日语", rewritten.Audio[1].Tags?["title"]);
        Assert.Equal("测试社", rewritten.Video!.Tags?["publisher"]);

        // Archive: the new copy is there (same name, new extension), the old one is gone, and the DB points at the new one.
        var uid = new FileStore(db.Database).GetUid(newSha)!;
        var newKey = Path.ChangeExtension(oldArchive.Key, ".mkv");
        Assert.Equal($"未分类/{uid}.mkv", newKey);
        Assert.False(File.Exists(oldArchive.Path));
        Assert.True(File.Exists(Path.Combine(storages.ArchiveRoot, newKey)));
        Assert.Equal(new FileArchive(archiveRecord.Id, newKey), new FileStore(db.Database).GetArchive(newSha));

        // Database: re-keyed, re-probed (bit rates kept), edits split, job awaiting confirmation again.
        Assert.Equal(0, Count(db, $"SELECT count(*) FROM File WHERE Sha256 = '{sha}'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM File WHERE Sha256 = '{newSha}' AND Mime = 'video/x-matroska'"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM MediaInfo WHERE Sha256 = '{newSha}' AND Container LIKE 'matroska%' AND BitRate = 1234000"));
        Assert.Equal(2, Count(db, $"SELECT count(*) FROM AudioInfo WHERE Sha256 = '{newSha}' AND BitRate >= 99000 AND Duration = 2000"));
        Assert.Equal(1, Count(db, $"SELECT count(*) FROM AudioInfo WHERE Sha256 = '{newSha}' AND TrackIndex = 1 AND Language = 'jpn' AND IsDefault = 1"));
        Assert.Equal(["bitrate"], new MediaEditStore(db.Database).Load(newSha).Keys.Select(k => k.Field));
        var job = service.Store.Get("job")!;
        Assert.Equal((newSha, "clip.mkv", mkv, JobState.Pending), (job.Sha256, job.FileName, job.SourcePath, job.State));
        Assert.Equal(mkv, LocalPaths.Find(newSha));
    }

    [Theory]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task Deleting_properties_clears_every_tag_in_local_and_archive(string extension)
    {
        using var db = new TestDatabase();
        var drop = Path.Combine(db.Directory, "drop");
        Directory.CreateDirectory(drop);
        var clip = Path.Combine(drop, $"tags.{extension}");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
                "-f", "lavfi", "-i", "sine=duration=2", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                "-metadata", "title=私人标题", "-metadata", "artist=某人", "-metadata", "comment=备注", "-metadata", "date=2023", clip))
            return;

        var sha = await Archive.HashAsync(clip, (_, _, _) => { }, CancellationToken.None);
        db.Execute("INSERT INTO File (Sha256, Size, LastModified, Mime, Imported) VALUES ($sha, $size, 0, 'video/x-matroska', 1)",
            ("$sha", sha), ("$size", new FileInfo(clip).Length));
        var probe = (await Ffprobe.ProbeAsync(clip, CancellationToken.None))!;
        new MediaInfoStore(db.Database).Replace(sha, probe with
        {
            Video = probe.Video! with { BitRate = 1_000_000, Rotation = 0, IsVariableFrameRate = false, IsInterlaced = false },
            Audio = probe.Audio.Select(a => a with { BitRate = 99_000, Duration = 2000, ChannelLayout = "mono" }).ToList(),
        });
        LocalPaths.Remember(sha, clip);
        var pipeline = new JsonSettings<PipelineSettings>($"rewrite-test-{Guid.NewGuid():N}.json");
        var (service, storages, oldArchive, archiveRecord) = SetUpArchive(db, pipeline, sha, clip);
        service.Store.Add("job", sha, Path.GetFileName(clip), clip, pipeline.Value.FindPreset(null).Name, "{}", JobState.Pending);
        Assert.Equal(["artist", "comment", "date", "title"], service.FileTagsToDelete(sha).Select(t => t.Key).Order());

        var reports = new List<(double Done, string Text)>();
        var previous = TranscodeService.RecycleFile;
        TranscodeService.RecycleFile = File.Delete;
        string newSha;
        try
        {
            newSha = await service.DeleteFileTagsAsync(sha, new SyncProgress(reports.Add));
        }
        finally
        {
            TranscodeService.RecycleFile = previous;
        }

        Assert.NotEqual(sha, newSha);
        Assert.Empty(service.FileTagsToDelete(newSha));  // re-probed: nothing left
        // The extension is unchanged, so the archive object is overwritten in place and the DB keeps the key.
        Assert.Equal(new FileArchive(archiveRecord.Id, oldArchive.Key), new FileStore(db.Database).GetArchive(newSha));
        Assert.Equal(newSha, await Archive.HashAsync(oldArchive.Path, (_, _, _) => { }, CancellationToken.None));
        Assert.Equal(newSha, await Archive.HashAsync(clip, (_, _, _) => { }, CancellationToken.None));
        // The bar only moves forward, through every step, and ends full.
        Assert.Equal(reports.Select(r => r.Done).Order(), reports.Select(r => r.Done));
        Assert.Equal(["正在写入文件", "正在校验", "正在保存到归档"], reports.Select(r => r.Text).Distinct());
        Assert.Equal(1, reports[^1].Done, 2);
    }

    private sealed class SyncProgress(Action<(double, string)> report) : IProgress<(double Done, string Text)>
    {
        public void Report((double Done, string Text) value) => report(value);
    }

    [Fact]
    public async Task Chapter_titles_are_written_into_the_file()
    {
        using var db = new TestDatabase();
        var meta = Path.Combine(db.Directory, "in.txt");
        File.WriteAllText(meta, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=片头\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=1000\nEND=2000\ntitle=old\n");
        var clip = Path.Combine(db.Directory, "chapters.mkv");
        if (!await TryRunFfmpeg("-v", "error", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=2", "-f", "ffmetadata", "-i", meta,
                "-map", "0", "-map_chapters", "1", "-c:v", "libx264", "-preset", "ultrafast", clip))
            return;  // no ffmpeg on this machine

        var plan = await MetadataRewriter.PlanAsync(clip, new Dictionary<string, string?> { ["chapter:1:title"] = "第一幕 = 朝歌; #1" }, CancellationToken.None);
        Assert.Contains(new MediaField("chapter", 1, "title"), plan.Applied);
        var output = Path.Combine(db.Directory, "out.mkv");
        await MetadataRewriter.RemuxAsync(clip, output, plan, CancellationToken.None);

        var probe = await Ffprobe.ProbeAsync(output, CancellationToken.None);
        var chapters = probe!.Chapters!;
        Assert.Equal(2, chapters.Count);
        Assert.Equal("片头", chapters[0].Tags!["title"]);
        Assert.Equal("第一幕 = 朝歌; #1", chapters[1].Tags!["title"]);
        Assert.Equal(1000, chapters[1].Start);
        Assert.False(File.Exists(output + ".chapters.txt"));
    }

    private static async Task<bool> TryRunFfmpeg(params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe")) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return false;
        }
    }
}
