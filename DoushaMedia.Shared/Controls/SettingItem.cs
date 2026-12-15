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

    /// <summary>Optional small control right after the label, e.g. a link icon.</summary>
    public static readonly StyledProperty<object?> HeaderExtraProperty =
        AvaloniaProperty.Register<SettingItem, object?>(nameof(HeaderExtra));

    public object? HeaderExtra
    {
        get => GetValue(HeaderExtraProperty);
        set => SetValue(HeaderExtraProperty, value);
    }
}
