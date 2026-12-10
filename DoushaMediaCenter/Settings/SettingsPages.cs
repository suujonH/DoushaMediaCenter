using DoushaMediaCenter.Views.Settings;

namespace DoushaMediaCenter.Settings;

/// <summary>Registry of all settings pages, in display order. Add new categories here.</summary>
public static class SettingsPages
{
    public static IReadOnlyList<SettingsPage> Create() =>
    [
        new("常规", () => new GlobalSettingsView()),
        new("日志", () => new LogSettingsView()),
        new("任务", () => new TaskSettingsView()),
        new("存储", () => new StorageSettingsView()),
        new("转码预设", () => new PresetSettingsView()),
        new("音频", () => new AudioSettingsView()),
        new("分发 Worker", () => new DispatchSettingsView()),
        new("刮削", () => new ScrapeSettingsView()),
        new("发布", () => new PublishSettingsView()),
        new("MCP", () => new Mcp.McpSettingsView()),
    ];
}
