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

    /// <summary>Which tracks play, for this file and the ones opened after it; null = the player's own choice.</summary>
    void SelectTracks(TrackChoice? choice);
}

/// <summary>Tracks to play, as 0-based indices among tracks of their kind; null = none.</summary>
/// <param name="ForcedSubtitle">A forced subtitle, always shown (alongside <paramref name="Subtitle"/> when both are set).</param>
public sealed record TrackChoice(int? Audio, int? Subtitle, int? ForcedSubtitle);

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

    /// <summary>Chapters of the loaded file, by start time.</summary>
    public IReadOnlyList<ChapterMark> Chapters { get; init; } = [];
}

public sealed record ChapterMark(TimeSpan Start, string? Title);

/// <param name="IsHeader">A group title (文件, 视频…) rather than a value.</param>
/// <param name="EditKey">Set when the user can change this field (a Data.MediaField key); an empty value means "not set yet".</param>
/// <param name="IsFlag">A yes/no field (Value "是"/"否"), edited with a check box.</param>
/// <param name="Original">The probed value when the user changed it; null if unchanged.</param>
/// <param name="IsAddRow">The row for adding a field of the user's own (name + value).</param>
/// <param name="CanAdd">A group header with a "+" for adding a field of the user's own.</param>
/// <param name="CanClear">A group header whose "×" clears its fields; false = there is nothing to clear.</param>
/// <param name="IsMissing">An editable field the file does not have at all (an empty value counts as having it).</param>
/// <param name="Removable">A tag the user can delete (not one of the fixed ones such as 标题).</param>
/// <param name="Group">Rows that fold together (an audio track and its fields); null for rows that always show.</param>
/// <param name="IsGroupHead">The row of <paramref name="Group"/> that carries the fold triangle.</param>
/// <param name="Section">The group title's fold state: set on the title row and on every row under it.</param>
/// <param name="ShowClear">A group header with the "×" (see <paramref name="CanClear"/>).</param>
/// <param name="SeekTo">A chapter row: clicking its time shows the video there.</param>
/// <param name="TrackKind">Preview: a track head row ("audio"/"subtitle") with a radio button choosing what plays.</param>
/// <param name="IsPlaying">Preview: the track is the one playing.</param>
/// <param name="CanPin">Preview: a field of 文件 or 视频 with a pin; a pinned one (<paramref name="IsPinned"/>) shows while its group is folded.</param>
/// <param name="ShowTrackFilter">Preview: the 音频 or 字幕 title, with Active / ALL (only the tracks that play, or all of them).</param>
/// <param name="IsLoading">A spinner standing in for a group's rows while they are built in the background.</param>
/// <param name="IsKindOn">Preview: sound (audio rows) or subtitles (subtitle rows) are switched on.</param>
/// <param name="FilePath">A row showing where the file is: buttons under its name open the folder or the file.</param>
public sealed record MetadataEntry(string Name, string Value, bool IsHeader = false, string? EditKey = null,
    bool IsFlag = false, string? Original = null, bool IsAddRow = false, bool CanAdd = false,
    bool Removable = false, bool CanClear = false, bool IsMissing = false, MetadataGroup? Group = null,
    bool IsGroupHead = false, bool IsNotDefault = false, bool IsForced = false, string? Warning = null,
    string? KeepKey = null, bool IsDropped = false, MetadataGroup? Section = null, bool ShowClear = false,
    TimeSpan? SeekTo = null, string? TrackKind = null, int TrackNumber = 0, bool IsPlaying = false, bool IsKindOn = true,
    bool CanPin = false, bool IsPinned = false, bool ShowTrackFilter = false, bool ActiveOnly = false, bool IsLoading = false,
    string? FilePath = null)
{
    /// <summary>True for a row (not the header) that sits under a foldable group title and is indented for it.</summary>
    public bool InSection => Section != null && !IsHeader;
    /// <summary>A header that folds its rows.</summary>
    public bool IsFoldHeader => IsHeader && Section != null;
    /// <summary>A row that can be folded away, by its track or by its group title.</summary>
    public bool IsFoldable => IsGroupChild || InSection;
    public bool IsGroupChild => Group != null && !IsGroupHead;
    public bool IsEditable => EditKey != null;
    public bool IsEdited => Original != null;
    public bool IsValue => !IsHeader && !IsAddRow && !IsLoading;
    public bool IsReadOnlyValue => IsValue && !IsEditable;
    public bool IsTextEdit => IsEditable && !IsFlag;
    public bool IsFlagEdit => IsEditable && IsFlag;
    public bool IsChecked => Value == "是";
    public bool IsUnset => IsEditable && Value.Length == 0;
    public string DisplayValue => IsUnset ? "未设置" : Value;
    public string? EditTip => (Warning, IsEdited ? $"已修改，原值：{(Original!.Length == 0 ? "未设置" : Original)}" : null) switch
    {
        ({ } w, { } e) => w + "\n" + e,
        var (w, e) => w ?? e,
    };
    public bool HasWarning => Warning != null;
    public bool CanDrop => KeepKey != null;
    public bool IsSelectableValue => IsReadOnlyValue && !IsGroupHead;
    public bool IsPlainValue => IsReadOnlyValue && IsGroupHead;
    public bool IsKept => !IsDropped;
    public bool IsTrackChoice => TrackKind != null;
    /// <summary>A forced subtitle is always shown: its radio button is on and cannot be changed.</summary>
    public bool IsLockedOn => TrackKind == "subtitle" && IsForced;
    public bool CanSeek => SeekTo != null;
    /// <summary>Remembers a pinned field across videos: its group and name.</summary>
    public string PinKey => $"{Section?.Key}/{Name}";
    public bool IsAudioTrack => TrackKind == "audio";
    public bool IsSubtitleTrack => TrackKind == "subtitle";
}

/// <summary>A foldable set of metadata rows; folded unless the user opened it.</summary>
public sealed class MetadataGroup(string key, bool isSection = false) : System.ComponentModel.INotifyPropertyChanged
{
    // A group title (section) starts open, a track starts folded.
    private bool _isExpanded = isSection;

    /// <summary>Stays the same across reloads (e.g. "audio:0"), so an opened group stays open.</summary>
    public string Key { get; } = key;

    /// <summary>A group title's fold state (文件, 视频…) rather than a track's.</summary>
    public bool IsSection { get; } = isSection;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new(nameof(IsCollapsed)));
        }
    }

    public bool IsCollapsed => !IsExpanded;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
