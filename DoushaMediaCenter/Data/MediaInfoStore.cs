using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Data;

/// <summary>
/// Rows of MediaInfo (one per media file: container fields, plus the main video stream if any), AudioInfo (audio
/// tracks) and Cover.
/// </summary>
public sealed class MediaInfoStore(ResourceDatabase database)
{
    /// <summary>True if the file has been recorded as media.</summary>
    public bool Has(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM MediaInfo WHERE Sha256 = $sha256";
        command.Parameters.AddWithValue("$sha256", sha256);
        return command.ExecuteScalar() != null;
    }

    /// <summary>
    /// Replaces a file's stream rows (MediaInfo, with the container-level fields, AudioInfo, Cover) in one
    /// transaction. NOT NULL columns reject incomplete probe results, failing the save.
    /// </summary>
    public void Replace(string sha256, MediaProbeResult result)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        foreach (var table in new[] { "MediaInfo", "AudioInfo", "Cover" })
            Run(connection, $"DELETE FROM {table} WHERE Sha256 = $sha256", ("$sha256", sha256));

        // Audio-only files get a row too, with the video columns NULL.
        var v = result.Video;
        {
            Run(connection,
                "INSERT INTO MediaInfo (Sha256, Container, Duration, TotalBitRate, Codec, Profile, PixelFormat, Width, Height, FrameRateNum, FrameRateDen, " +
                "IsVariableFrameRate, BitRate, Rotation, Language, Title) VALUES ($sha256, $container, $duration, $total, $codec, $profile, $pixfmt, $width, " +
                "$height, $fpsNum, $fpsDen, $vfr, $bitrate, $rotation, $lang, $title)",
                ("$sha256", sha256), ("$container", result.Container),
                ("$duration", result.Duration is { } seconds ? (long)Math.Round(seconds * 1000) : null),
                ("$total", result.BitRate), ("$codec", v?.Codec), ("$profile", v?.Profile), ("$pixfmt", v?.PixelFormat),
                ("$width", v?.Width), ("$height", v?.Height), ("$fpsNum", v?.FrameRateNum), ("$fpsDen", v?.FrameRateDen),
                ("$vfr", v?.IsVariableFrameRate is { } vfr ? vfr ? 1 : 0 : null),
                ("$bitrate", v?.BitRate), ("$rotation", v == null ? null : v.Rotation ?? 0), ("$lang", v?.Language),
                ("$title", v?.Title));
        }

        foreach (var a in result.Audio)
        {
            Run(connection,
                "INSERT INTO AudioInfo (Sha256, TrackIndex, Codec, Profile, SampleRate, Channels, ChannelLayout, BitRate, " +
                "IsDefault, Language, Title) VALUES ($sha256, $track, $codec, $profile, $rate, $channels, $layout, $bitrate, " +
                "$default, $lang, $title)",
                ("$sha256", sha256), ("$track", a.TrackIndex), ("$codec", a.Codec), ("$profile", a.Profile),
                ("$rate", a.SampleRate), ("$channels", a.Channels), ("$layout", a.ChannelLayout), ("$bitrate", a.BitRate),
                ("$default", a.IsDefault ? 1 : 0), ("$lang", a.Language), ("$title", a.Title));
        }

        foreach (var c in result.Covers)
        {
            Run(connection,
                "INSERT INTO Cover (Sha256, CoverIndex, Codec, Width, Height, Title) VALUES ($sha256, $cover, $codec, $width, $height, $title)",
                ("$sha256", sha256), ("$cover", c.CoverIndex), ("$codec", c.Codec), ("$width", c.Width), ("$height", c.Height),
                ("$title", c.Title));
        }

        transaction.Commit();
    }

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
