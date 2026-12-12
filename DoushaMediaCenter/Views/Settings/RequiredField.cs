using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>A labelled text box; a required one that is still empty shows a red border, a red "!" and "必填项".</summary>
public sealed class RequiredField : UserControl
{
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));

    private readonly TextBox _box;
    private readonly Border _badge;
    private readonly TextBlock _hint;
    private readonly bool _required;

    public RequiredField(string label, string placeholder, bool required, bool secret = false)
    {
        _required = required;
        _badge = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(7),
            Background = Red,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Child = new TextBlock
            {
                Text = "!",
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        _box = new TextBox { PlaceholderText = placeholder, InnerRightContent = _badge, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (secret)
            _box.PasswordChar = '•';
        _hint = new TextBlock { Text = "必填项", FontSize = 11, Foreground = Red, IsVisible = false };
        _box.TextChanged += (_, _) =>
        {
            Refresh();
            Changed?.Invoke();
        };
        Content = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = label, FontWeight = required ? FontWeight.SemiBold : FontWeight.Normal },
                _box,
                _hint,
            },
        };
        Refresh();
    }

    public event Action? Changed;

    public string? Value
    {
        get => string.IsNullOrWhiteSpace(_box.Text) ? null : _box.Text.Trim();
        set => _box.Text = value;
    }

    public bool IsFilled => !_required || Value != null;

    public TextBox Box => _box;

    private void Refresh()
    {
        var missing = _required && string.IsNullOrWhiteSpace(_box.Text);
        _badge.IsVisible = missing;
        _hint.IsVisible = missing;
        _box.BorderBrush = missing ? Red : null;
    }
}
