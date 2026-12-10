using DoushaMediaCenter.Views.Settings;

namespace DoushaMediaCenter.Settings;

/// <summary>Registry of all settings pages, in display order. Add new categories here.</summary>
public static class SettingsPages
{
    public static IReadOnlyList<SettingsPage> Create() =>
    [
        new("Global", () => new GlobalSettingsView()),
        new("Log", () => new LogSettingsView()),
        new("Tasks", () => new TaskSettingsView()),
    ];
}
