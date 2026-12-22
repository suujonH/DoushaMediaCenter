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

/// <summary>The caps the files have at one largest size.</summary>
/// <param name="Common">The one they all have (0: none); null when they differ.</param>
/// <param name="Suggested">What ticking the box brings.</param>
public sealed record SizeCap(int? Common, int Suggested)
{
    /// <param name="caps">Per file its cap, and the one of the preset to suggest where it has none.</param>
    public static SizeCap Of(IReadOnlyCollection<(int Cap, int Preset)> caps) =>
        new(caps.Select(c => c.Cap).Distinct().ToList() is [var one] ? one : caps.Count == 0 ? 0 : null,
            caps.Select(c => c.Cap > 0 ? c.Cap : c.Preset).DefaultIfEmpty(0).Max() is > 0 and var most ? most : 6000);
}

/// <param name="MaxKbps">0: none; null: every file its own.</param>
public sealed record FullEncodeChoice(SizeLimit Size, double Crf, int? MaxKbps, FrameRateOption Rate);

/// <summary>Right-click 转码整片: one largest size, CRF, cap and frame rate for all selected files. Closes with them, or null.</summary>
public sealed class FullEncodeDialog : ChromeWindow
{
    private FullEncodeDialog(string summary, IReadOnlyList<SizeLimit> sizes, SizeLimit size, decimal crf, decimal max,
        IReadOnlyDictionary<SizeLimit, SizeCap> caps, IReadOnlyList<FrameRateOption> rates, FrameRateOption rate)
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
        // Neither ticked nor not: the files' caps differ and each keeps its own.
        var capped = new CheckBox { MinWidth = 0, IsThreeState = caps.Values.Any(c => c.Common == null) };
        ToolTip.SetTip(capped, "限制最高码率；不勾选则只由 CRF 决定" + (capped.IsThreeState ? "；横线为各文件用自己的上限" : ""));
        var cap = new NumericUpDown { Minimum = 100, Maximum = 200000, Increment = 100, FormatString = "0", Width = 80, ShowButtonSpinner = false };
        var (filling, chosen) = (false, false);
        void ShowCap()
        {
            // The caps go with the size until one was chosen here.
            if (chosen || limit.SelectedItem is not SizeLimit at || caps.GetValueOrDefault(at) is not { } own)
                return;
            filling = true;
            capped.IsChecked = own.Common is { } common ? common > 0 : null;
            cap.Value = own.Common is not { } known ? null : known > 0 ? known : own.Suggested;
            filling = false;
        }
        void Check()
        {
            cap.IsEnabled = capped.IsChecked == true;
            ok.IsEnabled = box.Value != null && (capped.IsChecked != true || cap.Value != null);
            chosen |= !filling;
        }
        ShowCap();
        cap.IsEnabled = capped.IsChecked == true;
        limit.SelectionChanged += (_, _) => ShowCap();
        capped.IsCheckedChanged += (_, _) =>
        {
            if (!filling && capped.IsChecked == true && cap.Value == null && limit.SelectedItem is SizeLimit at)
                cap.Value = caps.GetValueOrDefault(at)?.Suggested;
            Check();
        };
        cap.ValueChanged += (_, _) => Check();
        box.ValueChanged += (_, _) => ok.IsEnabled = box.Value != null && (capped.IsChecked != true || cap.Value != null);
        ok.Click += (_, _) => Close(box.Value is { } v
            ? new FullEncodeChoice((SizeLimit)limit.SelectedItem!, (double)v,
                capped.IsChecked switch { true => (int)cap.Value!, false => 0, null => null }, (FrameRateOption)fps.SelectedItem!)
            : null);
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
                new SettingItem
                {
                    Header = "上限",
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 6,
                        Children = { capped, cap, new TextBlock { Text = "kbps", VerticalAlignment = VerticalAlignment.Center } },
                    },
                },
                new SettingItem { Header = "帧率", Content = fps },
                new TextBlock { Text = "完成后自动设为转码结果", FontSize = 12, Opacity = 0.7 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok },
                },
            },
        };
    }

    /// <param name="caps">By largest size.</param>
    public static Task<FullEncodeChoice?> ShowAsync(Window owner, string summary, IReadOnlyList<SizeLimit> sizes, SizeLimit size,
        decimal crf, decimal max, IReadOnlyDictionary<SizeLimit, SizeCap> caps, IReadOnlyList<FrameRateOption> rates, FrameRateOption rate) =>
        new FullEncodeDialog(summary, sizes, size, crf, max, caps, rates, rate).ShowDialog<FullEncodeChoice?>(owner);
}
