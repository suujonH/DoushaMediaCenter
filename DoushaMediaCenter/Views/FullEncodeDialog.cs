using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>A largest size for several files; smaller files get the largest they have.</summary>
public sealed record SizeLimit(int Box, string Codec)
{
    public override string ToString() => $"{Box}p · {Codec switch { "h265" => "H.265", "h264" => "H.264", var c => c.ToUpperInvariant() }}";
}

/// <summary>Right-click 转码整片: one largest size, one CRF and one frame rate for all selected files. Closes with them, or null.</summary>
public sealed class FullEncodeDialog : ChromeWindow
{
    private FullEncodeDialog(string summary, IReadOnlyList<SizeLimit> sizes, SizeLimit size, decimal crf, decimal max,
        IReadOnlyList<FrameRateOption> rates, FrameRateOption rate)
    {
        Title = "转码整片";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var box = new NumericUpDown { Minimum = 0, Maximum = max, Increment = 1, FormatString = "0.#", Width = 130, Value = crf };
        var limit = new ComboBox { ItemsSource = sizes, SelectedItem = size, MinWidth = 130 };
        ToolTip.SetTip(limit, "达不到的视频用自己能达到的最大分辨率");
        var fps = new ComboBox { ItemsSource = rates, SelectedItem = rate, MinWidth = 130 };
        var ok = new Button { Content = "开始转码", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        box.ValueChanged += (_, _) => ok.IsEnabled = box.Value != null;
        ok.Click += (_, _) => Close(box.Value is { } v ? ((SizeLimit, double, FrameRateOption)?)((SizeLimit)limit.SelectedItem!, (double)v, (FrameRateOption)fps.SelectedItem!) : null);
        cancel.Click += (_, _) => Close(null);
        Opened += (_, _) => Dispatcher.UIThread.Post(() => ok.Focus(), DispatcherPriority.Loaded);
        Content = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(24, 16, 24, 20), MinWidth = 340,
            Children =
            {
                new TextBlock { Text = summary },
                new SettingItem { Header = "最大分辨率", Content = limit },
                new SettingItem { Header = "CRF", Content = box },
                new SettingItem { Header = "帧率", Content = fps },
                new TextBlock { Text = "完成后自动设为转码结果", FontSize = 12, Opacity = 0.7 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok },
                },
            },
        };
    }

    public static Task<(SizeLimit Size, double Crf, FrameRateOption Rate)?> ShowAsync(Window owner, string summary, IReadOnlyList<SizeLimit> sizes, SizeLimit size,
        decimal crf, decimal max, IReadOnlyList<FrameRateOption> rates, FrameRateOption rate) =>
        new FullEncodeDialog(summary, sizes, size, crf, max, rates, rate).ShowDialog<(SizeLimit, double, FrameRateOption)?>(owner);
}
