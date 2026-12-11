namespace DoushaMediaCenter.Playback;

/// <summary>
/// Engine-agnostic playback control. Shared by the UI and future automation (e.g. MCP tools).
/// </summary>
public interface IMediaPlayer : IDisposable
{
    PlaybackState State { get; }

    /// <summary>Raised on a background thread whenever <see cref="State"/> changes.</summary>
    event Action<PlaybackState>? StateChanged;

    void Open(string path);

    /// <summary>Unloads the current file.</summary>
    void Stop();
    void Play();
    void Pause();
    void TogglePause();

    /// <summary>Seeks to an absolute position. <paramref name="exact"/> trades speed for frame accuracy.</summary>
    void Seek(TimeSpan position, bool exact = true);
    void SeekRelative(TimeSpan offset);
    void StepFrame(bool forward = true);
}

public sealed record PlaybackState(
    string? Path,
    bool IsLoaded,
    bool IsPaused,
    TimeSpan Position,
    TimeSpan Duration)
{
    public static readonly PlaybackState Empty = new(null, false, true, TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>
    /// Descriptive tags of the loaded file (title, artist, comment, ...), in file order; not technical stream data.
    /// </summary>
    public IReadOnlyList<MetadataEntry> Metadata { get; init; } = [];
}

public sealed record MetadataEntry(string Name, string Value);
