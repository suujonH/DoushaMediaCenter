using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Mcp;

/// <summary>
/// The running services the MCP tools work on. The app passes its own instances (so the UI shows every change);
/// tests pass their own. Optional services that are missing make the tools that need them fail with a message.
/// </summary>
public sealed class McpBackend
{
    public required ResourceDatabase Database { get; init; }

    public required TranscodeService Transcode { get; init; }

    public WorkerStore? Workers { get; init; }

    public FileRegistry? Files { get; init; }

    public TaskCenter? Tasks { get; init; }

    public CatalogPublisher? Publisher { get; init; }

    public MediaLibrary.LibraryService? Libraries { get; init; }

    public AppSettings? AppSettings { get; init; }

    public Func<McpSettings>? McpSettings { get; init; }

    /// <summary>Where export_catalog writes catalog.db.</summary>
    public string CatalogPath { get; init; } = CatalogPublisher.CatalogPath;

    /// <summary>Runs a function on the UI thread (task-center collections are UI-thread only). Inline by default.</summary>
    public Func<Func<object?>, Task<object?>> OnUi { get; init; } = f => Task.FromResult(f());

    public PipelineSettings Pipeline => Transcode.Settings.Value;

    public TranscodeStore Jobs => Transcode.Store;

    public async Task<T> UiAsync<T>(Func<T> func) => (T)(await OnUi(() => func()))!;
}
