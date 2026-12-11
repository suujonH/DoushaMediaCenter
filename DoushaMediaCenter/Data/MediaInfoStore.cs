using System.Text.Json;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Rows of MediaInfo (video files: container fields and the main video stream), AudioInfo (audio tracks, the only
/// rows of an audio-only file), SubtitleInfo, ImageInfo (image files) and Chapter.
/// </summary>
public sealed class MediaInfoStore(ResourceDatabase database)
{
    /// <summary>True if the file has been recorded as media.</summary>
    public bool Has(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            // A video row missing a later-added check (Interlaced is NULL) counts as not recorded, so it is analyzed again.
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM MediaInfo WHERE Sha256 = $sha256) " +
            "THEN EXISTS (SELECT 1 FROM MediaInfo WHERE Sha256 = $sha256 AND Interlaced IS NOT NULL) " +
            "ELSE EXISTS (SELECT 1 FROM AudioInfo WHERE Sha256 = $sha256 UNION ALL SELECT 1 FROM ImageInfo WHERE Sha256 = $sha256 " +
            "UNION ALL SELECT 1 FROM SubtitleInfo WHERE Sha256 = $sha256) END";
        command.Parameters.AddWithValue("$sha256", sha256);
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    /// <summary>
    /// Replaces a file's info rows in one transaction. NOT NULL columns reject incomplete probe results, failing the
    /// save. MediaInfo, ImageInfo and Chapter rows are updated in place, keeping the chosen covers (and covers that
    /// point at this image).
    /// </summary>
    public void Replace(string sha256, MediaProbeResult result)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        foreach (var table in new[] { "AudioInfo", "SubtitleInfo" })
            Run(connection, $"DELETE FROM {table} WHERE Sha256 = $sha256", ("$sha256", sha256));

        if (result.Video is { } v)
        {
            Run(connection, Upsert("MediaInfo", ["Sha256"], ["Container", "Duration", "Codec", "Profile", "PixelFormat", "Width", "Height",
                    "FrameRateNum", "FrameRateDen", "IsVariableFrameRate", "Interlaced", "ColorTransfer", "BitRate", "Rotation", "Language", "DataStreams", "Tags"],
                    "$sha256, $container, $duration, $codec, $profile, $pixfmt, $width, $height, $fpsNum, $fpsDen, $vfr, $interlaced, $transfer, " +
                    "$bitrate, $rotation, $lang, $data, $tags"),
                ("$sha256", sha256), ("$container", result.Container),
                ("$duration", result.Duration is { } seconds ? (long)Math.Round(seconds * 1000) : null),
                ("$codec", v.Codec), ("$profile", v.Profile), ("$pixfmt", v.PixelFormat),
                ("$width", v.Width), ("$height", v.Height), ("$fpsNum", v.FrameRateNum), ("$fpsDen", v.FrameRateDen),
                ("$vfr", v.IsVariableFrameRate is { } vfr ? vfr ? 1 : 0 : null),
                ("$interlaced", v.IsInterlaced == true ? 1 : 0), ("$transfer", v.ColorTransfer),
                ("$bitrate", v.BitRate), ("$rotation", v.Rotation ?? 0), ("$lang", v.Language),
                ("$data", result.DataStreams is { Count: > 0 } d ? JsonSerializer.Serialize(d, JsonOptions) : null), ("$tags", Json(v.Tags)));
        }

        foreach (var a in result.Audio)
        {
            Run(connection,
                "INSERT INTO AudioInfo (Sha256, TrackIndex, Codec, Profile, SampleRate, Channels, ChannelLayout, BitRate, " +
                "Duration, IsDefault, Language, Tags) VALUES ($sha256, $track, $codec, $profile, $rate, $channels, $layout, " +
                "$bitrate, $duration, $default, $lang, $tags)",
                ("$sha256", sha256), ("$track", a.TrackIndex), ("$codec", a.Codec), ("$profile", a.Profile),
                ("$rate", a.SampleRate), ("$channels", a.Channels), ("$layout", a.ChannelLayout), ("$bitrate", a.BitRate),
                ("$duration", a.Duration), ("$default", a.IsDefault ? 1 : 0), ("$lang", a.Language), ("$tags", Json(a.Tags)));
        }

        foreach (var st in result.Subtitles ?? [])
        {
            Run(connection,
                "INSERT INTO SubtitleInfo (Sha256, TrackIndex, Format, IsDefault, IsForced, IsHearingImpaired, Language, Fonts, Tags) " +
                "VALUES ($sha256, $track, $format, $default, $forced, $hi, $lang, $fonts, $tags)",
                ("$sha256", sha256), ("$track", st.TrackIndex), ("$format", st.Format), ("$default", st.IsDefault ? 1 : 0),
                ("$forced", st.IsForced ? 1 : 0), ("$hi", st.IsHearingImpaired ? 1 : 0), ("$lang", st.Language),
                ("$fonts", st.Fonts is { Count: > 0 } f ? JsonSerializer.Serialize(f, JsonOptions) : null), ("$tags", Json(st.Tags)));
        }

        if (result.Image is { } i)
        {
            Run(connection, Upsert("ImageInfo", ["Sha256"], ["Format", "Width", "Height", "BitDepth", "HasAlpha", "FrameCount", "Orientation",
                    "ColorSpace", "Tags"],
                    "$sha256, $format, $width, $height, $depth, $alpha, $frames, $orientation, $color, $tags"),
                ("$sha256", sha256), ("$format", i.Format), ("$width", i.Width), ("$height", i.Height),
                ("$depth", i.BitDepth), ("$alpha", i.HasAlpha is { } alpha ? alpha ? 1 : 0 : null),
                ("$frames", i.FrameCount), ("$orientation", i.Orientation), ("$color", i.ColorSpace),
                ("$tags", Json(i.Tags)));
        }

        var chapters = result.Chapters ?? [];
        Run(connection, "DELETE FROM Chapter WHERE Sha256 = $sha256 AND ChapterIndex >= $count",
            ("$sha256", sha256), ("$count", chapters.Count));
        foreach (var ch in chapters)
        {
            Run(connection, Upsert("Chapter", ["Sha256", "ChapterIndex"], ["Start", "Tags"], "$sha256, $index, $start, $tags"),
                ("$sha256", sha256), ("$index", ch.ChapterIndex), ("$start", ch.Start), ("$tags", Json(ch.Tags)));
        }

        transaction.Commit();
    }

    /// <summary>What the transcode planner needs about a video file; null if it has no MediaInfo row.</summary>
    public Transcode.SourceInfo? LoadSource(string sha256)
    {
        using var connection = database.Open();
        Transcode.SourceInfo? source;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Width, Height, Rotation, BitRate, PixelFormat, Duration, Interlaced, ColorTransfer FROM MediaInfo WHERE Sha256 = $sha256";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            source = new Transcode.SourceInfo(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3),
                reader.GetString(4), [], [], reader.IsDBNull(5) ? null : reader.GetInt64(5),
                Interlaced: !reader.IsDBNull(6) && reader.GetInt64(6) != 0, ColorTransfer: reader.IsDBNull(7) ? null : reader.GetString(7));
        }

        var audio = new List<Transcode.SourceAudio>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TrackIndex, Channels, BitRate, Language FROM AudioInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                audio.Add(new Transcode.SourceAudio(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        var subtitles = new List<Transcode.SourceSubtitle>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TrackIndex, Format, Language FROM SubtitleInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                subtitles.Add(new Transcode.SourceSubtitle(reader.GetInt32(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }
        return source with { Audio = audio, Subtitles = subtitles };
    }

    /// <summary>The recorded media info as readable name/value rows; empty if the file was never analyzed.</summary>
    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256)
    {
        var entries = new List<Playback.MetadataEntry>();
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                entries.Add(new Playback.MetadataEntry(name, value));
        }
        void AddTags(string prefix, string? json)
        {
            if (json == null)
                return;
            try
            {
                foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [])
                    Add(prefix + key, value);
            }
            catch (JsonException)
            {
            }
        }
        static string Kbps(long? bps) => bps is > 0 and var b ? $"{b / 1000} kb/s" : "";

        using var connection = database.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT f.Size, m.Container, m.Duration, m.Codec, m.Profile, m.PixelFormat, m.Width, m.Height, " +
                                  "m.FrameRateNum, m.FrameRateDen, m.IsVariableFrameRate, m.Interlaced, m.ColorTransfer, m.BitRate, m.Tags " +
                                  "FROM MediaInfo m LEFT JOIN File f ON f.Sha256 = m.Sha256 WHERE m.Sha256 = $sha256";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            if (!r.Read())
                return entries;
            string? S(int i) => r.IsDBNull(i) ? null : r.GetValue(i).ToString();
            Add("文件大小", r.IsDBNull(0) ? null : Size.Format(r.GetInt64(0)));
            Add("容器", S(1));
            Add("时长", r.IsDBNull(2) ? null : TimeSpan.FromMilliseconds(r.GetInt64(2)).ToString(@"h\:mm\:ss"));
            Add("视频", string.Join(" ", new[] { S(3), S(4) }.Where(x => x != null)));
            Add("分辨率", $"{S(6)}×{S(7)}");
            if (!r.IsDBNull(8) && !r.IsDBNull(9) && r.GetInt64(9) > 0)
                Add("帧率", $"{r.GetInt64(8) / (double)r.GetInt64(9):0.###} fps" + (S(10) == "1" ? "（可变）" : ""));
            Add("像素格式", S(5));
            Add("扫描", r.IsDBNull(11) ? "未检测" : r.GetInt64(11) != 0 ? "隔行" : "逐行");
            Add("HDR", S(12) is "smpte2084" ? "HDR10 (PQ)" : S(12) is "arib-std-b67" ? "HLG" : null);
            Add("视频码率", Kbps(r.IsDBNull(13) ? null : r.GetInt64(13)));
            AddTags("", S(14));
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TrackIndex, Codec, ChannelLayout, Channels, SampleRate, BitRate, Language FROM AudioInfo " +
                                  "WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            var n = 0;
            while (r.Read())
            {
                var parts = new[]
                {
                    r.IsDBNull(1) ? null : r.GetString(1),
                    r.IsDBNull(2) ? $"{r.GetInt32(3)} 声道" : r.GetString(2),
                    r.IsDBNull(4) ? null : $"{r.GetInt64(4) / 1000.0:0.#} kHz",
                    r.IsDBNull(5) ? null : Kbps(r.GetInt64(5)),
                    r.IsDBNull(6) ? null : r.GetString(6),
                };
                Add($"音轨 {++n}", string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p))));
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Format, Language FROM SubtitleInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            var n = 0;
            while (r.Read())
                Add($"字幕 {++n}", r.GetString(0) + (r.IsDBNull(1) ? "" : " · " + r.GetString(1)));
        }
        var chapters = LoadChapters(sha256).Count;
        if (chapters > 0)
            Add("章节", $"{chapters} 个");
        return entries;
    }

    /// <summary>Chapters as (start ms, title tag) in order.</summary>
    public IReadOnlyList<(long Start, string? Title)> LoadChapters(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Start, json_extract(Tags, '$.title') FROM Chapter WHERE Sha256 = $sha256 ORDER BY ChapterIndex";
        command.Parameters.AddWithValue("$sha256", sha256);
        using var reader = command.ExecuteReader();
        var list = new List<(long, string?)>();
        while (reader.Read())
            list.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return list;
    }

    /// <summary>Records an image decoded in-process (e.g. a downloaded poster), without ffprobe.</summary>
    public void SaveImage(string sha256, string format, int width, int height, int bitDepth, bool hasAlpha, int frameCount)
    {
        using var connection = database.Open();
        Run(connection, Upsert("ImageInfo", ["Sha256"], ["Format", "Width", "Height", "BitDepth", "HasAlpha", "FrameCount"],
                "$sha256, $format, $width, $height, $depth, $alpha, $frames"),
            ("$sha256", sha256), ("$format", format), ("$width", width), ("$height", height), ("$depth", bitDepth),
            ("$alpha", hasAlpha ? 1 : 0), ("$frames", frameCount));
    }

    /// <summary>Width and height of a recorded image; null if it has no ImageInfo row.</summary>
    public (int Width, int Height)? GetImageSize(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Width, Height FROM ImageInfo WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    /// <summary>Hash of the video's cover picture, if it has one.</summary>
    public string? CoverSha(string video)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Cover FROM MediaInfo WHERE Sha256 = $video";
        command.Parameters.AddWithValue("$video", video);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Cached image file of the video's cover, if it has one.</summary>
    public string? CoverPath(string video)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT f.Sha256, f.Mime FROM MediaInfo m JOIN File f ON f.Sha256 = m.Cover WHERE m.Sha256 = $video";
        command.Parameters.AddWithValue("$video", video);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        var path = ImageCache.PathFor(reader.GetString(0), reader.GetString(1));
        return File.Exists(path) ? path : null;
    }

    /// <summary>Sets the whole-file cover of a video if none is chosen yet.</summary>
    public void SetDefaultCover(string video, string image)
    {
        using var connection = database.Open();
        Run(connection, "UPDATE MediaInfo SET Cover = $image WHERE Sha256 = $video AND Cover IS NULL",
            ("$video", video), ("$image", image));
    }

    /// <summary>INSERT that updates the listed columns on a key conflict, leaving the others (e.g. Cover) as they are.</summary>
    private static string Upsert(string table, string[] keys, string[] columns, string values) =>
        $"INSERT INTO {table} ({string.Join(", ", keys.Concat(columns))}) VALUES ({values}) " +
        $"ON CONFLICT ({string.Join(", ", keys)}) DO UPDATE SET {string.Join(", ", columns.Select(c => $"{c} = excluded.{c}"))}";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Keep non-ASCII text (e.g. Chinese titles) readable in the database.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Tags as a JSON object, or NULL when there are none.</summary>
    private static string? Json(IReadOnlyDictionary<string, string>? tags) =>
        tags is { Count: > 0 } ? JsonSerializer.Serialize(tags, JsonOptions) : null;

    private static void Run(Microsoft.Data.Sqlite.SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Add(command, values);
        command.ExecuteNonQuery();
    }

    private static void Add(Microsoft.Data.Sqlite.SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
