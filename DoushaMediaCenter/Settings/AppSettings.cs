using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Settings;

/// <summary>Program-level settings, stored in app.json next to the executable.</summary>
public sealed class AppSettings
{
    public const string FileName = "app.json";

    /// <summary>Preview panel groups pinned open (e.g. "section:文件"): their rows show even while folded.</summary>
    public List<string> PinnedMetadata { get; set; } = [];

}
