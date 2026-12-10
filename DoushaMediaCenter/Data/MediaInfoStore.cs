using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Data;

/// <summary>Rows of the MediaInfo (video streams) and AudioInfo (audio streams) tables.</summary>
public sealed class MediaInfoStore(ResourceDatabase database)
{
    /// <summary>Replaces all stream rows of a file in one transaction.</summary>
    public void Replace(string sha256, MediaProbeResult result)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        foreach (var table in new[] { "MediaInfo", "AudioInfo" })
        {
            using var delete = connection.CreateCommand();
            delete.CommandText = $"DELETE FROM {table} WHERE Sha256 = $sha256";
            delete.Parameters.AddWithValue("$sha256", sha256);
            delete.ExecuteNonQuery();
        }

        foreach (var v in result.Video)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO MediaInfo (Sha256, StreamIndex, Codec, Profile, PixelFormat, Width, Height, " +
                "FrameRateNum, FrameRateDen, BitRate, Rotation, IsImage, IsDefault, Language, Title) VALUES ($sha256, $index, " +
                "$codec, $profile, $pixfmt, $width, $height, $fpsNum, $fpsDen, $bitrate, $rotation, $image, $default, " +
                "$lang, $title)";
            Add(insert, ("$sha256", sha256), ("$index", v.StreamIndex), ("$codec", v.Codec), ("$profile", v.Profile), ("$pixfmt", v.PixelFormat), ("$width", v.Width), ("$height", v.Height),
                ("$fpsNum", v.FrameRateNum), ("$fpsDen", v.FrameRateDen), ("$bitrate", v.BitRate),
                ("$rotation", v.Rotation), ("$image", v.IsImage ? 1 : 0), ("$default", v.IsDefault ? 1 : 0),
                ("$lang", v.Language), ("$title", v.Title));
            insert.ExecuteNonQuery();
        }

        foreach (var a in result.Audio)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText =
                "INSERT INTO AudioInfo (Sha256, StreamIndex, Codec, Profile, SampleRate, Channels, " +
                "ChannelLayout, BitRate, IsDefault, Language, Title) VALUES ($sha256, $index, $codec, $profile, $rate, " +
                "$channels, $layout, $bitrate, $default, $lang, $title)";
            Add(insert, ("$sha256", sha256), ("$index", a.StreamIndex), ("$codec", a.Codec), ("$profile", a.Profile),
                ("$rate", a.SampleRate), ("$channels", a.Channels), ("$layout", a.ChannelLayout), ("$bitrate", a.BitRate),
                ("$default", a.IsDefault ? 1 : 0), ("$lang", a.Language), ("$title", a.Title));
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void Add(Microsoft.Data.Sqlite.SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
}
