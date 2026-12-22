using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Playback;
using DoushaMediaCenter.Playback.Mpv;
using DoushaMediaEditor;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 剪辑: mark time ranges on the original, delete them with a smart cut (EditService.CutAsync), review the result
/// against the original and save it as a new file (EditorOutput). Owns its player; the window calls <see cref="Shutdown"/> when it closes.
/// </summary>
public sealed class CutPage : UserControl, IEditPage
{
    private sealed record Item(double Start, double End);

    private static readonly Color Mark = Color.Parse("#E5484D");

    private readonly string _key;
    private readonly string _source;
    private readonly MediaGeometry _geometry;
    private readonly MpvPlayer _player = new();
    private readonly CancellationTokenSource _lifetime = new();

    private readonly SelectionTimeline _timeline = new();
    private readonly ListBox _list = new();
    private readonly TextBlock _empty = new()
    {
        Text = "没有删除的时间段", Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
    };
    private readonly TextBlock _summary = new() { Opacity = 0.7, Margin = new Thickness(2, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button _prevFrame = new() { Content = Icons.Of(Material.Icons.MaterialIconKind.SkipPrevious, 20), Width = 48, Height = 32, Focusable = false };
    private readonly Button _play = new() { Content = Icons.Of(Material.Icons.MaterialIconKind.Play, 20), Width = 48, Height = 32, Focusable = false, Classes = { "accent" } };
    private readonly Button _nextFrame = new() { Content = Icons.Of(Material.Icons.MaterialIconKind.SkipNext, 20), Width = 48, Height = 32, Focusable = false };
    private readonly TextBlock _time = new()
    {
        VerticalAlignment = VerticalAlignment.Center, Text = "00:00:00.000 / 00:00:00.000", Margin = new Thickness(8, 0, 0, 0),
        FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
    };
    private readonly Button _prevCut = new() { Content = Icons.Of(Material.Icons.MaterialIconKind.ArrowLeft, 20), Width = 48, Height = 32, Focusable = false };
    private readonly Button _nextCut = new() { Content = Icons.Of(Material.Icons.MaterialIconKind.ArrowRight, 20), Width = 48, Height = 32, Focusable = false };
    private readonly TextBlock _cutText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _playbar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _markIn = new() { Content = "起点", Padding = new Thickness(16, 5), Focusable = false };
    private readonly Button _markOut = new() { Content = "终点", Padding = new Thickness(16, 5), Focusable = false };
    private readonly Button _add = new() { Content = "删除这段", Padding = new Thickness(16, 5), Focusable = false };
    private readonly TextBlock _markText = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
    private readonly ToggleButton _skip = new() { Content = "跳过已删除", Padding = new Thickness(16, 5), Focusable = false, IsChecked = true };
    private readonly StackPanel _markRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly Button _output = new() { Content = "输出", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private readonly Button _cancel = new() { Content = "取消", Padding = new Thickness(16, 5), IsVisible = false };
    private readonly ToggleButton _original = new() { Content = "原片", Padding = new Thickness(16, 5) };
    private readonly ToggleButton _cutShown = new() { Content = "剪辑后", Padding = new Thickness(16, 5) };
    private readonly Button _back = new() { Content = "继续调整", Padding = new Thickness(16, 5) };
    private readonly Button _save = new() { Content = "保存", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private readonly Button _saveAs = new() { Content = "另存为…", Padding = new Thickness(16, 5) };
    private readonly Button _reveal = new() { Content = "在文件夹中显示", Padding = new Thickness(16, 5) };

    private List<(double Start, double End)> _removed = [];
    private double? _in, _out;
    private bool _review;
    private bool _showCut;
    private string? _cutFile;
    private string? _savedPath;
    private List<(double Start, double End)> _cutRemoved = [];
    private CancellationTokenSource? _runCts;
    private (string Path, double At)? _pendingSeek;
    private (string Path, double At)? _suspended;
    private long _lastSkip;
    private bool _opened;
    private bool _closed;
    private TopLevel? _top;

    // Allowed cut points (audio and video cut at the same moment); null = any frame. Marks wait until it is known.
    private IReadOnlyList<double>? _grid;
    private bool _gridReady;

    // The cut point last jumped to: where the player is going until it reports being there.
    private (double At, long Time)? _jump;

    private EditService Svc => App.Current.Edit;
    private double Duration => _geometry.Duration;

    /// <param name="removed">Ranges already marked.</param>
    public CutPage(string source, string sessionKey, MediaGeometry geometry, IReadOnlyList<(double Start, double End)>? removed = null)
    {
        _removed = removed?.ToList() ?? [];
        _source = source;
        _key = sessionKey;
        _geometry = geometry;
        // Editing never plays sound.
        _player.SetMuted(true);
        Content = Build();
        Wire();
        Refresh();
    }

    public bool Running => _runCts != null;

    public bool HasWork => Running || _review || _removed.Count > 0 || _in != null || _out != null;

    /// <summary>The ranges marked for deletion.</summary>
    public IReadOnlyList<(double Start, double End)> Removed => _removed;

    public void Leave() => _player.Pause();

    /// <summary>Lets go of the original while it is replaced.</summary>
    public void Suspend()
    {
        _suspended = (_player.State.Path ?? _source, _player.State.Position.TotalSeconds);
        _player.Stop();
    }

    public void Resume()
    {
        if (_suspended is not { } at || _closed)
            return;
        _suspended = null;
        _pendingSeek = at;
        _player.Pause();
        _player.Open(at.Path);
    }

    // ---- layout ----

    private Control Build()
    {
        var video = new Panel
        {
            Background = Brushes.Black, ClipToBounds = true,
            Children = { new VideoView { Player = _player, IsHitTestVisible = false } },
        };
        foreach (var b in new[] { _prevFrame, _play, _nextFrame, _prevCut, _nextCut })
        {
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.VerticalContentAlignment = VerticalAlignment.Center;
            _playbar.Children.Add(b);
        }
        ToolTip.SetTip(_prevFrame, "上一帧");
        ToolTip.SetTip(_nextFrame, "下一帧");
        ToolTip.SetTip(_prevCut, "上一个可剪切的点（←）");
        ToolTip.SetTip(_nextCut, "下一个可剪切的点（→）");
        _playbar.Children.Add(_time);
        _playbar.Children.Add(_cutText);
        foreach (var c in new Control[] { _markIn, _markOut, _add, _markText, _skip })
            _markRow.Children.Add(c);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children = { _cancel, _output, _original, _cutShown, _back, _reveal, _saveAs, _save },
        };
        var info = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _status, _bar } };
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        Grid.SetColumn(buttons, 1);
        bottom.Children.Add(info);
        bottom.Children.Add(buttons);

        var center = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto,Auto,Auto"), RowSpacing = 8, Margin = new Thickness(0, 0, 12, 0) };
        center.Children.Add(video);
        foreach (var (control, row) in new (Control, int)[] { (_playbar, 1), (_timeline, 2), (_markRow, 3), (bottom, 4) })
        {
            Grid.SetRow(control, row);
            center.Children.Add(control);
        }

        _list.ItemTemplate = new FuncDataTemplate<Item>((item, _) => item == null ? null : Row(item));
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(0)) },
        });
        var header = new TextBlock { Text = "删除的时间段", FontWeight = FontWeight.SemiBold, Margin = new Thickness(2, 0, 0, 6) };
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(_summary, Avalonia.Controls.Dock.Bottom);
        var right = new DockPanel { Children = { header, _summary, new Panel { Children = { _list, _empty } } } };
        Grid.SetColumn(right, 1);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,260"), Margin = new Thickness(12, 8, 0, 0) };
        grid.Children.Add(center);
        grid.Children.Add(right);
        return grid;
    }

    private Control Row(Item item)
    {
        var title = new TextBlock { Text = $"{Short(item.Start)} – {Short(item.End)}" };
        var detail = new TextBlock { Text = Short(item.End - item.Start), FontSize = 11, Opacity = 0.7 };
        var close = new Button
        {
            Content = Icons.Of(Material.Icons.MaterialIconKind.Close, 16), Padding = new Thickness(2), MinHeight = 0, MinWidth = 0,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, _) => RemoveRange(item);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent, Margin = new Thickness(10, 6),
            Children = { new StackPanel { Children = { title, detail } }, close },
        };
        Grid.SetColumn(close, 1);
        grid.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed || _review)
                return;
            _list.SelectedItem = item;
            _player.Pause();
            SeekTo(item.Start);
        };
        return grid;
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
        _nextFrame.Click += (_, _) =>
        {
            if (_player.State.IsLoaded)
                _player.SeekFrame(forward: true);
        };
        _prevCut.Click += (_, _) => JumpToCut(forward: false);
        _nextCut.Click += (_, _) => JumpToCut(forward: true);
        _timeline.SeekRequested += t => SeekTo(t);
        _markIn.Click += (_, _) => MarkIn();
        _markOut.Click += (_, _) => MarkOut();
        _add.Click += (_, _) => AddRange();
        _output.Click += (_, _) => _ = OutputAsync();
        _cancel.Click += (_, _) => _runCts?.Cancel();
        _original.Click += (_, _) => SwitchTo(cut: false);
        _cutShown.Click += (_, _) => SwitchTo(cut: true);
        _back.Click += (_, _) => BackToMarking();
        _save.Click += (_, _) => _ = SaveAsync(null);
        _saveAs.Click += (_, _) => _ = SaveAsAsync();
        _reveal.Click += (_, _) => { if (_savedPath != null) EditorOutput.Reveal(_savedPath); };

        AttachedToVisualTree += (_, e) =>
        {
            _top = TopLevel.GetTopLevel(this);
            _top?.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
            if (_opened || _closed)
                return;
            _opened = true;
            _player.Pause();
            _player.Open(_source);
            _ = LoadGridAsync();
        };
        DetachedFromVisualTree += (_, _) => _top?.RemoveHandler(KeyDownEvent, OnKeyDown);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_closed || !IsEffectivelyVisible || e.KeyModifiers != KeyModifiers.None || _top?.FocusManager?.GetFocusedElement() is TextBox)
            return;
        switch (e.Key)
        {
            case Key.I when !_review && _runCts == null:
                MarkIn();
                break;
            case Key.O when !_review && _runCts == null:
                MarkOut();
                break;
            case Key.Left or Key.Right when !_review && _runCts == null:
                JumpToCut(forward: e.Key == Key.Right);
                break;
            case Key.Space:
                if (_player.State.IsLoaded)
                    _player.TogglePause();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Stops the player and the running work; called when the window closes.</summary>
    public void Shutdown()
    {
        if (_closed)
            return;
        _closed = true;
        _lifetime.Cancel();
        _runCts?.Cancel();
        _top?.RemoveHandler(KeyDownEvent, OnKeyDown);
        _player.Dispose();
    }

    // ---- playback ----

    private static string Format(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    private static string Short(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}"
            : $"{t.Minutes}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }

    /// <summary>Position in the original, whichever file plays.</summary>
    private double OriginalPosition()
    {
        var p = _player.State.Position.TotalSeconds;
        return _review && _showCut ? CutRanges.FromCut(_cutRemoved, p) : p;
    }

    /// <summary>Seeks in the timeline of the file that plays now.</summary>
    private void SeekTo(double seconds)
    {
        _jump = null;
        var length = _player.State.Duration.TotalSeconds;
        var max = length > 0 ? length : _showCut ? CutRanges.KeptDuration(_cutRemoved, Duration) : Duration;
        _player.Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Math.Max(0, max))));
    }

    private void Apply(PlaybackState state)
    {
        if (_closed)
            return;
        if (_pendingSeek is { } p && state.IsLoaded && SamePath(state.Path, p.Path))
        {
            _pendingSeek = null;
            _player.Seek(TimeSpan.FromSeconds(p.At));
        }
        ((Material.Icons.Avalonia.MaterialIcon)_play.Content!).Kind = state.IsLoaded && !state.IsPaused ? Material.Icons.MaterialIconKind.Pause : Material.Icons.MaterialIconKind.Play;
        var position = state.Position.TotalSeconds;
        _time.Text = $"{Format(position)} / {Format(state.Duration.TotalSeconds)}";
        _timeline.Position = position;
        ShowCutPoint();
        // Playing into a removed range jumps to its end (not more than a few times a second while mpv catches up).
        if (_skip.IsChecked == true && !_review && state.IsLoaded && !state.IsPaused
            && CutRanges.SkipTarget(_removed, position) is { } target
            && Environment.TickCount64 - _lastSkip > 300)
        {
            _lastSkip = Environment.TickCount64;
            _player.Seek(TimeSpan.FromSeconds(Math.Min(target, Duration)));
        }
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

    // ---- marking ----

    private async Task LoadGridAsync()
    {
        _status.Text = "正在分析音频";
        try
        {
            _grid = await Svc.CutGridAsync(_key, _source, _lifetime.Token);
            _status.Text = "";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            // Any frame then; audio may be cut up to one packet off.
            Log.Warning("Edit", $"分析 {Path.GetFileName(_source)} 的剪切点失败：{e.Message}");
            _grid = null;
            _status.Text = "";
        }
        if (_closed)
            return;
        _gridReady = true;
        var tip = $"吸附到音画同时可切的位置（约每 {CutRanges.Spacing(_grid, _geometry.Fps):0.##} 秒）";
        ToolTip.SetTip(_markIn, tip);
        ToolTip.SetTip(_markOut, tip);
        Refresh();
    }

    /// <summary>The position marking works from: a jump the player has not finished counts as done, so quick key presses add up.</summary>
    private double MarkPosition()
    {
        var position = _player.State.Position.TotalSeconds;
        if (_jump is not { } jump)
            return position;
        if (Math.Abs(position - jump.At) <= 2 * CutRanges.Tolerance(_geometry.Fps) || Environment.TickCount64 - jump.Time < 500)
            return jump.At;
        _jump = null;
        return position;
    }

    private void JumpToCut(bool forward)
    {
        if (_review || _runCts != null || !_gridReady || !_player.State.IsLoaded)
            return;
        _player.Pause();
        if (CutRanges.Step(_grid, MarkPosition(), _geometry.Fps, Duration, forward) is not { } t)
            return;
        SeekTo(t);
        _jump = (t, Environment.TickCount64);
        ShowCutPoint();
    }

    /// <summary>Says whether the shown frame can be cut at, else where a mark made now would go.</summary>
    private void ShowCutPoint()
    {
        if (_review || !_gridReady || !_player.State.IsLoaded)
        {
            _cutText.Text = "";
            return;
        }
        var position = MarkPosition();
        var cut = CutRanges.Snap(_grid, position, _geometry.Fps);
        var here = Math.Abs(cut - position) <= CutRanges.Tolerance(_geometry.Fps);
        _cutText.Text = here ? "可剪切" : $"将切在 {Format(cut)}（{cut - position:+0.00;-0.00} 秒）";
        _cutText.Opacity = here ? 1 : 0.6;
    }

    /// <summary>The playhead moved to the nearest allowed cut point, so the marked frame is the one shown.</summary>
    private double? SnapHere()
    {
        if (_review || _runCts != null || !_gridReady || !_player.State.IsLoaded)
            return null;
        var t = CutRanges.Snap(_grid, MarkPosition(), _geometry.Fps);
        SeekTo(t);
        _jump = (t, Environment.TickCount64);
        return t;
    }

    private void MarkIn()
    {
        if (SnapHere() is not { } t)
            return;
        _in = t;
        Refresh();
    }

    private void MarkOut()
    {
        if (SnapHere() is not { } t)
            return;
        _out = t;
        Refresh();
    }

    private void AddRange()
    {
        if (_review || _runCts != null || _in is not { } a || _out is not { } b || a >= b)
            return;
        _removed = CutRanges.Normalize(_removed.Append((a, b)), Duration).ToList();
        _in = _out = null;
        Refresh();
    }

    private void RemoveRange(Item item)
    {
        if (_review || _runCts != null)
            return;
        _removed.RemoveAll(r => r.Start == item.Start && r.End == item.End);
        Refresh();
    }

    // ---- output, review, saving ----

    private Progress<EngineProgress> RunProgress() => new(p =>
    {
        _bar.IsIndeterminate = p.Done == null;
        _bar.Value = p.Done ?? 0;
        _status.Text = p.Done is { } done ? $"{p.Text}  {done:P0}" : p.Text;
    });

    private void BeginRun()
    {
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _bar.IsVisible = true;
        _bar.IsIndeterminate = true;
        Refresh();
    }

    private void EndRun()
    {
        _runCts?.Dispose();
        _runCts = null;
        _bar.IsVisible = false;
        if (!_closed)
            Refresh();
    }

    private async Task OutputAsync()
    {
        if (_review || _runCts != null || _removed.Count == 0)
            return;
        var removed = _removed.ToList();
        var at = OriginalPosition();
        _player.Pause();
        BeginRun();
        _status.Text = "";
        try
        {
            var file = await Svc.CutAsync(_key, _source, removed, RunProgress(), _runCts!.Token);
            if (_closed)
                return;
            _cutFile = file;
            _savedPath = null;
            _cutRemoved = removed;
            _review = true;
            _showCut = true;
            _status.Text = "已生成";
            OpenAt(file, Math.Max(0, CutRanges.ToCut(removed, at)));
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
                _status.Text = "已取消";
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"剪辑 {Path.GetFileName(_source)} 失败：{e.Message}");
            if (!_closed)
                _status.Text = $"失败：{e.Message}";
        }
        finally
        {
            EndRun();
        }
    }

    private void SwitchTo(bool cut)
    {
        if (!_review || _runCts != null || _cutFile == null)
            return;
        if (cut != _showCut)
        {
            var original = OriginalPosition();
            _showCut = cut;
            OpenAt(cut ? _cutFile : _source, cut ? CutRanges.ToCut(_cutRemoved, original) : original);
        }
        Refresh();
    }

    /// <summary>Back to marking on the original, at the moment being looked at; the cut file is deleted.</summary>
    private void BackToMarking()
    {
        if (!_review || _runCts != null)
            return;
        var original = OriginalPosition();
        var file = _cutFile;
        _review = false;
        _showCut = false;
        _cutFile = null;
        _savedPath = null;
        _status.Text = "";
        OpenAt(_source, original);
        if (file != null)
            DeleteLater(file);
        Refresh();
    }

    private async Task SaveAsync(string? target)
    {
        if (!_review || _cutFile == null || _runCts != null)
            return;
        var overwrite = target != null;
        var file = _cutFile;
        target ??= EditorOutput.NextFree(_source, "cut", Path.GetExtension(file));
        BeginRun();
        _status.Text = "正在保存";
        var progress = new Progress<double>(p =>
        {
            if (_closed)
                return;
            _bar.IsIndeterminate = false;
            _bar.Value = p;
            _status.Text = $"正在保存  {p:P0}";
        });
        try
        {
            await EditorOutput.SaveCopyAsync(file, target, _source, overwrite, progress, _runCts!.Token);
            _savedPath = target;
            if (!_closed)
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
        if (!_review || _cutFile == null || _runCts != null || TopLevel.GetTopLevel(this) is not { } top)
            return;
        var path = await EditorOutput.PickSaveAsAsync(top, _source, "cut", Path.GetExtension(_cutFile));
        if (path != null)
            await SaveAsync(path);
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

    // ---- view state ----

    private void Refresh()
    {
        var running = _runCts != null;
        var marking = !_review;
        var removedLength = _removed.Sum(r => r.End - r.Start);

        _list.ItemsSource = _removed.Select(r => new Item(r.Start, r.End)).ToList();
        _empty.IsVisible = _removed.Count == 0;
        _summary.Text = _removed.Count == 0 ? "" : $"删除 {Short(removedLength)}，剩余 {Short(Math.Max(0, Duration - removedLength))}";

        // The timeline shows the original with the removed ranges (and the pending in/out faintly), or the cut file alone.
        if (_review && _showCut)
            _timeline.Set([new TimelineTrack("cut", Mark, [], false)], CutRanges.KeptDuration(_cutRemoved, Duration));
        else
        {
            (double Start, double End)[] pending = _in is { } a && _out is { } b && a < b ? [(a, b)] : [];
            _timeline.Set([new TimelineTrack("cut", Mark, (_review ? _cutRemoved : _removed), true, pending)], Duration);
        }

        _markText.Text = (_in, _out) switch
        {
            ({ } a, { } b) => $"{Short(a)} – {Short(b)}",
            ({ } a, null) => $"起点 {Short(a)}",
            (null, { } b) => $"终点 {Short(b)}",
            _ => "",
        };
        _markRow.IsVisible = marking;
        _markIn.IsEnabled = _markOut.IsEnabled = !running && _gridReady;
        _skip.IsEnabled = !running;
        _add.IsEnabled = !running && _in is { } i && _out is { } o && i < o;
        _list.IsEnabled = !running && marking;
        _timeline.IsEnabled = !running;
        _playbar.IsEnabled = !running;
        _prevCut.IsVisible = _nextCut.IsVisible = marking;
        _prevCut.IsEnabled = _nextCut.IsEnabled = _gridReady;
        ShowCutPoint();
        _output.IsVisible = marking;
        _output.IsEnabled = !running && _removed.Count > 0;
        _cancel.IsVisible = running;
        _original.IsVisible = _cutShown.IsVisible = _back.IsVisible = _save.IsVisible = _saveAs.IsVisible = _review;
        _reveal.IsVisible = _review && _savedPath != null;
        _original.IsEnabled = _cutShown.IsEnabled = _back.IsEnabled = _save.IsEnabled = _saveAs.IsEnabled = _reveal.IsEnabled = !running;
        _original.IsChecked = !_showCut;
        _cutShown.IsChecked = _showCut;
    }
}
