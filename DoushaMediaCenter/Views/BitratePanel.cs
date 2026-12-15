using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>Bit rate chart with its statistics line and the 平缓显示 switch; shared by the bit rate window and the import window.</summary>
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
        var root = new DockPanel();
        DockPanel.SetDock(_stats, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(smooth, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(_stats);
        root.Children.Add(smooth);
        root.Children.Add(middle);
        Content = root;
    }

    /// <summary>Text shown instead of the chart (e.g. "正在统计…"); null hides it.</summary>
    public string? Placeholder
    {
        set
        {
            _placeholder.Text = value;
            _placeholder.IsVisible = value != null;
            _chart.IsVisible = value == null;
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

    /// <param name="axisSeconds">Full time axis when the data is still growing.</param>
    /// <param name="live">Data is a partial snapshot: keep the zoom and mark the statistics as in progress.</param>
    public void Show(PacketSizes? data, double? axisSeconds = null, bool live = false)
    {
        _placeholder.IsVisible = false;
        _chart.IsVisible = true;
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
