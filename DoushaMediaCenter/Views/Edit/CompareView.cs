using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Frame-by-frame comparison: the same frame flips between the original and each CRF, zoom and pan stay put while flipping.
/// </summary>
public sealed class CompareView : UserControl
{
    private enum Zoom { Fit, X1, X2, X4 }

    private static readonly Zoom[] Levels = [Zoom.Fit, Zoom.X1, Zoom.X2, Zoom.X4];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly Canvas _canvas = new();
    private readonly Panel _area = new() { Background = Brushes.Black, ClipToBounds = true };
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Button _prev = new() { Content = "◀", Focusable = false };
    private readonly Button _next = new() { Content = "▶", Focusable = false };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 48, TextAlignment = TextAlignment.Center };
    private readonly ToggleButton _dark = new() { Content = "暗场", Focusable = false };
    private readonly Button[] _zoomButtons;
    private readonly TextBlock _label = new() { FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
    private readonly TextBlock _detail = new() { FontSize = 12, Foreground = Brushes.White };
    private readonly Border _overlay;
    private readonly TextBlock _placeholder = new()
    {
        Text = "测试完成后在这里比较画面", Opacity = 0.6, Foreground = Brushes.White, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly List<ToggleButton> _tabButtons = [];
    private readonly Dictionary<string, Bitmap> _cache = new();

    private EncodeTestResult? _result;
    private int _sample;
    private int _tab;
    private Zoom _level = Zoom.Fit;
    private Point? _center;
    private Point? _dragFrom;
    private bool _darkOnly;
    private int _loadToken;
    private TopLevel? _top;
    private bool _closed;

    public CompareView()
    {
        _zoomButtons =
        [
            new Button { Content = "适应", Focusable = false },
            new Button { Content = "100%", Focusable = false },
            new Button { Content = "200%", Focusable = false },
            new Button { Content = "400%", Focusable = false },
        ];
        _overlay = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#99000000")), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 4), IsHitTestVisible = false, IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            Child = new StackPanel { Children = { _label, _detail } },
        };
        Content = Build();
        Wire();
        UpdateButtons();
    }

    // ---- layout ----

    private Control Build()
    {
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_prev);
        right.Children.Add(_count);
        right.Children.Add(_next);
        right.Children.Add(_dark);
        foreach (var b in _zoomButtons)
            right.Children.Add(b);

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        Grid.SetColumn(right, 1);
        top.Children.Add(_tabs);
        top.Children.Add(right);

        _canvas.Children.Add(_image);
        _area.Children.Add(_canvas);
        _area.Children.Add(_overlay);
        _area.Children.Add(_placeholder);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(_area, 1);
        root.Children.Add(top);
        root.Children.Add(_area);
        return root;
    }

    // ---- wiring ----

    private void Wire()
    {
        _prev.Click += (_, _) => Step(-1);
        _next.Click += (_, _) => Step(1);
        _dark.Click += (_, _) => ToggleDark();
        for (var i = 0; i < _zoomButtons.Length; i++)
        {
            var level = Levels[i];
            _zoomButtons[i].Click += (_, _) => SetLevel(level);
        }

        _area.SizeChanged += (_, _) => Layout();
        _area.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y == 0 || _result == null)
                return;
            var at = Array.IndexOf(Levels, _level) + (e.Delta.Y > 0 ? 1 : -1);
            SetLevel(Levels[Math.Clamp(at, 0, Levels.Length - 1)]);
            e.Handled = true;
        };
        _area.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (_level == Zoom.Fit || !e.GetCurrentPoint(_area).Properties.IsLeftButtonPressed || !Overflows())
                return;
            _dragFrom = e.GetPosition(_area);
            e.Pointer.Capture(_area);
            e.Handled = true;
        }, handledEventsToo: true);
        _area.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_dragFrom is not { } from || _center is not { } c)
                return;
            var at = e.GetPosition(_area);
            var scale = Scale();
            if (scale <= 0)
                return;
            _center = new Point(c.X - (at.X - from.X) / scale, c.Y - (at.Y - from.Y) / scale);
            _dragFrom = at;
            Layout();
        }, handledEventsToo: true);
        _area.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_dragFrom == null || e.InitialPressMouseButton != MouseButton.Left)
                return;
            _dragFrom = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }, handledEventsToo: true);
        _area.AddHandler(PointerCaptureLostEvent, (_, _) => _dragFrom = null, handledEventsToo: true);

        AttachedToVisualTree += (_, _) =>
        {
            if (_closed)
                return;
            _top = TopLevel.GetTopLevel(this);
            _top?.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        };
        DetachedFromVisualTree += (_, _) => _top?.RemoveHandler(KeyDownEvent, OnKeyDown);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_result == null || !IsEffectivelyVisible || e.KeyModifiers != KeyModifiers.None
            || _top?.FocusManager?.GetFocusedElement() is TextBox)
            return;
        var digit = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
            >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
            _ => -1,
        };
        if (digit >= 0)
        {
            if (digit >= TabCount)
                return;
            SelectTab(digit);
        }
        else if (e.Key == Key.Left)
            Step(-1);
        else if (e.Key == Key.Right)
            Step(1);
        else
            return;
        e.Handled = true;
    }

    // ---- public ----

    /// <summary>Shows a new result from its first sample; zoom and pan are kept.</summary>
    public void Show(EncodeTestResult result)
    {
        ++_loadToken;
        ReleaseCache();
        _result = result;
        _sample = 0;
        _tab = 0;
        _darkOnly = false;
        _dark.IsChecked = false;
        BuildTabs();
        _ = GoToAsync(0);
    }

    public void Clear()
    {
        _result = null;
        ++_loadToken;
        _image.Source = null;
        ReleaseCache();
        _tabs.Children.Clear();
        _tabButtons.Clear();
        _overlay.IsVisible = false;
        _placeholder.IsVisible = true;
        _count.Text = "";
        UpdateButtons();
    }

    public void Shutdown()
    {
        _closed = true;
        Clear();
        _top?.RemoveHandler(KeyDownEvent, OnKeyDown);
    }

    // ---- samples ----

    private int TabCount => _result == null ? 0 : _result.Encodes.Count + 1;

    private EncodeSample? Current => _result != null && _sample >= 0 && _sample < _result.Samples.Count ? _result.Samples[_sample] : null;

    private static string PathOf(EncodeSample s, int tab) => tab == 0 ? s.Source : s.Encodes[tab - 1].Path;

    private void BuildTabs()
    {
        _tabs.Children.Clear();
        _tabButtons.Clear();
        if (_result == null)
            return;
        for (var k = 0; k < TabCount; k++)
        {
            var index = k;
            var text = k == 0 ? "1 原片" : $"{k + 1} CRF {_result.Encodes[k - 1].Crf.ToString("0.#", Inv)}";
            var b = new ToggleButton { Content = text, Focusable = false };
            b.Click += (_, _) => SelectTab(index);
            _tabButtons.Add(b);
            _tabs.Children.Add(b);
        }
    }

    private void SelectTab(int tab)
    {
        if (tab < 0 || tab >= TabCount)
            return;
        _tab = tab;
        ShowCurrent();
    }

    private void Step(int direction)
    {
        if (_result == null)
            return;
        var next = Neighbor(direction);
        if (next >= 0)
            _ = GoToAsync(next);
    }

    // Index of the next sample in the given direction (honoring the dark filter), -1 at the ends.
    private int Neighbor(int direction)
    {
        if (_result == null)
            return -1;
        for (var i = _sample + direction; i >= 0 && i < _result.Samples.Count; i += direction)
        {
            if (!_darkOnly || _result.Samples[i].Dark)
                return i;
        }
        return -1;
    }

    private void ToggleDark()
    {
        if (_result == null)
        {
            _dark.IsChecked = false;
            return;
        }
        if (_dark.IsChecked != true)
        {
            _darkOnly = false;
            UpdateButtons();
            return;
        }
        var first = -1;
        for (var i = 0; i < _result.Samples.Count && first < 0; i++)
        {
            if (_result.Samples[i].Dark)
                first = i;
        }
        if (first < 0)
        {
            _dark.IsChecked = false;
            return;
        }
        _darkOnly = true;
        if (Current is { Dark: false })
            _ = GoToAsync(first);
        else
            UpdateButtons();
    }

    private async Task GoToAsync(int sample)
    {
        var result = _result;
        if (result == null || sample < 0 || sample >= result.Samples.Count)
            return;
        var token = ++_loadToken;
        try
        {
            await EnsureLoadedAsync(result, sample);
            if (token != _loadToken)
                return;
            _sample = sample;
            ShowCurrent();
            Trim();
            // Warm up the neighbors in the background.
            foreach (var near in new[] { sample + 1, sample - 1 })
            {
                if (near < 0 || near >= result.Samples.Count)
                    continue;
                await EnsureLoadedAsync(result, near);
                if (token != _loadToken)
                    return;
            }
        }
        catch (Exception e)
        {
            Log.Warning("Edit", $"读取对比帧失败：{e.Message}");
        }
    }

    private async Task EnsureLoadedAsync(EncodeTestResult result, int sample)
    {
        var s = result.Samples[sample];
        var paths = new List<string> { s.Source };
        paths.AddRange(s.Encodes.Select(x => x.Path));
        foreach (var path in paths)
        {
            if (_cache.ContainsKey(path))
                continue;
            var bitmap = await Task.Run(() => LoadBitmap(path));
            if (_result != result || _cache.ContainsKey(path))
            {
                bitmap.Dispose();
                continue;
            }
            _cache[path] = bitmap;
        }
    }

    private void Trim()
    {
        if (_result == null)
            return;
        var keep = new HashSet<string>();
        for (var i = Math.Max(0, _sample - 1); i <= Math.Min(_result.Samples.Count - 1, _sample + 1); i++)
        {
            var s = _result.Samples[i];
            keep.Add(s.Source);
            foreach (var e in s.Encodes)
                keep.Add(e.Path);
        }
        foreach (var path in _cache.Keys.Where(p => !keep.Contains(p)).ToList())
        {
            _cache[path].Dispose();
            _cache.Remove(path);
        }
    }

    private void ReleaseCache()
    {
        foreach (var bitmap in _cache.Values)
            bitmap.Dispose();
        _cache.Clear();
    }

    private static Bitmap LoadBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        return new Bitmap(stream);
    }

    // ---- display ----

    private void ShowCurrent()
    {
        if (Current is not { } s || _tab >= TabCount || !_cache.TryGetValue(PathOf(s, _tab), out var bitmap))
            return;
        _image.Source = bitmap;
        _placeholder.IsVisible = false;
        _overlay.IsVisible = true;

        _label.Text = _tab == 0 ? "原片" : $"CRF {s.Encodes[_tab - 1].Crf.ToString("0.#", Inv)}";
        var parts = new List<string> { $"帧 {s.Frame}", Clock(s.Time) };
        if (_tab > 0)
        {
            var e = s.Encodes[_tab - 1];
            if (e.Type != null)
                parts.Add($"{e.Type} 帧");
            if (e.Psnr is { } psnr)
                parts.Add($"PSNR {psnr.ToString("0.##", Inv)} dB");
        }
        if (s.Dark)
            parts.Add("暗场");
        _detail.Text = string.Join(" · ", parts);

        for (var i = 0; i < _tabButtons.Count; i++)
            _tabButtons[i].IsChecked = i == _tab;
        UpdateButtons();
        Layout();
    }

    private void UpdateButtons()
    {
        _prev.IsEnabled = Neighbor(-1) >= 0;
        _next.IsEnabled = Neighbor(1) >= 0;
        _count.Text = _result == null || _result.Samples.Count == 0 ? "" : $"{_sample + 1} / {_result.Samples.Count}";
        for (var i = 0; i < _zoomButtons.Length; i++)
        {
            if (Levels[i] == _level)
                _zoomButtons[i].Classes.Add("accent");
            else
                _zoomButtons[i].Classes.Remove("accent");
        }
    }

    private void SetLevel(Zoom level)
    {
        _level = level;
        if (level == Zoom.Fit)
            _center = null;
        UpdateButtons();
        Layout();
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    // ---- zoom and pan ----

    private Bitmap? Shown => _image.Source as Bitmap;

    private double Scale()
    {
        if (Shown is not { } bitmap)
            return 0;
        var aw = _area.Bounds.Width;
        var ah = _area.Bounds.Height;
        var iw = bitmap.PixelSize.Width;
        var ih = bitmap.PixelSize.Height;
        if (aw <= 0 || ah <= 0 || iw <= 0 || ih <= 0)
            return 0;
        if (_level == Zoom.Fit)
            return Math.Min(aw / iw, ah / ih);
        var rs = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var factor = _level switch { Zoom.X2 => 2, Zoom.X4 => 4, _ => 1 };
        return factor / rs;
    }

    private bool Overflows()
    {
        if (Shown is not { } bitmap)
            return false;
        var scale = Scale();
        return bitmap.PixelSize.Width * scale > _area.Bounds.Width || bitmap.PixelSize.Height * scale > _area.Bounds.Height;
    }

    private void Layout()
    {
        if (Shown is not { } bitmap)
            return;
        var aw = _area.Bounds.Width;
        var ah = _area.Bounds.Height;
        var scale = Scale();
        if (scale <= 0)
            return;
        var iw = bitmap.PixelSize.Width;
        var ih = bitmap.PixelSize.Height;
        var rs = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var c = _center ?? new Point(iw / 2.0, ih / 2.0);
        var w = iw * scale;
        var h = ih * scale;
        var left = aw / 2 - c.X * scale;
        var top = ah / 2 - c.Y * scale;
        left = w <= aw ? (aw - w) / 2 : Math.Clamp(left, aw - w, 0);
        top = h <= ah ? (ah - h) / 2 : Math.Clamp(top, ah - h, 0);
        _center = new Point((aw / 2 - left) / scale, (ah / 2 - top) / scale);
        _image.Width = w;
        _image.Height = h;
        Canvas.SetLeft(_image, left);
        Canvas.SetTop(_image, top);
        RenderOptions.SetBitmapInterpolationMode(_image,
            scale * rs >= 1 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
    }
}
