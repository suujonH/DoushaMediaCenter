using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Views.Settings;

namespace DoushaMediaEditor;

/// <summary>The editor's settings dialog: just <see cref="EditSettingsView"/>.</summary>
public sealed class EditorSettingsWindow : ChromeWindow
{
    public EditorSettingsWindow()
    {
        Title = "设置";
        Width = 680;
        Height = 600;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = new EditSettingsView { Margin = new Thickness(16, 8, 16, 16) } };
    }
}
