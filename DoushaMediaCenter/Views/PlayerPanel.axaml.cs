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

        PlayPauseButton.Click += (_, _) => _player.TogglePause();
        PositionSlider.ValueChanged += OnSliderValueChanged;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!_player.State.IsLoaded)
            return;

        switch (e.Key)
        {
            case Key.Space:
                _player.TogglePause();
                break;
            case Key.Left:
                _player.SeekRelative(TimeSpan.FromSeconds(-5));
                break;
            case Key.Right:
                _player.SeekRelative(TimeSpan.FromSeconds(5));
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

    /// <summary>Local files dropped onto the panel (the first one is played).</summary>
    public event Action<IReadOnlyList<string>>? FilesDropped;

    /// <summary>File name of the loaded media, or null when empty.</summary>
    public event Action<string?>? TitleChanged;

    private void Apply(PlaybackState state)
    {
        EmptyHint.IsVisible = !state.IsLoaded;
        TransportBar.IsEnabled = state.IsLoaded;
        PlayPauseIcon.Data = !state.IsLoaded || state.IsPaused ? PlayGeometry : PauseGeometry;
        TimeText.Text = $"{Format(state.Position, state.Duration)} / {Format(state.Duration, state.Duration)}";
        TitleChanged?.Invoke(state.IsLoaded && state.Path != null ? Path.GetFileName(state.Path) : null);

        _updatingSlider = true;
        PositionSlider.Maximum = Math.Max(state.Duration.TotalSeconds, 1);
        PositionSlider.Value = state.Position.TotalSeconds;
        _updatingSlider = false;
    }

    private void OnSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_updatingSlider)
            _player.Seek(TimeSpan.FromSeconds(e.NewValue));
    }

    private void OnVideoAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(VideoArea).Properties.IsLeftButtonPressed || !_player.State.IsLoaded)
            return;
        Focus();
        _player.TogglePause();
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

        var paths = items.Select(f => f.TryGetLocalPath()).OfType<string>().Where(File.Exists).ToList();
        if (paths.Count == 0)
            return;

        _player.Open(paths[0]);
        Focus();
        FilesDropped?.Invoke(paths);
    }

    private static string Format(TimeSpan t, TimeSpan reference) =>
        reference.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}
