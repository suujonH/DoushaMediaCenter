using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoushaMediaCenter.Playback;
using DoushaMediaCenter.Playback.Mpv;

namespace DoushaMediaCenter.Views;

/// <summary>Video surface plus transport bar; the first dockable panel.</summary>
public partial class PlayerPanel : UserControl
{
    private static readonly Geometry PlayGeometry = Geometry.Parse("M8.5,5 L19,12 L8.5,19 Z");
    private static readonly Geometry PauseGeometry = Geometry.Parse("M7,5 H10.5 V19 H7 Z M13.5,5 H17 V19 H13.5 Z");

    private readonly MpvPlayer _player;
    private bool _updatingSlider;
    // True while the user holds the slider: the player's position must not move the thumb under the pointer.
    private bool _scrubbing;

    public PlayerPanel() : this(null!)
    {
    }

    public PlayerPanel(MpvPlayer player)
    {
        InitializeComponent();
        _player = player;
        if (player == null)
            return; // Designer

        Video.Player = _player;
        _player.StateChanged += state => Dispatcher.UIThread.Post(() => Apply(state));
        Apply(_player.State);

        VideoArea.AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        VideoArea.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        VideoArea.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropHighlight.IsVisible = false);
        VideoArea.AddHandler(DragDrop.DropEvent, OnDrop);
        VideoArea.PointerPressed += OnVideoAreaPressed;

        PlayPauseButton.Click += (_, _) => PlayOrToggle();
        PositionSlider.ValueChanged += OnSliderValueChanged;
        PositionSlider.AddHandler(PointerPressedEvent, (_, _) => _scrubbing = true, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PositionSlider.AddHandler(PointerReleasedEvent, (_, _) => EndScrub(), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PositionSlider.AddHandler(PointerCaptureLostEvent, (_, _) => EndScrub(), handledEventsToo: true);
        // Hovering the bar names the time and the chapter under the pointer.
        PositionSlider.PointerMoved += (_, e) => ToolTip.SetTip(PositionSlider, HoverText(e.GetPosition(PositionSlider).X));
        PositionSlider.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Avalonia.Controls.Primitives.Track>("PART_Track")?.Thumb is { } thumb)
                thumb.SizeChanged += (_, _) => { ChapterTicks.Inset = thumb.Bounds.Width / 2; ChapterTicks.InvalidateVisual(); };
        };
    }

    private bool _blank = true;

    /// <summary>Nothing is shown and the video is paused; files can still be dropped. A video still loaded shows up again when it is cued.</summary>
    public bool Blank
    {
        get => _blank;
        set
        {
            _blank = value;
            if (value && _player.State.IsLoaded)
                _player.Pause();
            Apply(_player.State);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_blank || !_player.State.IsLoaded && !(e.Key == Key.Space && _cue != null))
            return;

        switch (e.Key)
        {
            case Key.Space:
                PlayOrToggle();
                break;
            case Key.Left:
                SeekBy(TimeSpan.FromSeconds(-5));
                break;
            case Key.Right:
                SeekBy(TimeSpan.FromSeconds(5));
                break;
            case Key.PageUp:
                JumpChapter(forward: false);
                break;
            case Key.PageDown:
                JumpChapter(forward: true);
                break;
            case Key.OemComma:
                _player.StepFrame(forward: false);
                break;
            case Key.OemPeriod:
                _player.StepFrame(forward: true);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Local files or folders dropped onto the panel; they go to the transcode list.</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    /// <summary>File name of the loaded media, or null when empty.</summary>
    public event Action<string?>? TitleChanged;

    private void Apply(PlaybackState state)
    {
        Background = _blank ? null : Brushes.Black;
        VideoArea.Background = _blank ? Brushes.Transparent : Brushes.Black;
        Video.IsVisible = TransportBar.IsVisible = !_blank;
        Poster.IsVisible = !_blank && !state.IsLoaded && Poster.Source != null;
        ErrorText.IsVisible = !_blank && !state.IsLoaded && _cueError;
        TransportBar.IsEnabled = state.IsLoaded || _cue != null;
        // Before a cued video is opened, the bar uses its recorded length; dragging opens it there, paused.
        var cued = !state.IsLoaded && _cue is { Duration: not null };
        var duration = cued ? _cue!.Duration!.Value : state.Duration;
        var position = cued ? _cueSeek ?? TimeSpan.Zero : state.Position;
        PositionSlider.IsEnabled = state.IsLoaded || cued;
        PlayPauseIcon.Data = !state.IsLoaded || state.IsPaused ? PlayGeometry : PauseGeometry;
        TimeText.Text = $"{Format(position, duration)} / {Format(duration, duration)}";
        // A cued job keeps its own name even when its NAS copy (named by hash) is what plays.
        TitleChanged?.Invoke(_blank ? null : _cue != null && (_loadedKey == _cue.Key || !state.IsLoaded) ? _cue.Title
            : state.IsLoaded && state.Path != null ? Path.GetFileName(state.Path) : null);

        ChapterTicks.Set(state.IsLoaded ? state.Chapters : [], state.Duration);

        if (_scrubbing)
            return;
        _updatingSlider = true;
        PositionSlider.Maximum = Math.Max(duration.TotalSeconds, 1);
        PositionSlider.Value = position.TotalSeconds;
        _updatingSlider = false;
    }

    private string? HoverText(double x)
    {
        var state = _player.State;
        var duration = state.IsLoaded ? state.Duration : _cue?.Duration ?? TimeSpan.Zero;
        if (duration <= TimeSpan.Zero)
            return null;
        var inset = ChapterTicks.Inset;
        var fraction = Math.Clamp((x - inset) / Math.Max(1, PositionSlider.Bounds.Width - 2 * inset), 0, 1);
        var time = duration * fraction;
        var text = Format(time, duration);
        var index = -1;
        for (var i = 0; i < state.Chapters.Count && state.Chapters[i].Start <= time; i++)
            index = i;
        return index < 0 ? text : $"{text}  {state.Chapters[index].Title ?? $"第 {index + 1} 章"}";
    }

    /// <summary>PageDown: next chapter. PageUp: start of this chapter, or the one before when just past its start.</summary>
    private void JumpChapter(bool forward)
    {
        var state = _player.State;
        var position = _keyTarget ?? state.Position;
        var target = forward
            ? state.Chapters.Select(c => (TimeSpan?)c.Start).FirstOrDefault(s => s > position + TimeSpan.FromSeconds(0.5))
            : state.Chapters.Select(c => (TimeSpan?)c.Start).LastOrDefault(s => s < position - TimeSpan.FromSeconds(2)) ?? TimeSpan.Zero;
        if (target is not { } t)
            return;
        _keyTarget = null;
        _player.Seek(t);
    }

    // Arrow keys: each press moves the target from the last one (not from where the picture got to), shows the
    // nearest keyframe at once, and lands exactly once the keys stop.
    private TimeSpan? _keyTarget;
    private DispatcherTimer? _keySettle;

    private void SeekBy(TimeSpan offset)
    {
        var state = _player.State;
        var target = (_keyTarget ?? state.Position) + offset;
        target = target < TimeSpan.Zero ? TimeSpan.Zero : state.Duration > TimeSpan.Zero && target > state.Duration ? state.Duration : target;
        _keyTarget = target;
        _player.Seek(target, exact: false);
        _keySettle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) =>
        {
            _keySettle!.Stop();
            if (_keyTarget is { } final)
                _player.Seek(final);
            _keyTarget = null;
        });
        _keySettle.Stop();
        _keySettle.Start();
    }

    /// <summary>Pointer let go: land exactly where the thumb is, then follow the player again.</summary>
    private void EndScrub()
    {
        if (!_scrubbing)
            return;
        _scrubbing = false;
        if (PositionSlider.IsEnabled)
            _player.Seek(TimeSpan.FromSeconds(PositionSlider.Value));
    }

    private sealed record Cue(string Key, string Title, Func<string?> Locate, TimeSpan? Duration);

    // Where the bar was dragged to while the cued video is still opening.
    private TimeSpan? _cueSeek;

    private Cue? _cue;
    private string? _loadedKey;

    /// <summary>
    /// Prepares a video without reading it: the file is only located (and opened) when play is pressed.
    /// Re-cueing what is already loaded keeps it playing. <paramref name="duration"/> (recorded) lets the bar be dragged
    /// before the file is opened.
    /// </summary>
    public void CueVideo(string key, string title, Func<string?> locate, Task<string?> poster, TimeSpan? duration = null)
    {
        Blank = false;
        if (key == _loadedKey && _player.State.IsLoaded)
            return;
        var cue = _cue = new Cue(key, title, locate, duration is { Ticks: > 0 } ? duration : null);
        _cueSeek = null;
        _cueError = false;
        SetPoster(null);
        poster.ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (_cue == cue && t.IsCompletedSuccessfully && t.Result is { } path)
                SetPoster(path);
        }));
        _loadedKey = null;
        if (_player.State.IsLoaded)
            _player.Stop();
        Apply(_player.State);
    }

    /// <summary>Drops the cued (or loaded) video: an empty player, as at startup.</summary>
    public void Clear()
    {
        Blank = true;
        _cue = null;
        _loadedKey = null;
        _cueSeek = null;
        _cueError = false;
        if (_player.State.IsLoaded)
            _player.Stop();
        SetPoster(null);
    }

    /// <summary>Opens a file directly (just for viewing, not from the transcode list), paused on its first frame.</summary>
    public void OpenDirect(string path)
    {
        Blank = false;
        _cue = null;
        _loadedKey = null;
        SetPoster(null);
        _player.SelectTracks(null);  // a file opened just for viewing plays the tracks mpv picks
        // loadfile keeps mpv's pause flag, so pausing first opens the file paused.
        _player.Pause();
        _player.Open(path);
    }

    private bool _cueError;

    private void SetPoster(string? path)
    {
        var old = Poster.Source as Avalonia.Media.Imaging.Bitmap;
        try
        {
            Poster.Source = path == null ? null : new Avalonia.Media.Imaging.Bitmap(path);
        }
        catch (Exception e) when (e is IOException or ArgumentException)
        {
            Poster.Source = null;
        }
        old?.Dispose();
        Apply(_player.State);
    }

    private void PlayOrToggle()
    {
        if (_blank)
            return;
        if (_player.State.IsLoaded || _cue == null)
        {
            if (!_player.State.IsLoaded)
                return;
            var resuming = _player.State.IsPaused;
            _player.TogglePause();
            Flash(resuming);
            return;
        }
        if (!OpenCue())
            return;
        _player.Play();
        Flash(playing: true);
        Focus();
    }

    /// <summary>Loads the cued video (paused state as it is); false when its file cannot be found.</summary>
    private bool OpenCue()
    {
        var cue = _cue!;
        var path = cue.Locate();
        if (path == null)
        {
            ErrorText.Text = $"找不到「{cue.Title}」的原片或 NAS 归档";
            _cueError = true;
            Apply(_player.State);
            return false;
        }
        _loadedKey = cue.Key;
        _player.Open(path);
        return true;
    }

    /// <summary>Shows the video at <paramref name="position"/>, paused (a cued video is opened for it).</summary>
    public void ShowAt(TimeSpan position)
    {
        _player.Pause();
        if (!_player.State.IsLoaded && (_cue == null || !OpenCue()))
            return;
        _player.Seek(position);
    }

    private DispatcherTimer? _flashTimer;

    /// <summary>Shows the play or pause glyph in the middle of the video, then fades it out after one second.</summary>
    private void Flash(bool playing)
    {
        FlashGlyph.Data = playing ? PlayGeometry : PauseGeometry;
        FlashIcon.Transitions = null;
        FlashIcon.Opacity = 1;
        _flashTimer?.Stop();
        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer?.Stop();
            FlashIcon.Transitions =
            [
                new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(400) },
            ];
            FlashIcon.Opacity = 0;
        };
        _flashTimer.Start();
    }

    private void OnSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        // While dragging, show the nearest keyframe as soon as possible; letting go lands exactly (EndScrub).
        if (_updatingSlider)
            return;
        var to = TimeSpan.FromSeconds(e.NewValue);
        if (!_player.State.IsLoaded && _cue != null)
        {
            // Not opened yet: open it paused (once) and land there when it has loaded.
            _cueSeek = to;
            if (_loadedKey != _cue.Key)
                ShowAt(to);
            else
                _player.Seek(to);
            Apply(_player.State);
            return;
        }
        _player.Seek(to, exact: !_scrubbing);
    }

    private void OnVideoAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(VideoArea).Properties.IsLeftButtonPressed || _blank || (!_player.State.IsLoaded && _cue == null))
            return;
        Focus();
        PlayOrToggle();
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var accept = e.DataTransfer.Contains(DataFormat.File);
        e.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        DropHighlight.IsVisible = accept;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        DropHighlight.IsVisible = false;
        if (e.DataTransfer.TryGetFiles() is not { } items)
            return;

        var paths = items.Select(f => f.TryGetLocalPath()).OfType<string>()
            .Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (paths.Count > 0)
            FilesDropped?.Invoke(paths);
    }

    private static string Format(TimeSpan t, TimeSpan reference) =>
        reference.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}
