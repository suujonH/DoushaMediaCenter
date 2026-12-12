using Avalonia.Threading;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Mcp;

/// <summary>The app's MCP service: settings (mcp.json), the HTTP server and the stdio mode, on the app's own services.</summary>
public sealed class McpHost : IAsyncDisposable
{
    public const string StdioArgument = "--mcp-stdio";

    public McpHost(App app)
    {
        Settings = new JsonSettings<McpSettings>(app.AppDatabase, "mcp", McpSettings.FileName);
        Backend = new McpBackend
        {
            Database = app.Database,
            Transcode = app.Transcode,
            Workers = app.Workers,
            Files = app.Files,
            Tasks = app.Tasks,
            Publisher = app.Publisher,
            Libraries = app.Libraries,
            AppSettings = app.AppSettings.Value,
            McpSettings = () => Settings.Value,
            OnUi = f => Dispatcher.UIThread.InvokeAsync(f).GetTask(),
        };
        Server = new McpHttpServer(Backend, () => Settings.Value, SetStatus);
    }

    public JsonSettings<McpSettings> Settings { get; }

    public McpBackend Backend { get; }

    public McpHttpServer Server { get; }

    /// <summary>Server state shown in Settings, e.g. "运行中：http://127.0.0.1:8781/mcp".</summary>
    public string Status { get; private set; } = "未启动";

    public event Action? StatusChanged;

    public static bool IsStdioMode(IEnumerable<string>? args) => args?.Contains(StdioArgument, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>Saves the settings and starts, stops or restarts the HTTP server to match.</summary>
    public Task SaveAndApplyAsync()
    {
        Settings.Save();
        return Server.ApplyAsync();
    }

    /// <summary>The ready-made .mcp.json for this machine.</summary>
    public string ClientConfig() =>
        McpServerSetup.ClientConfig(Settings.Value.Port, Settings.Value.Token, Environment.ProcessPath);

    /// <summary>Serves MCP over stdin/stdout until the client disconnects.</summary>
    public Task RunStdioAsync() =>
        McpServerSetup.RunStreamAsync(Backend, Console.OpenStandardInput(), Console.OpenStandardOutput());

    private void SetStatus(string status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}
