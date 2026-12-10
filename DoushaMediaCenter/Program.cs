using Avalonia;

namespace DoushaMediaCenter;

internal static class Program
{
    // Don't use Avalonia APIs before AppMain is called: things aren't initialized yet.
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        // --mcp-stdio opens no window, so the app ends when the MCP client disconnects, not on a last window close.
        .StartWithClassicDesktopLifetime(args, Mcp.McpHost.IsStdioMode(args)
            ? Avalonia.Controls.ShutdownMode.OnExplicitShutdown
            : Avalonia.Controls.ShutdownMode.OnLastWindowClose);

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
