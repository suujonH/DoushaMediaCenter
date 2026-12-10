using Avalonia.Controls;

namespace DoushaMediaCenter.Settings;

/// <summary>A node in the settings category tree. Pages may nest to any depth.</summary>
public sealed class SettingsPage(string title, Func<Control>? createContent = null)
{
    private Control? _content;

    public string Title { get; } = title;

    public List<SettingsPage> Children { get; } = [];

    /// <summary>Lazily created view for this page; null for pure grouping nodes.</summary>
    public Control? Content => _content ??= createContent?.Invoke();
}
