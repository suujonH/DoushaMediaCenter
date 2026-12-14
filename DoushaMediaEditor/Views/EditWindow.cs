using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Playback;
using DoushaMediaCenter.Playback.Mpv;
using DoushaMediaEditor;
using SelectionMode = DoushaMediaCenter.Edit.SelectionMode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// The editor's window for one video file, one-shot: nothing is saved or restored. A choice page first: 剪辑 is
/// <see cref="CutPage"/> (delete time ranges); 修复: selections (target / area) are detected over the whole file,
/// fine-tuned and scanned; 试看 shows a short processed clip against the original, 预览去除 processes the whole file,
/// which is then saved as a new file (EditorOutput). The original is never changed; the session directory is deleted on close.
/// </summary>
public sealed class EditWindow : ChromeWindow
{
    private enum Mode { Edit, Clip, Trial }

    private static readonly (string Text, double Value)[] Intervals =
        [("每帧", 0), ("0.25 秒", 0.25), ("0.5 秒", 0.5), ("1 秒", 1), ("2 秒", 2)];

    private readonly MpvPlayer _player = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<SelectionSlot, CancellationTokenSource> _runs = [];

    private readonly SelectionList _list = new();
    private readonly RangeList _ranges = new();
    private readonly BoxList _boxes = new();
    private readonly SelectionTimeline _timeline = new();
    private readonly DetectionOverlay _overlay = new();
    private readonly ContentControl _page = new() { Margin = new Thickness(12, 4, 12, 12) };
    private readonly Button _cutChoice = new() { IsEnabled = false };
    private readonly Button _fixChoice = new() { IsEnabled = false };
    private readonly TextBlock _choiceStatus = new() { Text = "打开或拖入一个视频文件", Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private CutPage? _cutPage;
    private readonly Button _openButton = new() { Content = "打开视频…", Classes = { "accent" }, Padding = new Thickness(16, 5), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _message = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7,
    };
    private readonly ComboBox _interval = new() { ItemsSource = Intervals.Select(i => i.Text).ToList(), Width = 100, VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _threshold = new()
    {
        Minimum = 0.05, Maximum = 0.95, TickFrequency = 0.05, IsSnapToTickEnabled = true, Width = 160,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _thresholdText = new() { MinWidth = 32, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _toolbar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    // Right end of the toolbar row: the selected selection's status and its manual 训练 / 扫描 button.
    private readonly TextBlock _runText = new()
    {
        VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260,
    };
    private readonly ProgressBar _runBar = new() { Minimum = 0, Maximum = 1, Width = 100, Height = 4, MinHeight = 4, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _train = new() { Content = "训练", Padding = new Thickness(16, 5) };
    // Opens 匹配选区: scan results are only used once the user adds them.
    private readonly Button _matchesButton = new() { Content = "匹配选区", Padding = new Thickness(16, 5) };
    private MatchWindow? _matchWindow;
    private SelectionSlot? _watched;
    private readonly Button _prevFrame = new() { Content = "|◀", Width = 48, Height = 32, Focusable = false };
    private readonly Button _play = new() { Content = "▶", Width = 48, Height = 32, Focusable = false, Classes = { "accent" } };
    private readonly Button _nextFrame = new() { Content = "▶|", Width = 48, Height = 32, Focusable = false };
    private readonly TextBlock _time = new()
    {
        VerticalAlignment = VerticalAlignment.Center, Text = "00:00:00.000 / 00:00:00.000", Margin = new Thickness(8, 0, 0, 0),
        FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
    };
    private readonly StackPanel _playbar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    // Zoom of the picture: 100%..800% in 25% steps, around the mouse; right-drag pans while zoomed.
    private const int MinZoom = 100, MaxZoom = 800, ZoomStep = 25;
    private readonly Button _zoomOut = new() { Content = "−", Width = 40, Height = 32, Focusable = false };
    private readonly Button _zoomIn = new() { Content = "+", Width = 40, Height = 32, Focusable = false };
    private readonly TextBlock _zoomText = new() { Text = "100%", MinWidth = 48, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _resetView = new() { Content = "重置视图", Height = 32, Padding = new Thickness(12, 0), Focusable = false, IsVisible = false };
    private readonly Panel _videoArea = new() { Background = Brushes.Black, ClipToBounds = true };
    private readonly Viewbox _overlayBox = new() { Stretch = Stretch.Uniform };
    private int _zoom = MinZoom;
    private Vector _pan;
    private Point? _panFrom;
    // Where a right press started: released without moving, it deletes the user's box under it.
    private Point? _rightFrom;
    private (double Zoom, double X, double Y) _view;
    private bool _viewQueued;
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly Button _cancel = new() { Content = "取消", Padding = new Thickness(16, 5), IsVisible = false };
    // LTX prompt and seed, the same values as in Settings › 编辑; shown only for the LTX engine.
    private readonly Button _ltxButton = new() { Content = "LTX 参数", Padding = new Thickness(16, 5) };
    private readonly TextBox _ltxPrompt = new()
    {
        Width = 360, Height = 96, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        PlaceholderText = "Cinematic film footage. The scene continues naturally…",
    };
    private readonly NumericUpDown _ltxSeed = new() { Minimum = 0, Maximum = int.MaxValue, Increment = 1, FormatString = "0", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _trialButton = new() { Content = "试看", Padding = new Thickness(16, 5) };
    private readonly Button _previewButton = new() { Content = "预览去除", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private readonly ToggleButton _original = new() { Content = "原片", Padding = new Thickness(16, 5) };
    private readonly ToggleButton _processed = new() { Content = "处理后", Padding = new Thickness(16, 5) };
    private readonly Button _back = new() { Content = "继续调整", Padding = new Thickness(16, 5) };
    private readonly Button _discard = new() { Content = "放弃", Padding = new Thickness(16, 5) };
    private readonly Button _save = new() { Content = "保存", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private readonly Button _saveAs = new() { Content = "另存为…", Padding = new Thickness(16, 5) };
    private readonly Button _reveal = new() { Content = "在文件夹中显示", Padding = new Thickness(16, 5) };

    private string? _source;
    private string? _key;
    private bool _opening;
    private string? _savedPath;
    private MediaGeometry? _geometry;
    private EditSessionFile? _session;
    private bool _loading = true;
    private bool _syncing;
    private bool _closed;

    private Mode _mode = Mode.Edit;
    private CancellationTokenSource? _runCts;
    // Compare modes: the processed file, where it starts in the original, and which of the two plays.
    private string? _compareFile;
    private double _offset;
    private bool _showProcessed;
    private string? _trialFile;
    private (string Path, double At)? _pendingSeek;

    private EditService Svc => App.Current.Edit;
    private double Position => _player.State.Position.TotalSeconds;
    private double Duration => _geometry?.Duration ?? _player.State.Duration.TotalSeconds;

    public EditWindow(string? path)
    {
        // The edit window never plays sound (audio editing has its own tab).
        _player.SetMuted(true);
        Title = path == null ? "编辑器" : $"编辑器 · {Path.GetFileName(path)}";
        Width = 1280;
        Height = 800;
        MinWidth = 960;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TitleBarContent = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { Bar("打开…", OpenPickerAsync), Bar("设置", ShowSettingsAsync) },
        };

        BuildChoicePage();
        Content = _page;
        BuildVideoPage();
        Wire();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.DataTransfer.TryGetFiles() is not { } items)
                return;
            if (items.Select(f => f.TryGetLocalPath()).OfType<string>().FirstOrDefault(File.Exists) is { } dropped)
                OpenOrNew(dropped);
        });
        Opened += (_, _) =>
        {
            if (path != null)
                _ = OpenAsync(path);
        };
        Closing += (_, _) => CancelAll();
    }

    // ---- layout ----

    private Control _video = null!;

    private static Button Bar(string text, Func<Task> click)
    {
        var button = new Button
        {
            Content = text, Background = Brushes.Transparent, Padding = new Thickness(10, 4), Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => _ = click();
        return button;
    }

    private static void FillChoice(Button button, string title, string hint)
    {
        button.Width = 260;
        button.Height = 140;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = hint, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            },
        };
    }

    private void BuildChoicePage()
    {
        FillChoice(_cutChoice, "剪辑", "删除选定的时间段");
        FillChoice(_fixChoice, "修复", "去除台标、文字等画面区域");
        _cutChoice.Click += (_, _) => StartCut();
        _fixChoice.Click += (_, _) => StartFix();
        _openButton.Click += (_, _) => _ = OpenPickerAsync();
        _page.Content = new StackPanel
        {
            Spacing = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Children = { _cutChoice, _fixChoice } },
                _openButton,
                _choiceStatus,
            },
        };
    }

    private void BuildVideoPage()
    {
        var left = new Grid { RowDefinitions = new RowDefinitions("3*,2*"), RowSpacing = 12 };
        var boxesPanel = Titled("区域", _boxes);
        Grid.SetRow(boxesPanel, 1);
        left.Children.Add(Titled("选区", _list));
        left.Children.Add(boxesPanel);
        var right = Titled("范围", _ranges);
        _list.Margin = new Thickness(0);

        _toolbar.Children.Add(new TextBlock { Text = "间隔", VerticalAlignment = VerticalAlignment.Center });
        _toolbar.Children.Add(_interval);
        _toolbar.Children.Add(new TextBlock { Text = "阈值", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        _toolbar.Children.Add(_threshold);
        _toolbar.Children.Add(_thresholdText);
        _toolbar.IsEnabled = false;
        var run = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _runText, _runBar, _train, _matchesButton },
        };
        var toolbarRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(run, 1);
        toolbarRow.Children.Add(_toolbar);
        toolbarRow.Children.Add(run);

        _overlay.Width = 1920;
        _overlay.Height = 1080;
        var view = new VideoView { Player = _player, IsHitTestVisible = false };
        _overlayBox.Child = _overlay;
        _videoArea.Children.Add(view);
        _videoArea.Children.Add(_overlayBox);
        var videoArea = _videoArea;

        foreach (var b in new[] { _prevFrame, _play, _nextFrame })
        {
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            _playbar.Children.Add(b);
        }
        _playbar.Children.Add(_time);
        _playbar.IsEnabled = false;
        foreach (var b in new[] { _zoomOut, _zoomIn, _resetView })
        {
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
        }
        var zoom = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _zoomOut, _zoomText, _zoomIn, _resetView },
        };
        var playRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(zoom, 1);
        playRow.Children.Add(_playbar);
        playRow.Children.Add(zoom);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children = { _cancel, _ltxButton, _trialButton, _previewButton, _original, _processed, _discard, _back, _reveal, _saveAs, _save },
        };
        var info = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _status, _bar } };
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetColumn(buttons, 1);
        bottom.Children.Add(info);
        bottom.Children.Add(buttons);

        // Video, frame controls, selection settings, timeline (seeking), actions.
        var center = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto,Auto"), RowSpacing = 8, Margin = new Thickness(12, 0) };
        center.Children.Add(videoArea);
        Grid.SetRow(playRow, 1);
        center.Children.Add(playRow);
        Grid.SetRow(toolbarRow, 2);
        center.Children.Add(toolbarRow);
        Grid.SetRow(_timeline, 3);
        center.Children.Add(_timeline);
        Grid.SetRow(bottom, 4);
        center.Children.Add(bottom);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*,260"), Margin = new Thickness(0, 8, 0, 0) };
        Grid.SetColumn(center, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(center);
        grid.Children.Add(right);
        _video = grid;
        BuildLtxFlyout();
        UpdateUi();
    }

    private void BuildLtxFlyout()
    {
        var settings = App.Current.Settings;
        var panel = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "提示词" },
                _ltxPrompt,
                new TextBlock { Text = "只描述画面，写出文字或台标会让模型画出字；留空使用默认", Opacity = 0.6, FontSize = 12, Width = 360, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "种子", Margin = new Thickness(0, 6, 0, 0) },
                _ltxSeed,
            },
        };
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.TopEdgeAlignedRight };
        flyout.Opening += (_, _) =>
        {
            _ltxPrompt.Text = settings.Value.Edit.LtxPrompt;
            _ltxSeed.Value = settings.Value.Edit.LtxSeed;
        };
        flyout.Closed += (_, _) =>
        {
            var edit = settings.Value.Edit;
            var prompt = _ltxPrompt.Text?.Trim() ?? "";
            var seed = (int)(_ltxSeed.Value ?? 0);
            if (prompt == edit.LtxPrompt && seed == edit.LtxSeed) return;
            edit.LtxPrompt = prompt;
            edit.LtxSeed = seed;
            settings.Save();
        };
        _ltxButton.Flyout = flyout;
    }

    private static Control Titled(string title, Control body)
    {
        var panel = new DockPanel();
        var header = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Margin = new Thickness(2, 0, 0, 6) };
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(body);
        return panel;
    }

    // ---- wiring ----

    private void Wire()
    {
        _player.StateChanged += state => Dispatcher.UIThread.Post(() => Apply(state));

        _play.Click += (_, _) =>
        {
            if (_player.State.IsLoaded)
                _player.TogglePause();
        };
        _prevFrame.Click += (_, _) =>
        {
            if (_player.State.IsLoaded)
                _player.SeekFrame(forward: false);
        };
        _zoomIn.Click += (_, _) => ZoomAt(Center(), _zoom + ZoomStep);
        _zoomOut.Click += (_, _) => ZoomAt(Center(), _zoom - ZoomStep);
        _resetView.Click += (_, _) =>
        {
            _zoom = MinZoom;
            _pan = default;
            ApplyView();
        };
        _videoArea.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y == 0)
                return;
            ZoomAt(e.GetPosition(_videoArea), _zoom + (e.Delta.Y > 0 ? ZoomStep : -ZoomStep));
            e.Handled = true;
        };
        _videoArea.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(_videoArea).Properties.IsRightButtonPressed)
                return;
            _rightFrom = e.GetPosition(_videoArea);
            if (_zoom == MinZoom)
                return;
            _panFrom = e.GetPosition(_videoArea);
            e.Pointer.Capture(_videoArea);
            e.Handled = true;
        }, handledEventsToo: true);
        _videoArea.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_panFrom is not { } from)
                return;
            var at = e.GetPosition(_videoArea);
            _pan += at - from;
            _panFrom = at;
            ApplyView();
        }, handledEventsToo: true);
        _videoArea.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Right && _rightFrom is { } down)
            {
                _rightFrom = null;
                var up = e.GetPosition(_videoArea);
                if (Math.Abs(up.X - down.X) <= 4 && Math.Abs(up.Y - down.Y) <= 4
                    && _videoArea.TranslatePoint(up, _overlay) is { } at)
                    DeleteBoxAt(at);
            }
            if (_panFrom == null || e.InitialPressMouseButton != MouseButton.Right)
                return;
            _panFrom = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }, handledEventsToo: true);
        _videoArea.AddHandler(PointerCaptureLostEvent, (_, _) => _panFrom = null, handledEventsToo: true);
        _videoArea.SizeChanged += (_, _) => ApplyView();

        _nextFrame.Click += (_, _) =>
        {
            if (_player.State.IsLoaded)
                _player.SeekFrame(forward: true);
        };

        _timeline.SeekRequested += t => SeekTo(t);
        _timeline.TrackClicked += id =>
        {
            if (_mode == Mode.Edit && _list.Slots.FirstOrDefault(s => s.Definition?.Id == id) is { } slot)
                (_list.Content as ListBox)!.SelectedItem = slot;
        };

        _overlay.DrawStarted += () => _player.Pause();
        _overlay.BoxDrawn += rect => _ = OnBoxDrawnAsync(rect);
        _overlay.EraseDrawn += OnEraseDrawn;

        _list.SelectionChanged += OnSelectionChanged;
        _list.DeleteRequested += OnDeleteRequested;
        _list.Renamed += (slot, text) =>
        {
            if (slot.Definition is not { } d)
                return;
            d.Name = text;
            d.Renamed = true;
            slot.Refresh();
            Save();
        };
        _list.ModeSwitched += OnModeSwitched;

        _ranges.SeekRequested += r =>
        {
            _player.Pause();
            SeekTo(r.Start);
        };
        _ranges.DeleteRequested += r =>
        {
            if (_list.Selected is not { Definition: { } d } slot)
                return;
            // Back to the matches: the accepted spans overlapping it are dropped.
            d.Accepted ??= slot.Ranges.Select(x => new[] { x.Start, x.End }).ToList();
            d.Accepted.RemoveAll(a => a[0] < r.End && a[1] > r.Start);
            SetRanges(slot);
            Save();
            RefreshViews();
        };

        _interval.SelectionChanged += (_, _) =>
        {
            if (_syncing || _list.Selected is not { Definition: { } d } slot || _interval.SelectedIndex < 0)
                return;
            // Takes effect at the next 训练 / 扫描.
            d.Interval = Intervals[_interval.SelectedIndex].Value;
            Save();
            UpdateRun();
        };
        _threshold.ValueChanged += (_, e) =>
        {
            // Snap away float noise (0.35000000000000003).
            var v = Math.Round(Math.Round(e.NewValue / 0.05) * 0.05, 6);
            _thresholdText.Text = v.ToString("0.00");
            if (_syncing || _list.Selected is not { Definition: { } d } slot)
                return;
            // Only the ranges are recomputed here: the scan keeps everything above the floor.
            d.Threshold = v;
            SetRanges(slot);
            Save();
            RefreshViews();
        };

        // One button for all selections: stops every run, or starts only the selections whose input changed.
        _train.Click += (_, _) =>
        {
            if (_runs.Count > 0)
            {
                foreach (var slot in _runs.Keys.ToList())
                {
                    CancelRun(slot);
                    slot.Busy = null;
                    slot.BusyText = null;
                }
            }
            else
                foreach (var slot in _list.Slots.Where(NeedsRun).ToList())
                    _ = ProcessSelectionAsync(slot);
            UpdateUi();
        };
        _matchesButton.Click += (_, _) => OpenMatches();
        _boxes.SeekRequested += box => SeekTo(box.At);
        _boxes.DeleteRequested += OnBoxDeleted;

        _cancel.Click += (_, _) => _runCts?.Cancel();
        _trialButton.Click += (_, _) => _ = TrialAsync(clip: true);
        _previewButton.Click += (_, _) => _ = TrialAsync(clip: false);
        _original.Click += (_, _) => SwitchTo(processed: false);
        _processed.Click += (_, _) => SwitchTo(processed: true);
        _back.Click += (_, _) => BackToEdit();
        _discard.Click += (_, _) => Discard();
        _save.Click += (_, _) => _ = SaveAsync(null);
        _saveAs.Click += (_, _) => _ = SaveAsAsync();
        _reveal.Click += (_, _) => { if (_savedPath != null) EditorOutput.Reveal(_savedPath); };
    }

    private Point Center() => new(_videoArea.Bounds.Width / 2, _videoArea.Bounds.Height / 2);

    /// <summary>Changes the zoom keeping the picture point under <paramref name="at"/> in place.</summary>
    private void ZoomAt(Point at, int zoom)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (zoom == _zoom)
            return;
        var c = (Vector)Center();
        var m = (Vector)at - c;
        _pan = m - (m - _pan) * (zoom / (double)_zoom);
        _zoom = zoom;
        ApplyView();
    }

    /// <summary>Clamps the pan so the picture never leaves an edge empty, then applies the view to mpv and the overlay.</summary>
    private void ApplyView()
    {
        var area = _videoArea.Bounds.Size;
        var z = _zoom / 100.0;
        if (area.Width > 0 && area.Height > 0 && _overlay.Width > 0 && _overlay.Height > 0)
        {
            var fit = Math.Min(area.Width / _overlay.Width, area.Height / _overlay.Height);
            var (w, h) = (_overlay.Width * fit * z, _overlay.Height * fit * z);
            var (mx, my) = (Math.Max(0, (w - area.Width) / 2), Math.Max(0, (h - area.Height) / 2));
            _pan = new Vector(Math.Clamp(_pan.X, -mx, mx), Math.Clamp(_pan.Y, -my, my));
            // mpv pans in fractions of the zoomed video size; the overlay is scaled about the area's centre.
            _view = (Math.Log2(z), _pan.X / w, _pan.Y / h);
            // At most one update per displayed frame, however fast the mouse reports.
            if (!_viewQueued && TopLevel.GetTopLevel(this) is { } top)
            {
                _viewQueued = true;
                top.RequestAnimationFrame(_ =>
                {
                    _viewQueued = false;
                    _player.SetView(_view.Zoom, _view.X, _view.Y);
                });
            }
        }
        _overlayBox.RenderTransform = _zoom == MinZoom ? null
            : new MatrixTransform(Matrix.CreateScale(z, z) * Matrix.CreateTranslation(_pan.X, _pan.Y));
        _zoomText.Text = $"{_zoom}%";
        _zoomOut.IsEnabled = _zoom > MinZoom;
        _zoomIn.IsEnabled = _zoom < MaxZoom;
        _resetView.IsVisible = _zoom != MinZoom;
    }

    /// <summary>Seeks to an absolute time of the original (a processed clip starts at _offset).</summary>
    private void SeekTo(double seconds)
    {
        var t = Math.Clamp(seconds, 0, Math.Max(0, Duration)) - (Absolute(0));
        var length = _player.State.Duration.TotalSeconds;
        _player.Seek(TimeSpan.FromSeconds(Math.Clamp(t, 0, length > 0 ? length : double.MaxValue)));
    }

    private static string Format(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    private double Absolute(double t) => _mode == Mode.Clip && _showProcessed ? _offset + t : t;

    private void Apply(PlaybackState state)
    {
        if (_closed)
            return;
        if (_pendingSeek is { } p && state.IsLoaded && SamePath(state.Path, p.Path))
        {
            _pendingSeek = null;
            _player.Seek(TimeSpan.FromSeconds(p.At));
        }
        _play.Content = state.IsLoaded && !state.IsPaused ? "⏸" : "▶";
        var duration = state.Duration.TotalSeconds;
        var position = state.Position.TotalSeconds;
        _time.Text = $"{Format(position)} / {Format(duration)}";
        _timeline.Position = Absolute(position);
        RefreshOverlay();
    }

    private static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Opens a file paused, and goes to <paramref name="at"/> once it has loaded.</summary>
    private void OpenAt(string path, double at)
    {
        _player.Pause();
        if (_player.State.IsLoaded && SamePath(_player.State.Path, path))
        {
            _player.Seek(TimeSpan.FromSeconds(at));
            return;
        }
        _pendingSeek = (path, at);
        _player.Open(path);
    }

    // ---- opening ----

    private async Task OpenPickerAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "打开视频", AllowMultiple = false });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            OpenOrNew(path);
    }

    /// <summary>This window takes the file when it is still empty; otherwise a new window does.</summary>
    private void OpenOrNew(string path)
    {
        if (_source == null && !_opening)
            _ = OpenAsync(path);
        else
            new EditWindow(path).Show();
    }

    private async Task ShowSettingsAsync()
    {
        await new EditorSettingsWindow().ShowDialog(this);
        if (!_closed)
        {
            UpdateUi();
            SyncToolbar();
        }
    }

    private async Task OpenAsync(string path)
    {
        _opening = true;
        _openButton.IsEnabled = false;
        _choiceStatus.Text = "正在读取";
        try
        {
            if (!File.Exists(path))
            {
                _choiceStatus.Text = $"找不到文件：{path}";
                return;
            }
            var full = Path.GetFullPath(path);
            var geometry = await Svc.InfoAsync(full, _lifetime.Token);
            if (_closed)
                return;
            _source = full;
            _key = EditorPaths.SessionKey(full);
            _geometry = geometry;
            Title = $"编辑器 · {Path.GetFileName(full)}";
            _choiceStatus.Text = "";
            _openButton.IsVisible = false;
            _cutChoice.IsEnabled = _fixChoice.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"打开 {Path.GetFileName(path)} 失败：{e.Message}");
            if (!_closed)
                _choiceStatus.Text = $"打开失败：{e.Message}";
        }
        finally
        {
            _opening = false;
            if (_source == null)
                _openButton.IsEnabled = true;
        }
    }

    private void StartCut()
    {
        if (_source == null || _geometry == null || _key == null)
            return;
        _cutPage = new CutPage(_source, _key, _geometry);
        _page.Content = _cutPage;
    }

    /// <summary>修复: the video page with an empty selection list; the player is opened only now.</summary>
    private void StartFix()
    {
        if (_source == null || _geometry is not { } geometry)
            return;
        _overlay.Width = geometry.Width;
        _overlay.Height = geometry.Height;
        ApplyView();
        _player.Pause();
        _player.Open(_source);
        _session = new EditSessionFile();
        _list.Slots.Clear();
        _list.EnsureEmptySlot();
        _loading = false;
        _page.Content = _video;
        UpdateUi();
        RefreshViews();
    }

    private static Bitmap LoadBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        return new Bitmap(stream);
    }

    // ---- selections ----

    /// <summary>Detected ranges from the samples, split into the used ones (范围) and the matches not added yet.</summary>
    private void SetRanges(SelectionSlot slot)
    {
        if (slot.Definition is not { } d || _geometry is not { } g)
        {
            slot.Ranges = slot.Matches = [];
            return;
        }
        var ranges = EditRanges.FromSamples(slot.Samples, d.Threshold, d.Interval, g.Fps, g.Duration);
        ranges = EditRanges.Subtract(ranges, d.Excluded.Select(e => (e[0], e[1])).ToList(), g.Fps);
        (slot.Ranges, slot.Matches) = EditRanges.Split(ranges, d.Accepted);
    }

    private static void ClearRanges(SelectionSlot slot) => slot.Ranges = slot.Matches = [];

    private void OpenMatches()
    {
        if (_matchWindow != null)
        {
            _matchWindow.Activate();
            return;
        }
        var window = new MatchWindow(() => _list.Slots);
        window.SeekRequested += item =>
        {
            if (_mode != Mode.Edit || !_list.Slots.Contains(item.Slot))
                return;
            if (_list.Selected != item.Slot)
                (_list.Content as ListBox)!.SelectedItem = item.Slot;
            _player.Pause();
            SeekTo(item.Range.Start);
        };
        window.AddRequested += items =>
        {
            if (_mode != Mode.Edit)
                return;
            foreach (var group in items.GroupBy(i => i.Slot))
            {
                if (group.Key.Definition is not { } d)
                    continue;
                d.Accepted ??= [];
                d.Accepted.AddRange(group.Select(i => new[] { i.Range.Start, i.Range.End }));
                SetRanges(group.Key);
            }
            Save();
            RefreshViews();
        };
        window.Closed += (_, _) => _matchWindow = null;
        _matchWindow = window;
        window.Show(this);
    }

    private void Save()
    {
        if (_session == null || _loading)
            return;
        // One-shot: kept in memory only, nothing is written to disk.
        _session.Selections = _list.Slots.Where(s => s.Definition != null && s.IsKept).Select(s => s.Definition!).ToList();
    }

    private void OnSelectionChanged(SelectionSlot? previous, SelectionSlot? current)
    {
        if (_loading || _session == null)
            return;
        if (previous != null)
        {
            // Deselected without a box or a name of its own: back to an empty slot.
            if (!previous.IsKept)
            {
                CancelRun(previous);
                previous.Definition = null;
                previous.State = SlotState.Empty;
                previous.Thumbnail = null;
                previous.Samples = [];
                ClearRanges(previous);
                previous.Busy = null;
                previous.BusyText = null;
            }
        }
        if (current is { State: SlotState.Empty } && _geometry is { } g)
        {
            var edit = App.Current.Settings.Value.Edit;
            // The lowest number not in use, so clicking through empty slots does not count up.
            var names = _list.Slots.Where(s => s != current && s.Definition != null).Select(s => s.Name).ToHashSet();
            var number = 1;
            while (names.Contains(number == 1 ? "新选区" : $"新选区{number}"))
                number++;
            current.Definition = new SelectionDefinition
            {
                Name = number == 1 ? "新选区" : $"新选区{number}",
                Mode = SelectionMode.Detector,
                Interval = edit.EffectiveInterval,
                Threshold = edit.Threshold,
            };
            current.Color = SelectionSlot.NextColor();
            current.SourceSize = new Size(g.Width, g.Height);
            current.State = SlotState.Fresh;
        }
        Save();
        // After the ListBox has finished its selection change: the slot list is edited here.
        Dispatcher.UIThread.Post(_list.EnsureEmptySlot);
        _ranges.Show(current);
        _boxes.Show(current);
        Watch(current);
        SyncToolbar();
        UpdateUi();
        RefreshViews();
    }

    private void OnDeleteRequested(SelectionSlot slot)
    {
        CancelRun(slot);
        var wasSelected = _list.Selected == slot;
        // Deselect first: removing the selected item raises SelectionChanged inside the collection change, and its
        // handler adds empty slots to the same collection, which leaves the ListBox showing the removed card.
        if (wasSelected)
            (_list.Content as ListBox)!.SelectedItem = null;
        _list.Slots.Remove(slot);
        if (wasSelected)
        {
            _ranges.Show(null);
            _boxes.Show(null);
            Watch(null);
        }
        Save();
        _list.EnsureEmptySlot();
        SyncToolbar();
        UpdateUi();
        RefreshViews();
    }

    private void OnModeSwitched(SelectionSlot slot, SelectionMode mode)
    {
        if (slot.Definition is not { } d || _mode != Mode.Edit)
            return;
        d.ModeChosen = true;
        d.Mode = mode;
        d.RunKey = null;   // the results are cleared, so even switching back needs a run (cached by the engine, so quick)
        slot.Samples = [];
        ClearRanges(slot);
        if (d.Boxes.Count > 0)
        {
            slot.State = SlotState.Drawn;
            _ = LoadThumbnailAsync(slot, d.Boxes[0].At);
        }
        else
            slot.State = SlotState.Fresh;   // waiting for the user to draw a box
        // Results of the old type no longer apply; the user starts the new one with 训练 / 扫描.
        CancelRun(slot);
        slot.Busy = null;
        slot.BusyText = null;
        slot.Refresh();
        Save();
        SyncToolbar();
        UpdateUi();
        RefreshViews();
    }

    private async Task OnBoxDrawnAsync(Rect rect)
    {
        if (_mode != Mode.Edit || _list.Selected is not { Definition: { } d } slot)
            return;
        var at = Position;
        var first = d.Boxes.Count == 0;
        d.Boxes.Add(new BoxAt(at, (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height));
        slot.State = SlotState.Drawn;
        slot.Refresh();
        if (first)
            _ = LoadThumbnailAsync(slot, at);
        Save();
        SyncToolbar();
        UpdateUi();
        RefreshViews();
        // Only the type is guessed from the first box; training and scanning wait for the button.
        if (first && !d.ModeChosen)
            await SuggestModeAsync(slot);
    }

    private async Task SuggestModeAsync(SelectionSlot slot)
    {
        if (_source == null || slot.Definition is not { Boxes: [var box, ..] } d)
            return;
        try
        {
            slot.BusyText = "正在分析类型";
            var suggested = await Svc.SuggestModeAsync(_source, box, d.Interval, _lifetime.Token);
            if (!d.ModeChosen && slot.Definition == d && d.Mode != suggested)
            {
                d.Mode = suggested;
                slot.Refresh();
                Save();
                UpdateUi();
                RefreshViews();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (slot.BusyText == "正在分析类型")
                slot.BusyText = null;
        }
    }

    /// <summary>The user's boxes shown on the picture now: all of an area, those near their moment for a target.</summary>
    private static bool Shown(SelectionDefinition d, BoxAt b, double t) => d.Mode == SelectionMode.Area || Math.Abs(t - b.At) <= 0.5;

    /// <summary>Right click on the picture: deletes the topmost shown box of the selected selection under the pointer.</summary>
    private void DeleteBoxAt(Point at)
    {
        if (!_overlay.CanDraw || _list.Selected is not { Definition: { } d })
            return;
        var t = Position;
        var hit = d.Boxes.LastOrDefault(b => Shown(d, b, t) && new Rect(b.X, b.Y, b.W, b.H).Contains(at));
        if (hit != null)
            OnBoxDeleted(hit);
    }

    /// <summary>Alt-drag: cuts the rectangle out of the shown boxes of the selected selection.</summary>
    private void OnEraseDrawn(Rect rect)
    {
        if (_mode != Mode.Edit || _list.Selected is not { Definition: { } d } slot)
            return;
        var t = Position;
        var first = d.Boxes.FirstOrDefault();
        var boxes = BoxErase.Apply(d.Boxes, b => Shown(d, b, t), (int)rect.X, (int)rect.Y, (int)Math.Ceiling(rect.Width), (int)Math.Ceiling(rect.Height));
        if (boxes.SequenceEqual(d.Boxes))
            return;
        d.Boxes.Clear();
        d.Boxes.AddRange(boxes);
        AfterBoxesRemoved(slot, d, firstChanged: d.Boxes.FirstOrDefault() != first);
    }

    private void OnBoxDeleted(BoxAt box)
    {
        if (_mode != Mode.Edit || _list.Selected is not { Definition: { } d } slot)
            return;
        var index = d.Boxes.IndexOf(box);
        if (index < 0)
            return;
        d.Boxes.RemoveAt(index);
        AfterBoxesRemoved(slot, d, firstChanged: index == 0);
    }

    private void AfterBoxesRemoved(SelectionSlot slot, SelectionDefinition d, bool firstChanged)
    {
        if (d.Boxes.Count == 0)
        {
            // Nothing left to train or scan from.
            CancelRun(slot);
            d.Weights = null;
            d.ScanFile = null;
            d.RunKey = null;
            d.Accepted = [];
            d.Excluded.Clear();
            slot.Samples = [];
            ClearRanges(slot);
            slot.Thumbnail = null;
            slot.Busy = null;
            slot.BusyText = null;
            slot.State = SlotState.Fresh;
        }
        else if (firstChanged)
            _ = LoadThumbnailAsync(slot, d.Boxes[0].At);
        slot.Refresh();
        Save();
        SyncToolbar();
        UpdateUi();
        RefreshViews();
    }

    /// <summary>The toolbar's status follows the selected selection.</summary>
    private void Watch(SelectionSlot? slot)
    {
        if (_watched != null)
            _watched.PropertyChanged -= OnWatchedChanged;
        _watched = slot;
        if (slot != null)
            slot.PropertyChanged += OnWatchedChanged;
        UpdateRun();
    }

    private void OnWatchedChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateRun();

    /// <summary>Drawn, has what it needs, and its last run was on different input (or never ran).</summary>
    private static bool NeedsRun(SelectionSlot slot) =>
        slot is { State: SlotState.Drawn, Definition: { } d }
        && d.Boxes.Count > 0
        && d.RunKey != d.CurrentRunKey();

    private void UpdateRun()
    {
        var slot = _list.Selected;
        var running = _runs.Count > 0;
        var pending = _list.Slots.Where(NeedsRun).ToList();
        _train.Content = running ? "停止" : pending.Count == 0 || pending.Any(s => s.Mode == SelectionMode.Detector) ? "训练" : "扫描";
        _train.IsEnabled = _mode == Mode.Edit && _runCts == null && _source != null && _geometry != null
                           && (running || pending.Count > 0);
        _matchesButton.IsEnabled = _mode == Mode.Edit && _list.Slots.Any(s => s.Matches.Count > 0);
        _runText.Text = slot != null && !string.IsNullOrEmpty(slot.BusyText) ? slot.BusyText
            : running ? $"{_runs.Count} 个选区处理中"
            : slot?.Summary ?? "";
        _runBar.IsVisible = slot?.Busy is not null;
        if (slot?.Busy is { } busy)
        {
            _runBar.IsIndeterminate = double.IsNaN(busy);
            _runBar.Value = double.IsNaN(busy) ? 0 : busy;
        }
    }

    private async Task LoadThumbnailAsync(SelectionSlot slot, double at)
    {
        if (_source == null || slot.Definition is not { } d)
            return;
        try
        {
            var path = await Svc.ThumbnailAsync(_key!, _source, d.Id, at, _lifetime.Token);
            if (slot.Definition != d)
                return;
            var bitmap = await Task.Run(() => LoadBitmap(path));
            slot.Thumbnail = bitmap;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Warning("Edit", $"取预览帧失败：{e.Message}");
        }
    }

    private void CancelRun(SelectionSlot slot)
    {
        if (_runs.Remove(slot, out var cts))
            cts.Cancel();
    }

    /// <summary>训练 / 扫描: trains (targets) on all boxes, scans, and fills in the ranges as samples come in.</summary>
    private async Task ProcessSelectionAsync(SelectionSlot slot)
    {
        if (_source == null || slot.Definition is not { } d)
            return;
        CancelRun(slot);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _runs[slot] = cts;
        var ct = cts.Token;
        var source = _source;
        var sha = _key!;
        var runKey = d.CurrentRunKey();
        slot.Busy = double.NaN;
        slot.BusyText = "";
        var progress = new Progress<EngineProgress>(p =>
        {
            if (ct.IsCancellationRequested)
                return;
            slot.Busy = p.Done ?? double.NaN;
            slot.BusyText = p.Text;
        });
        var live = true;
        try
        {
            if (d.Boxes.Count == 0)
                return;
            if (d.Mode == SelectionMode.Detector)
                d.Weights = await Svc.TrainAsync(sha, source, d.Boxes.ToList(), d.Interval, progress, ct);

            // New results start as matches; spans added before stay added. Old sessions used everything: start over.
            d.Accepted ??= [];
            slot.Samples = [];
            ClearRanges(slot);
            var seen = new List<ScanSample>();
            void OnSample(ScanSample s) => Dispatcher.UIThread.Post(() =>
            {
                if (!live || ct.IsCancellationRequested)
                    return;
                seen.Add(s);
                if (seen.Count % 8 != 0)
                    return;
                slot.Samples = seen.ToList();
                SetRanges(slot);
                RefreshViews();
            });
            var (file, samples) = await Task.Run(() => Svc.ScanAsync(sha, source, d, progress, OnSample, ct));
            live = false;
            d.ScanFile = file;
            d.RunKey = runKey;
            slot.Samples = samples;
            SetRanges(slot);
            Save();
            RefreshViews();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"处理选区 {d.Name} 失败：{e.Message}");
            if (_runs.GetValueOrDefault(slot) == cts)
            {
                slot.Busy = null;
                slot.BusyText = $"失败：{e.Message}";
            }
            return;
        }
        finally
        {
            live = false;
            if (_runs.GetValueOrDefault(slot) == cts)
            {
                _runs.Remove(slot);
                slot.Busy = null;
                if (slot.BusyText?.StartsWith("失败") != true)
                    slot.BusyText = null;
            }
            cts.Dispose();
            UpdateRun();
        }
    }

    // ---- toolbar, overlay, timeline ----

    private void SyncToolbar()
    {
        _syncing = true;
        // Without a selection show the Settings defaults (the controls are disabled then).
        var defaults = App.Current.Settings.Value.Edit;
        var (interval, threshold) = _list.Selected is { Definition: { } d }
            ? (d.Interval, d.Threshold)
            : (defaults.EffectiveInterval, defaults.Threshold);
        var index = Array.FindIndex(Intervals, i => Math.Abs(i.Value - interval) < 1e-6);
        _interval.SelectedIndex = index < 0 ? 2 : index;
        _threshold.Value = threshold;
        _thresholdText.Text = threshold.ToString("0.00");
        _syncing = false;
    }

    private void RefreshViews()
    {
        RefreshOverlay();
        RefreshTimeline();
        _matchWindow?.Refresh();
        UpdateUi();   // 试看/预览去除 depend on whether any range exists
    }

    private void RefreshTimeline()
    {
        var tracks = _list.Slots.Where(s => s is { State: SlotState.Drawn, Definition: not null })
            .Select(s => new TimelineTrack(s.Definition!.Id, s.Color, s.Ranges.Select(r => (r.Start, r.End)).ToList(), s.IsSelected,
                s.Matches.Select(r => (r.Start, r.End)).ToList()))
            .ToList();
        _timeline.Set(tracks, Duration);
    }

    private void RefreshOverlay()
    {
        var shapes = new List<OverlayShape>();
        if (_mode == Mode.Edit && _geometry is { } g)
        {
            var t = Position;
            // Only the selected selection is marked on the picture.
            if (_list.Selected is { State: SlotState.Drawn, Definition: { } d } slot)
                foreach (var det in EditRanges.At(slot.Samples, t, d.Threshold, d.Interval, g.Fps))
                    shapes.Add(new OverlayShape(slot.Color, new Rect(det.X, det.Y, det.W, det.H),
                        det.Polygon?.Select(p => new Point(p.X, p.Y)).ToList(), false, true));
            // The user's boxes: always for an area, only near the moment each was drawn for a target.
            if (_list.Selected is { Definition: { } sd } sel)
                foreach (var box in sd.Boxes.Where(b => Shown(sd, b, t)))
                    shapes.Add(new OverlayShape(sel.Color, new Rect(box.X, box.Y, box.W, box.H), null, true, true));
        }
        _overlay.Set(shapes);
    }

    private void UpdateUi()
    {
        var ready = _source != null && _geometry != null;
        var edit = _mode == Mode.Edit;
        var running = _runCts != null;
        var free = ready && edit && !running;
        _list.IsEnabled = _ranges.IsEnabled = free;
        // The timeline is the only seek bar, so it also works while comparing.
        _timeline.IsEnabled = ready && !running;
        _toolbar.IsEnabled = free && _list.Selected is { State: SlotState.Drawn };
        _overlay.CanDraw = free && _list.Selected is { Definition: not null };
        _playbar.IsEnabled = ready && !running;
        _trialButton.IsVisible = _previewButton.IsVisible = edit;
        _ltxButton.IsVisible = edit && App.Current.Settings.Value.Edit.Engine == "ltx";
        _ltxButton.IsEnabled = free;
        _trialButton.IsEnabled = _previewButton.IsEnabled = free && _list.Slots.Any(s => s.Ranges.Count > 0);
        _cancel.IsVisible = running;
        _original.IsVisible = _processed.IsVisible = _back.IsVisible = !edit;
        _discard.IsVisible = _save.IsVisible = _saveAs.IsVisible = _mode == Mode.Trial;
        _reveal.IsVisible = _mode == Mode.Trial && _savedPath != null;
        _original.IsEnabled = _processed.IsEnabled = _back.IsEnabled = _discard.IsEnabled = _save.IsEnabled = _saveAs.IsEnabled = _reveal.IsEnabled = !running;
        _original.IsChecked = !_showProcessed;
        _processed.IsChecked = _showProcessed;
        UpdateRun();
    }

    // ---- trial and saving ----

    private void BeginRun()
    {
        _runCts = new CancellationTokenSource();
        _bar.IsVisible = true;
        _bar.IsIndeterminate = true;
        UpdateUi();
    }

    private void EndRun()
    {
        _runCts?.Dispose();
        _runCts = null;
        _bar.IsVisible = false;
        UpdateUi();
    }

    private Progress<EngineProgress> RunProgress() => new(p =>
    {
        _bar.IsIndeterminate = p.Done == null;
        _bar.Value = p.Done ?? 0;
        _status.Text = p.Done is { } done ? $"{p.Text}  {done:P0}" : p.Text;
    });

    private async Task TrialAsync(bool clip)
    {
        if (_source == null || _geometry is not { } g || _mode != Mode.Edit || _runCts != null)
            return;
        var used = _list.Slots.Where(s => s is { State: SlotState.Drawn, Definition: not null } && s.Ranges.Count > 0)
            .Select(s => (s.Definition!, s.Ranges)).ToList();
        if (used.Count == 0)
        {
            _status.Text = "没有可去除的范围";
            return;
        }
        var at = Position;
        (double Start, double End)? span = clip ? EditRanges.TrialSpan(_ranges.Chosen, at, g.Duration) : null;
        _player.Pause();
        BeginRun();
        _status.Text = "";
        try
        {
            var file = await Svc.RemoveAsync(_key!, _source, used, span, RunProgress(), _runCts!.Token);
            if (_closed)
                return;
            if (clip)
            {
                _compareFile = file;
                _offset = span!.Value.Start;
            }
            else
            {
                // A new preview replaces the previous one.
                if (_trialFile != null)
                    TryDelete(_trialFile);
                _trialFile = _compareFile = file;
                _savedPath = null;
                _offset = 0;
            }
            _mode = clip ? Mode.Clip : Mode.Trial;
            _showProcessed = true;
            _status.Text = clip ? "" : "预览已生成";
            RefreshOverlay();
            // Same picture position as in the editor (clip files start at the span).
            OpenAt(file, Math.Max(0, at - _offset));
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已取消";
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"去除 {Path.GetFileName(_source)} 失败：{e.Message}");
            _status.Text = $"失败：{e.Message}";
        }
        finally
        {
            EndRun();
        }
    }

    private void SwitchTo(bool processed)
    {
        if (_mode == Mode.Edit || _runCts != null || _compareFile == null || _source == null)
            return;
        if (processed != _showProcessed)
        {
            // Position in the original, whichever file shows now; the clip file starts at _offset in it.
            var original = _showProcessed ? _offset + Position : Position;
            _showProcessed = processed;
            OpenAt(processed ? _compareFile : _source, processed ? Math.Max(0, original - _offset) : original);
        }
        UpdateUi();
    }

    /// <summary>Back to editing: the original at the moment being looked at; a clip is deleted, a preview kept.</summary>
    private void BackToEdit()
    {
        if (_source == null || _runCts != null)
            return;
        var original = _showProcessed ? _offset + Position : Position;
        var clip = _mode == Mode.Clip ? _compareFile : null;
        _mode = Mode.Edit;
        _showProcessed = false;
        _compareFile = null;
        _status.Text = "";
        OpenAt(_source, original);
        if (clip != null)
            DeleteLater(clip);
        UpdateUi();
        SyncToolbar();
        RefreshViews();
    }

    /// <summary>Drops the preview of the whole file and goes back to editing.</summary>
    private void Discard()
    {
        if (_runCts != null)
            return;
        var trial = _trialFile;
        _trialFile = null;
        _savedPath = null;
        BackToEdit();
        if (trial != null)
            DeleteLater(trial);
    }

    private async Task SaveAsync(string? target)
    {
        if (_mode != Mode.Trial || _trialFile == null || _runCts != null || _source == null)
            return;
        var overwrite = target != null;
        var file = _trialFile;
        target ??= EditorOutput.NextFree(_source, "fixed", Path.GetExtension(file));
        BeginRun();
        _status.Text = "正在保存";
        var progress = new Progress<double>(p =>
        {
            _bar.IsIndeterminate = false;
            _bar.Value = p;
            _status.Text = $"正在保存  {p:P0}";
        });
        try
        {
            await EditorOutput.SaveCopyAsync(file, target, _source, overwrite, progress, _runCts!.Token);
            _savedPath = target;
            _status.Text = $"已保存：{target}";
            Log.Info("Edit", $"已保存 {target}");
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
                _status.Text = "已取消";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Error("Edit", $"保存 {target} 失败：{e.Message}");
            if (!_closed)
                _status.Text = $"保存失败：{e.Message}（可用「另存为…」换个位置）";
        }
        finally
        {
            EndRun();
        }
    }

    private async Task SaveAsAsync()
    {
        if (_mode != Mode.Trial || _trialFile == null || _runCts != null || _source == null)
            return;
        var path = await EditorOutput.PickSaveAsAsync(this, _source, "fixed", Path.GetExtension(_trialFile));
        if (path != null)
            await SaveAsync(path);
    }

    // ---- closing ----

    private void CancelAll()
    {
        _lifetime.Cancel();
        _runCts?.Cancel();
        foreach (var cts in _runs.Values)
            cts.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        CancelAll();
        _cutPage?.Shutdown();
        _player.Dispose();
        // Trial files, models and scans of this one-shot edit go away.
        var (svc, key) = (Svc, _key);
        if (key != null)
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                try
                {
                    svc.Sessions.Delete(key);
                }
                catch (Exception ex)
                {
                    Log.Warning("Edit", $"删除编辑会话失败：{ex.Message}");
                }
            });
        // A clip is only a comparison; the preview of the whole file stays with the session.
        if (_mode == Mode.Clip && _compareFile != null)
            TryDelete(_compareFile);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e)
        {
            Log.Warning("Edit", $"删除 {path} 失败：{e.Message}");
        }
    }

    /// <summary>The player may still hold the file for a moment after it was switched away.</summary>
    private static void DeleteLater(string path) => _ = Task.Run(async () =>
    {
        await Task.Delay(1500);
        TryDelete(path);
    });
}
