using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Mcp;

/// <summary>The running services the MCP tools work on: the app's own instances, so the UI shows every change.</summary>
public sealed class McpBackend
{
    public required ResourceDatabase Database { get; init; }

    public required TranscodeService Transcode { get; init; }

    public PipelineSettings Pipeline => Transcode.Settings.Value;

    public TranscodeStore Jobs => Transcode.Store;
}
