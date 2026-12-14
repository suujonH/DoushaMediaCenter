using Avalonia;
using Avalonia.Controls;

namespace DoushaMediaCenter.Controls;

/// <summary>One row on a settings page: a label on the left, the editor (Content) on the right.</summary>
public class SettingItem : ContentControl
{
    public static readonly StyledProperty<string?> HeaderProperty =
        AvaloniaProperty.Register<SettingItem, string?>(nameof(Header));

    public string? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }
}
