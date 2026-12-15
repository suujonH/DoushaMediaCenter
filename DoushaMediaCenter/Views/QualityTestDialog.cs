using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views;

/// <summary>测试 › 设置: the sampled parts and the CRFs to measure. Closes with the new settings, or null.</summary>
public sealed class QualityTestDialog : ChromeWindow
{
    private const double ListHeight = 220;

    private readonly NumericUpDown _seconds = Number(1, 60, 1);
    private readonly NumericUpDown _spans = Number(1, 20, 1);
    private readonly NumericUpDown _skipStart = Number(0, (decimal)QualityTestSettings.MaxSkip, 1);
    private readonly NumericUpDown _skipEnd = Number(0, (decimal)QualityTestSettings.MaxSkip, 1);
    private readonly CheckBox[] _crfs = Enumerable.Range(0, QualityTestSettings.MaxCrf + 1)
        .Select(c => new CheckBox { Content = c.ToString(), MinHeight = 0, Padding = new Thickness(8, 4) }).ToArray();
    private readonly TextBlock _note = new() { FontSize = 12, Opacity = 0.7 };
    private readonly Button _ok = new() { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };

    private QualityTestDialog(QualityTestSettings settings, double currentCrf)
    {
        Title = "测试设置";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _seconds.Value = (decimal)settings.SpanSeconds;
        _spans.Value = settings.Spans;
        _skipStart.Value = (decimal)settings.SkipStart;
        _skipEnd.Value = (decimal)settings.SkipEnd;
        foreach (var crf in settings.Crfs)
            _crfs[crf].IsChecked = true;

        foreach (var box in new[] { _seconds, _spans, _skipStart, _skipEnd })
            box.ValueChanged += (_, _) => Check();
        var list = new StackPanel();
        list.Children.AddRange(_crfs);
        var scroll = new ScrollViewer { Content = list, Height = ListHeight, Width = 200 };
        // The lowest ticked CRF (none ticked: the window's) starts in the middle of the list.
        var first = _crfs[settings.Crfs.Count > 0 ? settings.Crfs.Min() : (int)Math.Clamp(Math.Round(currentCrf), 0, QualityTestSettings.MaxCrf)];
        Opened += (_, _) => Dispatcher.UIThread.Post(() =>
            scroll.Offset = new Vector(0, Math.Max(0, first.Bounds.Center.Y - scroll.Viewport.Height / 2)), DispatcherPriority.Loaded);

        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        cancel.Click += (_, _) => Close(null);
        _ok.Click += (_, _) => Close(Read());
        Content = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(24, 16, 24, 20), MinWidth = 340,
            Children =
            {
                new SettingItem { Header = "每段测试时间（秒）", Content = _seconds },
                new SettingItem { Header = "测试段数", Content = _spans },
                new SettingItem { Header = "跳过前（%）", Content = _skipStart },
                new SettingItem { Header = "跳过后（%）", Content = _skipEnd },
                new SettingItem
                {
                    Header = "测试的 CRF",
                    Content = new Border
                    {
                        Child = scroll, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                        BorderBrush = new SolidColorBrush(Colors.Gray, 0.4),
                    },
                },
                _note,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _ok },
                },
            },
        };
        Check();
    }

    private static NumericUpDown Number(decimal min, decimal max, decimal step) =>
        new() { Minimum = min, Maximum = max, Increment = step, FormatString = "0.#", Width = 130 };

    private void Check()
    {
        var complete = _seconds.Value != null && _spans.Value != null && _skipStart.Value != null && _skipEnd.Value != null;
        var tooMuch = _skipStart.Value + _skipEnd.Value > (decimal)QualityTestSettings.MaxSkip;
        _ok.IsEnabled = complete && !tooMuch;
        _note.Text = tooMuch ? $"跳过的部分合计不能超过 {QualityTestSettings.MaxSkip:0}%" : "「测试全部」会测勾选的 CRF；都不勾选时，只测当前的 CRF";
    }

    private QualityTestSettings Read() => new QualityTestSettings
    {
        SpanSeconds = (double)_seconds.Value!.Value,
        Spans = (int)_spans.Value!.Value,
        SkipStart = (double)_skipStart.Value!.Value,
        SkipEnd = (double)_skipEnd.Value!.Value,
        Crfs = Enumerable.Range(0, _crfs.Length).Where(c => _crfs[c].IsChecked == true).ToList(),
    }.Normalized();

    public static Task<QualityTestSettings?> ShowAsync(Window owner, QualityTestSettings settings, double currentCrf) =>
        new QualityTestDialog(settings.Normalized(), currentCrf).ShowDialog<QualityTestSettings?>(owner);
}
