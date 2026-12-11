using Dock.Model.Core;

namespace DoushaMediaCenter.Settings;

/// <summary>Panel arrangement and main-window placement, stored in layout.json and restored at startup.</summary>
public sealed class LayoutSettings
{
    public const string FileName = "layout.json";

    /// <summary>Preview panel: only the audio track that plays is listed (Active), else all (ALL).</summary>
    public bool MetadataActiveTracks { get; set; }

    /// <summary>Preview panel: only the subtitles that show are listed (Active), else all (ALL).</summary>
    public bool MetadataActiveSubtitles { get; set; }

    /// <summary>Docked panels; null means the default layout.</summary>
    public LayoutNode? Root { get; set; }

    /// <summary>Panels that were in floating windows; they come back docked in the main documents area.</summary>
    public List<string> Floating { get; set; } = [];

    /// <summary>Size in the normal (not maximized) state.</summary>
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }

    /// <summary>Top-left corner in the normal state, in screen pixels.</summary>
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }

    /// <summary>
    /// The screen the window was on (its name and pixel bounds), so the window comes back on the same screen even
    /// when the screens have been rearranged.
    /// </summary>
    public string? Screen { get; set; }
    public int? ScreenX { get; set; }
    public int? ScreenY { get; set; }

    /// <summary>Maximized when closed; a minimized window keeps the state it had before.</summary>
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
