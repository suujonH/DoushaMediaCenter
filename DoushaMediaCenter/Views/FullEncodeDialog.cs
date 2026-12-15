using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views;

/// <summary>Right-click 转码整片: the one CRF for all selected files. Closes with it, or null.</summary>
public sealed class FullEncodeDialog : ChromeWindow
{
    private FullEncodeDialog(string summary, decimal crf, decimal max)
    {
        Title = "转码整片";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var box = new NumericUpDown { Minimum = 0, Maximum = max, Increment = 1, FormatString = "0.#", Width = 130, Value = crf };
        var ok = new Button { Content = "开始转码", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        box.ValueChanged += (_, _) => ok.IsEnabled = box.Value != null;
        ok.Click += (_, _) => Close((double?)box.Value);
        cancel.Click += (_, _) => Close(null);
        Opened += (_, _) => Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Loaded);
        Content = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(24, 16, 24, 20), MinWidth = 340,
            Children =
            {
                new TextBlock { Text = summary },
                new SettingItem { Header = "CRF", Content = box },
                new TextBlock { Text = "完成后自动设为转码结果", FontSize = 12, Opacity = 0.7 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok },
                },
            },
        };
    }

    public static Task<double?> ShowAsync(Window owner, string summary, decimal crf, decimal max) =>
        new FullEncodeDialog(summary, crf, max).ShowDialog<double?>(owner);
}
