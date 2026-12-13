using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>
/// Builds a settings page in code: one <see cref="SettingItem"/> row per option, each change written back through its
/// setter and saved at once (there is no Save button). Rarely needed options go into <see cref="Advanced"/>.
/// </summary>
public sealed class SettingsForm
{
    private readonly Action _save;

    public SettingsForm(Action save, StackPanel? panel = null)
    {
        _save = save;
        Panel = panel ?? new StackPanel { Spacing = 8 };
    }

    public StackPanel Panel { get; }

    public void Section(string title) => Panel.Children.Add(new TextBlock
    {
        Text = title,
        FontWeight = Avalonia.Media.FontWeight.SemiBold,
        Margin = new Thickness(0, Panel.Children.Count == 0 ? 0 : 12, 0, 0),
    });

    public TextBlock Note(string text)
    {
        var block = new TextBlock { Text = text, FontSize = 12, Opacity = 0.6, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        Panel.Children.Add(block);
        return block;
    }

    /// <summary>Hover help for the row added last (instead of a line of text under it).</summary>
    public void Tip(string text)
    {
        if (Panel.Children.Count > 0)
            ToolTip.SetTip(Panel.Children[^1], text);
    }

    public void Row(string header, Control editor) => Panel.Children.Add(new SettingItem { Header = header, Content = editor });

    public TextBox Text(string header, Func<string?> get, Action<string?> set, string? watermark = null, bool secret = false,
        double width = 280)
    {
        var box = new TextBox { Text = get() ?? "", PlaceholderText = watermark, Width = width };
        Control editor = box;
        if (secret)
        {
            box.PasswordChar = '•';
            var reveal = new ToggleButton { Content = "显示", Padding = new Thickness(8, 4) };
            reveal.IsCheckedChanged += (_, _) => box.PasswordChar = reveal.IsChecked == true ? '\0' : '•';
            editor = Horizontal(box, reveal);
        }
        box.TextChanged += (_, _) =>
        {
            set(string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim());
            _save();
        };
        Row(header, editor);
        return box;
    }

    public TextBox Folder(string header, Func<string?> get, Action<string?> set, string? watermark = null)
    {
        var box = new TextBox { Text = get() ?? "", PlaceholderText = watermark, Width = 240 };
        box.TextChanged += (_, _) =>
        {
            set(string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim());
            _save();
        };
        var browse = new Button { Content = "浏览…", Padding = new Thickness(8, 4) };
        browse.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(browse)?.StorageProvider is not { } storage)
                return;
            var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = header });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path)
                box.Text = path;
        };
        Row(header, Horizontal(box, browse));
        return box;
    }

    public NumericUpDown Number(string header, Func<double> get, Action<double> set, double min, double max,
        double increment = 1, string format = "0")
    {
        var number = new NumericUpDown
        {
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)increment,
            FormatString = format,
            Value = (decimal)Math.Clamp(get(), min, max),
            MinWidth = 140,
        };
        number.ValueChanged += (_, e) =>
        {
            if (e.NewValue is not { } value)
                return;
            set((double)value);
            _save();
        };
        Row(header, number);
        return number;
    }

    /// <summary>Slider snapped to <paramref name="step"/>, with the value shown on its right.</summary>
    public Slider Slider(string header, Func<double> get, Action<double> set, double min, double max, double step, string format)
    {
        var slider = new Slider
        {
            Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true,
            Value = Math.Clamp(get(), min, max), Width = 200, VerticalAlignment = VerticalAlignment.Center,
        };
        var value = new TextBlock
        {
            Text = slider.Value.ToString(format), MinWidth = 40, TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        slider.ValueChanged += (_, e) =>
        {
            // Snap away float noise (0.35000000000000003).
            var v = Math.Round(Math.Round(e.NewValue / step) * step, 6);
            value.Text = v.ToString(format);
            set(v);
            _save();
        };
        Row(header, Horizontal(slider, value));
        return slider;
    }

    public ToggleSwitch Toggle(string header, Func<bool> get, Action<bool> set)
    {
        var toggle = new ToggleSwitch { IsChecked = get(), OnContent = "开", OffContent = "关" };
        toggle.IsCheckedChanged += (_, _) =>
        {
            set(toggle.IsChecked == true);
            _save();
        };
        Row(header, toggle);
        return toggle;
    }

    public ComboBox Choice<T>(string header, IReadOnlyList<T> items, Func<T> get, Action<T> set, double width = 200)
    {
        var combo = new ComboBox { ItemsSource = items, SelectedItem = get(), MinWidth = width };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not T value)
                return;
            set(value);
            _save();
        };
        Row(header, combo);
        return combo;
    }

    /// <summary>A read-only value with a copy button, e.g. a secret or a ready-made command.</summary>
    public TextBox Copyable(string header, string value, double width = 280)
    {
        var box = new TextBox { Text = value, IsReadOnly = true, Width = width };
        var copy = new Button { Content = "复制", Padding = new Thickness(8, 4) };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(copy)?.Clipboard is { } clipboard)
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, box.Text ?? "");
        };
        Row(header, Horizontal(box, copy));
        return box;
    }

    /// <summary>A collapsed "高级" section; options added to the returned form go inside it.</summary>
    public SettingsForm Advanced(string title = "高级")
    {
        var inner = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        Panel.Children.Add(new Expander
        {
            Header = title,
            Content = inner,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 0),
        });
        return new SettingsForm(_save, inner);
    }

    public static StackPanel Horizontal(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.AddRange(children);
        return panel;
    }
}
