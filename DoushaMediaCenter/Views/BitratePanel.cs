using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Bit rate chart with its statistics line, the switches for what it draws (right, one saved setting for all charts) and 平缓显示;
/// shared by the bit rate window and the import window.
/// </summary>
public sealed class BitratePanel : UserControl
{
    private readonly BitrateChart _chart = new();
    private readonly TextBlock _stats = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Avalonia.Thickness(0, 0, 0, 6),
    };
    private readonly TextBlock _placeholder = new()
    {
        Opacity = 0.7,
        IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
    };
    private readonly WrapPanel _choices = new() { ItemSpacing = 14, IsVisible = false };
    private static event Action? MetricsChanged;
    private readonly List<(CheckBox Box, Func<AppSettings, bool> Get)> _metrics = [];
    private bool _showing;
    private int _version;
    private (double Start, double End)? _counted;

    public BitratePanel()
    {
        var smooth = new CheckBox
        {
            Content = "平缓显示", FontSize = 12, IsChecked = App.Current.AppSettings.Value.SmoothCharts,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _chart.Smooth = smooth.IsChecked == true;
        smooth.IsCheckedChanged += (_, _) =>
        {
            _chart.Smooth = smooth.IsChecked == true;
            App.Current.AppSettings.Value.SmoothCharts = _chart.Smooth;
            App.Current.AppSettings.Save();
        };
        var middle = new Grid();
        middle.Children.Add(_chart);
        middle.Children.Add(_placeholder);
        var metrics = new StackPanel
        {
            Margin = new Avalonia.Thickness(10, 0, 0, 0),
            Children =
            {
                Metric("码率", s => s.ChartBitrate, (s, v) => s.ChartBitrate = v),
                Metric("VMAF", s => s.ChartVmaf, (s, v) => s.ChartVmaf = v),
                Metric("帧率", s => s.ChartFrameRate, (s, v) => s.ChartFrameRate = v),
            },
        };
        ShowMetrics();
        var root = new DockPanel();
        DockPanel.SetDock(_stats, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(smooth, Avalonia.Controls.Dock.Bottom);
        DockPanel.SetDock(_choices, Avalonia.Controls.Dock.Bottom);
        DockPanel.SetDock(metrics, Avalonia.Controls.Dock.Right);
        root.Children.Add(_stats);
        root.Children.Add(smooth);
        root.Children.Add(_choices);
        root.Children.Add(metrics);
        root.Children.Add(middle);
        Content = root;
    }

    private CheckBox Metric(string name, Func<AppSettings, bool> get, Action<AppSettings, bool> set)
    {
        var box = new CheckBox { Content = name, FontSize = 12, MinWidth = 0 };
        box.IsCheckedChanged += (_, _) =>
        {
            if (_showing)
                return;
            set(App.Current.AppSettings.Value, box.IsChecked == true);
            App.Current.AppSettings.Save();
            MetricsChanged?.Invoke();
        };
        _metrics.Add((box, get));
        return box;
    }

    private void ShowMetrics()
    {
        var settings = App.Current.AppSettings.Value;
        _showing = true;
        foreach (var (box, get) in _metrics)
            box.IsChecked = get(settings);
        _showing = false;
        _chart.Metrics = (settings.ChartBitrate ? ChartMetrics.Bitrate : 0) | (settings.ChartVmaf ? ChartMetrics.Vmaf : 0)
                         | (settings.ChartFrameRate ? ChartMetrics.FrameRate : 0);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        MetricsChanged += ShowMetrics;
        ShowMetrics();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        MetricsChanged -= ShowMetrics;
    }

    /// <summary>Text shown instead of the chart (e.g. "正在统计…"); null hides it.</summary>
    public string? Placeholder
    {
        set
        {
            _placeholder.Text = value;
            _placeholder.IsVisible = value != null;
            _chart.IsVisible = value == null;
            _choices.IsVisible = value == null && _choices.Children.Count > 0;
            if (value != null)
            {
                _version++;
                _stats.Text = "";
            }
        }
    }

    /// <summary>Grays out the intro and the credits and leaves them out of the statistics; takes effect with the next <see cref="Show"/>.</summary>
    /// <param name="duration">Of the file, seconds; 0 = unknown, nothing is left out.</param>
    public void SetSkip(EdgeSkip skip, double duration)
    {
        _chart.Skipped = duration > 0 ? skip.Skipped(duration) : [];
        _counted = _chart.Skipped.Count > 0 ? skip.Window(duration) : null;
    }

    /// <summary>Measured records drawn over the chart; kept across <see cref="Show"/> calls.</summary>
    public void SetOverlays(IReadOnlyList<ChartOverlay> overlays) => _chart.SetOverlays(overlays);

    /// <summary>Whether the file's own curves are drawn.</summary>
    public bool ShowSource
    {
        set => _chart.ShowSource = value;
    }

    /// <summary>The name of the file's own curve in <see cref="ShowCurves"/>.</summary>
    public const string SourceName = "原片";

    /// <summary>
    /// Draws the file's own curve and the measured ones, with a check box for each below the chart when there are several.
    /// <paramref name="hidden"/> holds the names of those unticked and follows the boxes.
    /// </summary>
    public void ShowCurves(IReadOnlyList<ChartOverlay> curves, HashSet<string> hidden)
    {
        _choices.Children.Clear();
        _choices.IsVisible = curves.Count > 0 && _chart.IsVisible;
        if (curves.Count > 0)
        {
            _choices.Children.Add(Choice(SourceName, null));
            foreach (var curve in curves)
                _choices.Children.Add(Choice(curve.Name, new SolidColorBrush(curve.Color)));
        }
        Draw();

        CheckBox Choice(string name, IBrush? color)
        {
            var box = new CheckBox { Content = name, FontSize = 12, IsChecked = !hidden.Contains(name) };
            if (color != null)
                box.Foreground = color;
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true)
                    hidden.Remove(name);
                else
                    hidden.Add(name);
                Draw();
            };
            return box;
        }

        void Draw()
        {
            ShowSource = curves.Count == 0 || !hidden.Contains(SourceName);
            SetOverlays(curves.Where(c => !hidden.Contains(c.Name)).ToList());
        }
    }

    /// <param name="axisSeconds">Full time axis when the data is still growing.</param>
    /// <param name="live">Data is a partial snapshot: keep the zoom and mark the statistics as in progress.</param>
    public void Show(PacketSizes? data, double? axisSeconds = null, bool live = false)
    {
        _placeholder.IsVisible = false;
        _chart.IsVisible = true;
        _choices.IsVisible = _choices.Children.Count > 0;
        _chart.SetData(data, axisSeconds, keepView: live);
        var version = ++_version;
        if (data == null)
        {
            _stats.Text = "";
            return;
        }
        _ = SummarizeAsync(data, live, version);
    }

    private async Task SummarizeAsync(PacketSizes data, bool live, int version)
    {
        var counted = live ? null : _counted;
        var s = await Task.Run(() => BitrateMath.Summarize(counted is { } c ? BitrateMath.Cut(data, c.Start, c.End) : data));
        var from = counted?.Start ?? 0;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (version != _version)
                return;
            _stats.Text = (live ? "统计中 · " : "")
                + $"时长 {BitrateMath.FormatTime(data.DurationSeconds)} · {data.Samples.Length:N0} 帧 · 平均 {BitrateMath.FormatKbps(s.AverageKbps)}"
                + $" · 1 秒峰值 {BitrateMath.FormatKbps(s.Peak1sKbps)}（{BitrateMath.FormatTime(from + s.Peak1sAtSeconds)}）"
                + $" · GOP 峰值 {BitrateMath.FormatKbps(s.PeakGopKbps)}（{BitrateMath.FormatTime(from + s.PeakGopAtSeconds)}）";
        });
    }
}
