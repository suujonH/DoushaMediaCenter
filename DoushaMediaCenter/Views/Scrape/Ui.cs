using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>Small parts the windows for adding and editing share.</summary>
internal static class Ui
{
    public const string CrossPath = "M5.4,4 L12,10.6 L18.6,4 L20,5.4 L13.4,12 L20,18.6 L18.6,20 L12,13.4 L5.4,20 L4,18.6 L10.6,12 L4,5.4 Z";
    private const string OutPath = "M14,3 V5 H17.6 L7.8,14.8 L9.2,16.2 L19,6.4 V10 H21 V3 Z M19,19 H5 V5 H12 V3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 V12 H19 Z";
    public const string CheckPath = "M9,16.2 L4.8,12 L3.4,13.4 L9,19 L21,7 L19.6,5.6 Z";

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
    public static Button Sign(string path, string tip, Action click)
    {
        var button = new Button
        {
            Width = 22, Height = 22, Padding = new Thickness(0), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center, IsTabStop = false,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new PathIcon { Width = 10, Height = 10, Data = Geometry.Parse(path), [!Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty] = ChoiceBox.Gray },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Opens the page in the browser; hidden without an address.</summary>
    public static Button OpenPage(string? url)
    {
        var web = IsWeb(url);
        var button = Sign(OutPath, web ? url! : "", () => _ = Library.ShellOpen.OpenAsync(url!));
        button.IsVisible = web;
        return button;
    }

    /// <summary>Addresses come from the sites: nothing else of theirs is handed to Windows.</summary>
    public static bool IsWeb(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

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
