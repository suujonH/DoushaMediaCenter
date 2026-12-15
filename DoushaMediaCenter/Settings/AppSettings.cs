using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Settings;

/// <summary>Program-level settings, stored in app.json next to the executable.</summary>
public sealed class AppSettings
{
    public const string FileName = "app.json";

    /// <summary>Preview panel fields pinned (e.g. "section:文件/大小"): they show even while their group is folded.</summary>
    public List<string> PinnedMetadata { get; set; } = [];

    /// <summary>What 测试 in the import window measures.</summary>
    public QualityTestSettings QualityTest { get; set; } = new();

    /// <summary>Bit rate charts draw smoothed curves.</summary>
    public bool SmoothCharts { get; set; }
}
