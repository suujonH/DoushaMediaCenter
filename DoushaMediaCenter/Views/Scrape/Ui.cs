using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;
using Material.Icons;
using Material.Icons.Avalonia;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>Small parts the windows for adding and editing share.</summary>
internal static class Ui
{
    public static readonly IBrush Green = new SolidColorBrush(Color.Parse("#30A46C"));

    public static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));

    public static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#D97706"));

    public static DynamicResourceExtension Accent => new("SystemControlForegroundAccentBrush");

    public static DynamicResourceExtension Line => new("SystemControlForegroundBaseLowBrush");

    public static TextBlock Gray(string text = "") => new()
    {
        Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        [!TextBlock.ForegroundProperty] = ChoiceBox.Gray,
    };

    public static Button Button(string text, Action click, bool accent = false)
    {
        var button = new Button { Content = text, Padding = new Thickness(16, 5) };
        if (accent)
            button.Classes.Add("accent");
        button.Click += (_, _) => click();
        return button;
    }

    public static Button Small(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 3), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>A button that is only its sign.</summary>
    public static Button Sign(MaterialIconKind kind, string tip, Action click)
    {
        var button = new Button
        {
            Width = 22, Height = 22, Padding = new Thickness(0), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center, IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new MaterialIcon { Kind = kind, IconSize = 16, [!Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty] = ChoiceBox.Gray },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Opens the page in the browser; hidden without an address.</summary>
    public static Button OpenPage(string? url)
    {
        var web = MetaFields.IsWeb(url);
        var button = Sign(MaterialIconKind.OpenInNew, web ? url! : "", () => _ = Library.ShellOpen.OpenAsync(url!));
        button.IsVisible = web;
        return button;
    }

    public static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.AddRange(children);
        return row;
    }

    public static T Left<T>(this T control) where T : Control => Docked(control, Avalonia.Controls.Dock.Left);

    public static T Right<T>(this T control) where T : Control => Docked(control, Avalonia.Controls.Dock.Right);

    public static T Top<T>(this T control) where T : Control => Docked(control, Avalonia.Controls.Dock.Top);

    public static T Bottom<T>(this T control) where T : Control => Docked(control, Avalonia.Controls.Dock.Bottom);

    private static T Docked<T>(T control, Avalonia.Controls.Dock side) where T : Control
    {
        DockPanel.SetDock(control, side);
        return control;
    }
}
