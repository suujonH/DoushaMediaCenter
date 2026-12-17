using System.Text.Json;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Rows of MediaInfo (video files: container fields and the main video stream), AudioInfo (audio tracks, the only
/// rows of an audio-only file), SubtitleInfo, ImageInfo (image files) and Chapter.
/// </summary>
/// <summary>What <see cref="MediaInfoStore.Describe(string, string?, DescribeMode, IReadOnlyDictionary{MediaField, string?}?)"/> shows.</summary>
public enum DescribeMode
{
    /// <summary>The file as it is, read-only.</summary>
    Preview,
    /// <summary>The file with pending changes; only fields that need no re-encoding are editable.</summary>
    Metadata,
    /// <summary>The stored output edits, everything editable and checked.</summary>
    Output,
}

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
                "Duration, IsDefault, IsForced, Language, Tags) VALUES ($sha256, $track, $codec, $profile, $rate, $channels, $layout, " +
                "$bitrate, $duration, $default, $forced, $lang, $tags)",
                ("$sha256", sha256), ("$track", a.TrackIndex), ("$codec", a.Codec), ("$profile", a.Profile),
                ("$rate", a.SampleRate), ("$channels", a.Channels), ("$layout", a.ChannelLayout), ("$bitrate", a.BitRate),
                ("$duration", a.Duration), ("$default", a.IsDefault ? 1 : 0), ("$forced", a.IsForced ? 1 : 0), ("$lang", a.Language), ("$tags", Json(a.Tags)));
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
            command.CommandText = "SELECT Width, Height, Rotation, BitRate, PixelFormat, Duration, Interlaced, ColorTransfer, " +
                                  "CAST(FrameRateNum AS REAL) / FrameRateDen, IsVariableFrameRate FROM MediaInfo WHERE Sha256 = $sha256";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            source = new Transcode.SourceInfo(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3),
                reader.GetString(4), [], [], reader.IsDBNull(5) ? null : reader.GetInt64(5),
                Interlaced: !reader.IsDBNull(6) && reader.GetInt64(6) != 0, ColorTransfer: reader.IsDBNull(7) ? null : reader.GetString(7),
                FrameRate: reader.IsDBNull(8) ? null : reader.GetDouble(8), VariableFrameRate: !reader.IsDBNull(9) && reader.GetInt64(9) != 0);
        }

        var audio = new List<Transcode.SourceAudio>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TrackIndex, Channels, BitRate, Language FROM AudioInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                audio.Add(new Transcode.SourceAudio(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), KnownLanguage(reader, 3)));
        }

        var subtitles = new List<Transcode.SourceSubtitle>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT TrackIndex, Format, Language FROM SubtitleInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                subtitles.Add(new Transcode.SourceSubtitle(reader.GetInt32(0), reader.GetString(1), KnownLanguage(reader, 2)));
        }
        return source with { Audio = audio, Subtitles = subtitles };
    }

    /// <summary>A stored language for transcoding: null when absent, empty or "und" (undetermined).</summary>
    private static string? KnownLanguage(System.Data.Common.DbDataReader reader, int i) =>
        reader.IsDBNull(i) || reader.GetString(i) is "" or "und" ? null : reader.GetString(i);

    /// <summary>Chinese names of well-known tags, in display order; other tags show their own key.</summary>
    private static readonly (string Key, string Name)[] KnownTags =
        [("title", "标题"), ("publisher", "发行商"), ("comment", "注释"), ("description", "描述"), ("artist", "艺术家"),
         ("album_artist", "专辑艺术家"), ("album", "专辑"), ("date", "日期"), ("genre", "类型"), ("copyright", "版权"),
         ("encoder", "封装工具"), ("creation_time", "创建时间")];

    /// <summary>额外数据 fields listed even when empty, so it is clear they can be filled in.</summary>
    private static readonly HashSet<string> AlwaysShownTags = ["title", "publisher", "comment"];

    /// <summary>Tag key for what the user typed: a Chinese name of a well-known tag maps to its key.</summary>
    public static string TagKey(string nameOrKey) =>
        KnownTags.FirstOrDefault(t => t.Name == nameOrKey).Key ?? nameOrKey;

    /// <summary>Name shown for a tag key.</summary>
    public static string TagName(string key) =>
        KnownTags.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)).Name ?? key;

    /// <summary>
    /// The recorded media info as rows grouped under 文件 / 视频 / 音频 / 额外数据. 额外数据 holds the file's tags
    /// (title, publisher… and any the user adds); fields the user can edit are marked. Empty if never analyzed.
    /// </summary>
    /// <param name="preview">Read-only rows of what the file itself has: the user's edits (output settings) are not
    /// applied and nothing can be edited.</param>
    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName = null, bool preview = false) =>
        Describe(sha256, fileName, preview ? DescribeMode.Preview : DescribeMode.Output);

    /// <summary>
    /// Rows for a <see cref="DescribeMode"/>. In Metadata mode the stored edits are ignored (the file is the truth) and
    /// <paramref name="pending"/> (not yet saved changes; null values mean "as in the file") is laid over it.
    /// </summary>
    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName, DescribeMode mode,
        IReadOnlyDictionary<MediaField, string?>? pending = null)
    {
        var rows = DescribeRows(sha256, fileName, mode, pending);
        return mode switch
        {
            DescribeMode.Preview => rows.Select(e => e with
            {
                EditKey = null, Original = null, KeepKey = null, Removable = false, CanAdd = false, CanClear = false,
                ShowClear = false, Warning = null, IsDropped = false,
            }).ToList(),
            DescribeMode.Metadata => PreviewRows(rows),
            _ => rows,
        };
    }

    /// <summary>Order of the groups in the preview (metadata panel).</summary>
    private static readonly string[] PreviewOrder = ["文件", "视频", "章节", "音频", "字幕", "额外数据"];

    /// <summary>
    /// The preview (metadata panel): view only, so empty fields are left out; groups in <see cref="PreviewOrder"/>,
    /// with how many tracks or chapters each has on its title row; track rows carry their kind for choosing what plays.
    /// The one change is 额外数据's "×" (删除属性和个人信息), done in the file at once.
    /// </summary>
    private static List<Playback.MetadataEntry> PreviewRows(List<Playback.MetadataEntry> rows)
    {
        var shown = rows.Select(e => e with
            {
                EditKey = null, Original = null, KeepKey = null, Removable = false, CanAdd = false, Warning = null,
                IsDropped = false, IsMissing = false,
            })
            .Where(e => e.IsHeader || e.IsGroupHead || e.CanSeek || e.Value.Length > 0).ToList();
        var bySection = shown.GroupBy(e => e.Section?.Key ?? "").ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<Playback.MetadataEntry>();
        foreach (var name in PreviewOrder.Concat(bySection.Keys.Select(k => k.Replace("section:", "")).Except(PreviewOrder)))
        {
            if (!bySection.TryGetValue($"section:{name}", out var section) || section.Count(e => !e.IsHeader) == 0)
                continue;
            var count = name switch
            {
                "章节" => section.Count(e => e.CanSeek),
                "音频" or "字幕" => section.Count(e => e.IsGroupHead),
                _ => 0,
            };
            result.AddRange(section.Select(e => e switch
            {
                { IsHeader: true } => e with { Value = count > 0 ? $"({count})" : "", ShowTrackFilter = name is "音频" or "字幕" },
                { IsGroupHead: true, Group.Key: var key } when key.StartsWith("audio:") || key.StartsWith("subtitle:") =>
                    e with { TrackKind = key.Split(':')[0], TrackNumber = int.Parse(key.Split(':')[1]) },
                _ => e,
            }));
        }
        result.AddRange(bySection.GetValueOrDefault("") ?? []);
        return result;
    }

    /// <summary>Fields stored in the container without re-encoding: tags, languages, titles and track flags.</summary>
    public static bool IsMetadataField(MediaField f) => f.Stream switch
    {
        "file" => true,
        "video" => f.Field == "language",
        "audio" => f.Field is "language" or "title" or "default" or "forced",
        "subtitle" => f.Field is "language" or "title" or "default" or "forced" or "hearingimpaired",
        "chapter" => f.Field == "title",
        _ => false,
    };

    private List<Playback.MetadataEntry> DescribeRows(string sha256, string? fileName, DescribeMode mode,
        IReadOnlyDictionary<MediaField, string?>? pending)
    {
        var preview = mode == DescribeMode.Preview;
        var entries = new List<Playback.MetadataEntry>();
        Playback.MetadataGroup? group = null;  // rows added while set fold under its head row
        Playback.MetadataGroup? section = null;  // rows added while set fold under their group title
        var sections = new Dictionary<string, Playback.MetadataGroup>();
        Playback.MetadataGroup SectionOf(string name) =>
            sections.TryGetValue(name, out var s) ? s : sections[name] = new Playback.MetadataGroup($"section:{name}", isSection: true);
        var dropped = false;  // rows added while set belong to a track left out of the output
        void Header(string name)
        {
            section = SectionOf(name);
            entries.Add(new Playback.MetadataEntry(name, "", IsHeader: true, Section: section));
        }
        void Add(string name, string? value, string? warning = null)
        {
            if (!string.IsNullOrWhiteSpace(value))
                entries.Add(new Playback.MetadataEntry(name, value, Group: group, IsDropped: dropped, Warning: dropped ? null : warning,
                    Section: section));
        }
        var edits = mode switch
        {
            DescribeMode.Output => new MediaEditStore(database).Load(sha256),
            DescribeMode.Metadata => (pending ?? new Dictionary<MediaField, string?>())
                .Where(p => p.Value != null && IsMetadataField(p.Key)).ToDictionary(p => p.Key, p => p.Value!),
            _ => new Dictionary<MediaField, string>(),
        };
        // probed null = the file has no such field (its name is then shown in grey italics, unless the user set it).
        // check: for output settings (codec, bit rate…), what the transcode cannot do with the edited value.
        // checkAlways: check the value even when it is the probed one (the source itself has what the output cannot keep).
        void Editable(string name, MediaField field, string? probed, bool flag = false, bool removable = false,
            Func<string, string?>? check = null, bool checkAlways = false)
        {
            if (field.Field == "language" && probed == "und")
                probed = "";  // undetermined: shown as empty, but the field is there
            var original = string.IsNullOrWhiteSpace(probed) ? "" : probed.Trim();
            var edited = edits.TryGetValue(field, out var e) ? flag ? e == "1" ? "是" : "否" : e : null;
            var changed = edited != null && edited != original;
            entries.Add(new Playback.MetadataEntry(name, edited ?? original, EditKey: field.ToString(), IsFlag: flag,
                Original: changed ? original : null, Removable: removable,
                IsMissing: probed == null && !edits.ContainsKey(field), Group: group,
                Warning: (changed || checkAlways) && !dropped ? check?.Invoke(edited ?? original) : null, IsDropped: dropped,
                Section: section));
        }
        // A flag's value: the user's edit ("1"/"0"), else the probed one.
        bool Flag(MediaField field, bool probed) => edits.TryGetValue(field, out var f) ? f == "1" : probed;
        static string YesNo(bool on) => on ? "是" : "否";
        static string? Unchanged(string _) => OutputCheck.Unsupported;
        // The value a field shows: the user's edit, else the probed one ("und" counts as empty).
        string Effective(MediaField field, string? probed) =>
            (edits.TryGetValue(field, out var e) ? e : probed is "und" ? "" : probed?.Trim()) ?? "";
        static Dictionary<string, string> ParseTags(string? json)
        {
            if (json == null)
                return [];
            try
            {
                return new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [],
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                return [];
            }
        }
        static string Kbps(long? bps) => bps is > 0 and var b ? $"{b / 1000} kb/s" : "";
        static string? Text(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i).ToString();

        using var connection = database.Open();
        Dictionary<string, string> tags;
        string? dataStreams;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT f.Size, m.Container, m.Duration, m.Codec, m.Profile, m.PixelFormat, m.Width, m.Height, " +
                                  "m.FrameRateNum, m.FrameRateDen, m.IsVariableFrameRate, m.Interlaced, m.ColorTransfer, m.BitRate, " +
                                  "m.Tags, m.Language, m.Rotation, m.DataStreams " +
                                  "FROM MediaInfo m LEFT JOIN File f ON f.Sha256 = m.Sha256 WHERE m.Sha256 = $sha256";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            if (!r.Read())
                return entries;
            tags = ParseTags(Text(r, 14));

            Header("文件");
            Add("文件名", fileName);
            Add("大小", r.IsDBNull(0) ? null : Size.Format(r.GetInt64(0)));
            Add("容器", Text(r, 1));
            Add("时长", r.IsDBNull(2) ? null : TimeSpan.FromMilliseconds(r.GetInt64(2)).ToString(@"h\:mm\:ss"));

            // The picture's settings are what the output should be; each edit is checked against what transcoding can do.
            Header("视频");
            var (width, height) = (r.IsDBNull(6) ? 0 : r.GetInt32(6), r.IsDBNull(7) ? 0 : r.GetInt32(7));
            long? videoBps = r.IsDBNull(13) ? null : r.GetInt64(13);
            MediaField Video(string field) => new("video", 0, field);
            Editable("编码", Video("codec"), Text(r, 3), check: OutputCheck.VideoCodec);
            Editable("档次", Video("profile"), Text(r, 4), check: Unchanged);
            Editable("分辨率", Video("resolution"), width > 0 ? $"{width}×{height}" : null, check: v => OutputCheck.Resolution(v, width, height));
            Editable("帧率", Video("framerate"), !r.IsDBNull(8) && !r.IsDBNull(9) && r.GetInt64(9) > 0
                ? $"{r.GetInt64(8) / (double)r.GetInt64(9):0.###} fps" + (Text(r, 10) == "1" ? "（可变）" : "") : null, check: Unchanged);
            Editable("像素格式", Video("pixelformat"), Text(r, 5), check: Unchanged);
            Editable("扫描", Video("scan"), r.IsDBNull(11) ? null : r.GetInt64(11) != 0 ? "隔行" : "逐行", check: OutputCheck.Scan);
            Editable("HDR", Video("hdr"), Text(r, 12) is "smpte2084" ? "HDR10 (PQ)" : Text(r, 12) is "arib-std-b67" ? "HLG" : "SDR",
                check: OutputCheck.Hdr);
            Editable("码率", Video("bitrate"), videoBps is > 0 ? Kbps(videoBps) : null, check: v => OutputCheck.BitRate(v, videoBps));
            Editable("旋转", Video("rotation"), $"{(r.IsDBNull(16) ? 0 : r.GetInt64(16))}°", check: Unchanged);
            Editable("语言", new MediaField("video", 0, "language"), Text(r, 15));
            tags.Remove("language");
            dataStreams = Text(r, 17);
        }

        Header("音频");
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Codec, ChannelLayout, Channels, SampleRate, BitRate, Language, IsDefault, Tags, IsForced FROM AudioInfo " +
                                  "WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            var n = 0;
            while (r.Read())
            {
                var language = new MediaField("audio", n, "language");
                var title = new MediaField("audio", n, "title");
                var probedTitle = ParseTags(Text(r, 7)).GetValueOrDefault("title");
                // Each track folds. Its head row reads "语言 - 标题" (as edited); the details are under it.
                group = new Playback.MetadataGroup($"audio:{n}");
                var label = new[] { Effective(language, Text(r, 5)), Effective(title, probedTitle) }.Where(v => v.Length > 0);
                // An edited flag is stored as "1"/"0".
                // A track the user switched off is left out of the output.
                var keep = new MediaField("audio", n, "keep");
                dropped = edits.GetValueOrDefault(keep) == "0";
                var isDefault = Flag(new MediaField("audio", n, "default"), r.GetInt64(6) != 0);
                // IsForced is NULL for files analyzed before the column existed: the field shows as missing.
                var forced = new MediaField("audio", n, "forced");
                bool? probedForced = r.IsDBNull(8) ? null : r.GetInt64(8) != 0;
                entries.Add(new Playback.MetadataEntry($"音轨 {n + 1}", string.Join(" - ", label), Group: group, IsGroupHead: true,
                    IsNotDefault: !isDefault, IsForced: Flag(forced, probedForced == true), KeepKey: keep.ToString(), IsDropped: dropped, Section: section));
                var channels = r.GetInt32(2);
                long? audioBps = r.IsDBNull(4) ? null : r.GetInt64(4);
                Editable("　编码", new MediaField("audio", n, "codec"), Text(r, 0), check: OutputCheck.AudioCodec);
                Editable("　声道", new MediaField("audio", n, "channels"), r.IsDBNull(1) ? $"{channels} 声道" : r.GetString(1),
                    check: v => OutputCheck.Channels(v, channels));
                Editable("　采样率", new MediaField("audio", n, "samplerate"), r.IsDBNull(3) ? null : $"{r.GetInt64(3) / 1000.0:0.#} kHz",
                    check: OutputCheck.SampleRate, checkAlways: true);
                Editable("　码率", new MediaField("audio", n, "bitrate"), audioBps is > 0 ? Kbps(audioBps) : null,
                    check: v => OutputCheck.BitRate(v, audioBps));
                Editable("　语言", language, Text(r, 5));
                Editable("　标题", title, probedTitle);
                Editable("　默认", new MediaField("audio", n, "default"), YesNo(r.GetInt64(6) != 0), flag: true);
                Editable("　强制", forced, probedForced is { } pf ? YesNo(pf) : null, flag: true, check: OutputCheck.AudioForced,
                    checkAlways: true);
                group = null;
                dropped = false;
                n++;
            }
            if (n == 0)
                Add("音轨", "无");
        }

        // 字幕 is its own group after 音频, shown only when the file has subtitles.
        var subtitleHeader = entries.Count;
        section = SectionOf("字幕");
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Format, Language, IsDefault, IsForced, Tags, IsHearingImpaired FROM SubtitleInfo WHERE Sha256 = $sha256 ORDER BY TrackIndex";
            command.Parameters.AddWithValue("$sha256", sha256);
            using var r = command.ExecuteReader();
            var n = 0;
            while (r.Read())
            {
                var language = new MediaField("subtitle", n, "language");
                var title = new MediaField("subtitle", n, "title");
                var probedTitle = ParseTags(Text(r, 4)).GetValueOrDefault("title");
                // Folds like an audio track: "语言 - 标题" on the head row, details under it.
                group = new Playback.MetadataGroup($"subtitle:{n}");
                var label = new[] { Effective(language, Text(r, 1)), Effective(title, probedTitle) }.Where(v => v.Length > 0);
                var keep = new MediaField("subtitle", n, "keep");
                dropped = edits.GetValueOrDefault(keep) == "0";
                var isDefault = new MediaField("subtitle", n, "default");
                var isForced = new MediaField("subtitle", n, "forced");
                entries.Add(new Playback.MetadataEntry($"字幕 {n + 1}", string.Join(" - ", label), Group: group, IsGroupHead: true,
                    IsNotDefault: !Flag(isDefault, r.GetInt64(2) != 0), IsForced: Flag(isForced, r.GetInt64(3) != 0),
                    KeepKey: keep.ToString(), IsDropped: dropped, Section: section));
                Add("　格式", r.GetString(0), OutputCheck.SubtitleFormat(r.GetString(0)));
                Editable("　语言", language, Text(r, 1));
                Editable("　标题", title, probedTitle);
                Editable("　默认", isDefault, YesNo(r.GetInt64(2) != 0), flag: true);
                Editable("　强制", isForced, YesNo(r.GetInt64(3) != 0), flag: true);
                Editable("　听障", new MediaField("subtitle", n, "hearingimpaired"), YesNo(r.GetInt64(5) != 0), flag: true);
                group = null;
                dropped = false;
                n++;
            }
        }
        if (entries.Count > subtitleHeader)
            entries.Insert(subtitleHeader, new Playback.MetadataEntry("字幕", "", IsHeader: true, Section: section));

        // Chapters and attachments of the file go back under 文件, right before 视频.
        var videoHeader = entries.FindIndex(e => e.IsHeader && e.Name == "视频");
        var tail = entries.Count;
        section = SectionOf("文件");
        var pictures = new FileStore(database).ListChildren(sha256, DerivationKind.Extract).Count;
        if (pictures > 0)
            Add("内嵌图片", $"{pictures} 张");
        if (dataStreams != null)
        {
            try
            {
                if (JsonSerializer.Deserialize<List<string>>(dataStreams) is { Count: > 0 } codecs)
                    Add("数据流", string.Join("、", codecs));
            }
            catch (JsonException)
            {
            }
        }
        var moved = entries.GetRange(tail, entries.Count - tail);
        entries.RemoveRange(tail, moved.Count);
        entries.InsertRange(videoHeader, moved);

        // 章节: one row per chapter, start time and title. Titles are written into the file when metadata is saved;
        // the transcode settings window only shows them.
        var chapters = LoadChapters(sha256);
        if (chapters.Count > 0)
        {
            Header("章节");
            for (var i = 0; i < chapters.Count; i++)
            {
                if (mode == DescribeMode.Output)
                    Add(ChapterTime(chapters[i].Start), string.IsNullOrWhiteSpace(chapters[i].Title) ? $"第 {i + 1} 章" : chapters[i].Title);
                else
                    Editable(ChapterTime(chapters[i].Start), new MediaField("chapter", i, "title"), chapters[i].Title);
                entries[^1] = entries[^1] with { SeekTo = TimeSpan.FromMilliseconds(Math.Max(0, chapters[i].Start)) };
            }
        }

        // 额外数据: probed tags (known ones first), then tags only the user added, then a row to add one.
        var extraHeader = entries.Count;
        Header("额外数据");
        entries[extraHeader] = entries[extraHeader] with { CanAdd = true, ShowClear = true };
        var keys = KnownTags.Select(t => t.Key).Where(k => AlwaysShownTags.Contains(k) || tags.ContainsKey(k)
                || edits.ContainsKey(new MediaField("file", 0, k)))
            .Concat(tags.Keys.Where(k => !KnownTags.Any(t => string.Equals(t.Key, k, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            .Concat(edits.Keys.Where(f => f.Stream == "file" && !tags.ContainsKey(f.Field)
                    && !KnownTags.Any(t => string.Equals(t.Key, f.Field, StringComparison.OrdinalIgnoreCase)))
                .Select(f => f.Field).Order())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var key in keys)
        {
            var field = new MediaField("file", 0, key);
            var fixedTag = AlwaysShownTags.Contains(key);
            // An empty value deletes a tag (the source's own tags stay in the file, just not shown or published).
            if (!fixedTag && edits.TryGetValue(field, out var value) && value.Length == 0)
                continue;
            Editable(TagName(key), field, tags.GetValueOrDefault(key), removable: !fixedTag);
        }
        entries[extraHeader] = entries[extraHeader] with { CanClear = entries.Skip(extraHeader + 1).Any(e => e.Value.Length > 0) };
        return entries;
    }

    /// <summary>The file's probed container tags (title, publisher…), keys case-insensitive.</summary>
    public IReadOnlyDictionary<string, string> FileTags(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Tags FROM MediaInfo WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        if (command.ExecuteScalar() is not string json)
            return new Dictionary<string, string>();
        try
        {
            return new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [],
                StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>Chapters as (start ms, title tag) in order.</summary>
    /// <summary>h:mm:ss for a chapter start in ms.</summary>
    public static string ChapterTime(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"h\:mm\:ss");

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
