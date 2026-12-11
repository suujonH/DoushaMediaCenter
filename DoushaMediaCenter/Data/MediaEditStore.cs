namespace DoushaMediaCenter.Data;

/// <summary>
/// Which metadata field a user edit is for: Stream is "file", "video", "audio" or "subtitle"; TrackIndex is the
/// ordinal among streams of that kind (0 for file/video); Field is "language", "title", "default", "forced", "hearingimpaired" or "keep"
/// ("0" = left out of the output) for tracks, an output setting (codec, resolution, bitrate…) for video and audio, and
/// for the file any tag key (title, publisher… or one the user made up).
/// </summary>
public readonly record struct MediaField(string Stream, int TrackIndex, string Field)
{
    public override string ToString() => $"{Stream}:{TrackIndex}:{Field}";

    public static MediaField Parse(string key)
    {
        var parts = key.Split(':', 3);
        return new MediaField(parts[0], int.Parse(parts[1]), parts[2]);
    }
}

/// <summary>
/// Rows of MediaEdit: metadata the user changed. They override the probed values wherever metadata is shown or
/// published; the original file is never rewritten.
/// </summary>
public sealed class MediaEditStore(ResourceDatabase database)
{
    public IReadOnlyDictionary<MediaField, string> Load(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Stream, TrackIndex, Field, Value FROM MediaEdit WHERE Sha256 = $sha";
        command.Parameters.AddWithValue("$sha", sha256);
        using var reader = command.ExecuteReader();
        var edits = new Dictionary<MediaField, string>();
        while (reader.Read())
            edits[new MediaField(reader.GetString(0), reader.GetInt32(1), reader.GetString(2))] = reader.GetString(3);
        return edits;
    }

    /// <summary>Stores an edit; null removes it (the probed value applies again).</summary>
    public void Set(string sha256, MediaField field, string? value)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = value == null
            ? "DELETE FROM MediaEdit WHERE Sha256 = $sha AND Stream = $stream AND TrackIndex = $track AND Field = $field"
            : "INSERT INTO MediaEdit (Sha256, Stream, TrackIndex, Field, Value) VALUES ($sha, $stream, $track, $field, $value) " +
              "ON CONFLICT (Sha256, Stream, TrackIndex, Field) DO UPDATE SET Value = excluded.Value";
        command.Parameters.AddWithValue("$sha", sha256);
        command.Parameters.AddWithValue("$stream", field.Stream);
        command.Parameters.AddWithValue("$track", field.TrackIndex);
        command.Parameters.AddWithValue("$field", field.Field);
        if (value != null)
            command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }
}
