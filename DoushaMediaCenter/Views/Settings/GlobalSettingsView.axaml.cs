using Avalonia.Controls;
using DoushaMediaCenter.Theming;

namespace DoushaMediaCenter.Views.Settings;

public partial class GlobalSettingsView : UserControl
{
    public GlobalSettingsView()
    {
        InitializeComponent();

        var theme = App.Current.Theme;
        (theme.Current switch
        {
            ThemeMode.Light => LightTheme,
            ThemeMode.Dark => DarkTheme,
            _ => SystemTheme,
        }).IsChecked = true;

        // Changes apply immediately; there is no Save button.
        SystemTheme.IsCheckedChanged += (_, _) => { if (SystemTheme.IsChecked == true) theme.Set(ThemeMode.System); };
        LightTheme.IsCheckedChanged += (_, _) => { if (LightTheme.IsChecked == true) theme.Set(ThemeMode.Light); };
        DarkTheme.IsCheckedChanged += (_, _) => { if (DarkTheme.IsChecked == true) theme.Set(ThemeMode.Dark); };
    }
}
