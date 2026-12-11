using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Settings;

/// <summary>Program-level settings, stored in app.json next to the executable.</summary>
public sealed class AppSettings
{
    public const string FileName = "app.json";

    /// <summary>Lowest level the log keeps.</summary>
    public LogLevel LogLevel { get; set; } = LogLevel.Info;

    /// <summary>Most log lines kept in memory; older ones are dropped.</summary>
    public int MaxLogLines { get; set; } = 1000;
}
