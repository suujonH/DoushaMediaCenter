using Avalonia.Styling;

namespace DoushaMediaCenter.Theming;

public enum ThemeMode
{
    System,
    Light,
    Dark,
}

public static class ThemeModeExtensions
{
    public static ThemeVariant ToVariant(this ThemeMode mode) => mode switch
    {
        ThemeMode.Light => ThemeVariant.Light,
        ThemeMode.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default, // Follows the OS setting, including live changes.
    };
}
