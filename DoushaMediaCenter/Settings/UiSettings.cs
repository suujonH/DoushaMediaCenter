using DoushaMediaCenter.Theming;

namespace DoushaMediaCenter.Settings;

/// <summary>Appearance preferences, stored in ui.json.</summary>
public sealed class UiSettings
{
    public const string FileName = "ui.json";

    public ThemeMode Theme { get; set; } = ThemeMode.System;
}
