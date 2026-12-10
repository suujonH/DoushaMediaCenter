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
            "SELECT 1 FROM MediaInfo WHERE Sha256 = $sha256 UNION ALL SELECT 1 FROM AudioInfo WHERE Sha256 = $sha256 " +
            "UNION ALL SELECT 1 FROM ImageInfo WHERE Sha256 = $sha256 UNION ALL SELECT 1 FROM SubtitleInfo WHERE Sha256 = $sha256 LIMIT 1";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() != null;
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
                    "FrameRateNum", "FrameRateDen", "IsVariableFrameRate", "BitRate", "Rotation", "Language", "DataStreams", "Tags"],
                    "$sha256, $container, $duration, $codec, $profile, $pixfmt, $width, $height, $fpsNum, $fpsDen, $vfr, " +
                    "$bitrate, $rotation, $lang, $data, $tags"),
                ("$sha256", sha256), ("$container", result.Container),
                ("$duration", result.Duration is { } seconds ? (long)Math.Round(seconds * 1000) : null),
                ("$codec", v.Codec), ("$profile", v.Profile), ("$pixfmt", v.PixelFormat),
                ("$width", v.Width), ("$height", v.Height), ("$fpsNum", v.FrameRateNum), ("$fpsDen", v.FrameRateDen),
                ("$vfr", v.IsVariableFrameRate is { } vfr ? vfr ? 1 : 0 : null),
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
