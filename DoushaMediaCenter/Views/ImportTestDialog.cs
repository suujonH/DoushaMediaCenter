using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 测试: picks the quality and CRF for a batch 10-second test of the selected files. Closes with the choice, or null.
/// </summary>
public sealed class ImportTestDialog : ChromeWindow
{
    public sealed record Choice(string RungId, double Crf);

    private ImportTestDialog(IReadOnlyList<(string RungId, string Name, double DefaultCrf)> qualities, double? crf)
    {
        Title = "测试";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var quality = new ComboBox { ItemsSource = qualities.Select(q => q.Name).ToList(), SelectedIndex = 0, MinWidth = 140 };
        var value = new NumericUpDown
        {
            Minimum = 0, Maximum = 51, Increment = 1, FormatString = "0.#", Width = 110,
            Value = (decimal)(crf ?? qualities[0].DefaultCrf),
        };
        // While no CRF was given, the CRF follows the chosen quality's default.
        quality.SelectionChanged += (_, _) =>
        {
            if (crf == null && quality.SelectedIndex >= 0) value.Value = (decimal)qualities[quality.SelectedIndex].DefaultCrf;
        };

        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        ok.Click += (_, _) =>
        {
            if (value.Value is { } v && quality.SelectedIndex >= 0) Close(new Choice(qualities[quality.SelectedIndex].RungId, (double)v));
        };
        cancel.Click += (_, _) => Close(null);
        value.PropertyChanged += (_, e) =>
        {
            if (e.Property == NumericUpDown.ValueProperty) ok.IsEnabled = value.Value != null;
        };

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = "质量", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        row.Children.Add(quality);
        row.Children.Add(new TextBlock { Text = "CRF", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) });
        row.Children.Add(value);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Content = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(24, 16, 24, 20), MinWidth = 380,
            Children =
            {
                row,
                new TextBlock { Text = "对选中的文件用 GPU 各测 10 秒", Opacity = 0.7, FontSize = 12 },
                buttons,
            },
        };
    }

    public static Task<Choice?> ShowAsync(Window owner, IReadOnlyList<(string RungId, string Name, double DefaultCrf)> qualities, double? crf) =>
        new ImportTestDialog(qualities, crf).ShowDialog<Choice?>(owner);
}
