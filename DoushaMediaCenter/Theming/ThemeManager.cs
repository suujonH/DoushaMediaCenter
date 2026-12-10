using Avalonia;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Theming;

/// <summary>Applies the app-wide light/dark mode and persists the choice.</summary>
public sealed class ThemeManager(JsonSettings<UiSettings> settings)
{
    public ThemeMode Current => settings.Value.Theme;

    public void Load() => Apply();

    public void Set(ThemeMode mode)
    {
        if (mode == Current)
            return;
        settings.Value.Theme = mode;
        settings.Save();
        Apply();
    }

    private void Apply()
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = Current.ToVariant();
    }
}
