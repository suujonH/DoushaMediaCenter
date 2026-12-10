using Dock.Model.Core;

namespace DoushaMediaCenter.Settings;

/// <summary>Panel arrangement and main-window size, stored in layout.json and restored at startup.</summary>
public sealed class LayoutSettings
{
    public const string FileName = "layout.json";

    /// <summary>Docked panels; null means the default layout.</summary>
    public LayoutNode? Root { get; set; }

    /// <summary>Panels that were in floating windows; they come back docked in the main documents area.</summary>
    public List<string> Floating { get; set; } = [];

    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>
/// One dock in the tree: a split (<see cref="Children"/>) or a tab group (<see cref="Panels"/>, by panel Id).
/// </summary>
public sealed class LayoutNode
{
    public string? Id { get; set; }
    public double? Proportion { get; set; }

    public Orientation? Orientation { get; set; }
    public List<LayoutNode>? Children { get; set; }

    public List<string>? Panels { get; set; }
    public string? Active { get; set; }
}
