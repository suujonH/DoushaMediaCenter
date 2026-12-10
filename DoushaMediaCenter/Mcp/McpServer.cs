using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DoushaMediaCenter.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace DoushaMediaCenter.Mcp;

/// <summary>Shared MCP server setup for the HTTP and stdio transports.</summary>
public static class McpServerSetup
{
    public const string Path = "/mcp";
    public const string ServerName = "doushamedia";

    private const string Instructions =
        "DoushaMediaCenter：本地媒体管理端。文件以 sha256 标识；先 list_files/get_file 查询，plan_transcode 预览，" +
        "queue_transcode 入队，list_jobs/get_job 跟踪。cancel_job、publish_catalog 需 confirm=true。" +
        " Files are identified by sha256. Destructive tools need confirm=true.";

    public static IMcpServerBuilder AddDoushaMcp(this IServiceCollection services, McpBackend backend)
    {
        services.AddSingleton(backend);
        return services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = ServerName,
                    Title = "DoushaMediaCenter",
                    Version = typeof(McpServerSetup).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                };
                options.ServerInstructions = Instructions;
            })
            .WithTools<McpTools>()
            .WithTools<McpLibraryTools>()
            .WithResources<McpResources>();
    }

    /// <summary>Serves MCP over the given streams (stdin/stdout for --mcp-stdio) until the client disconnects.</summary>
    public static async Task RunStreamAsync(McpBackend backend, Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddDoushaMcp(backend).WithStreamServerTransport(input, output);
        using var host = builder.Build();
        await host.RunAsync(cancellationToken);
    }

    /// <summary>A ready-made .mcp.json with the HTTP and the stdio form.</summary>
    public static string ClientConfig(int port, string? token, string? executable)
    {
        var http = new JsonObject { ["type"] = "http", ["url"] = $"http://127.0.0.1:{port}{Path}" };
        if (!string.IsNullOrEmpty(token))
            http["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" };
        var stdio = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = executable ?? "DoushaMediaCenter.exe",
            ["args"] = new JsonArray("--mcp-stdio"),
        };
        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject { [ServerName] = http, [ServerName + "-stdio"] = stdio },
        };
        return root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}

/// <summary>
/// The Streamable HTTP endpoint at http://127.0.0.1:&lt;port&gt;/mcp (localhost only). Restarts when its port or on/off
/// setting changes; the token is checked per request, so changing it needs no restart.
/// </summary>
public sealed class McpHttpServer(McpBackend backend, Func<McpSettings> settings, Action<string>? reportStatus = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;
    private (bool Enabled, int Port)? _running;

    public bool IsRunning => _app != null;

    public string Url => $"http://127.0.0.1:{settings().Port}{McpServerSetup.Path}";

    /// <summary>Starts, stops or restarts to match the settings. Throws nothing; failures go to the status.</summary>
    public async Task ApplyAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var wanted = (settings().Enabled, settings().Port);
            if (_running == wanted && (_app != null || !wanted.Enabled))
                return;
            await StopCoreAsync();
            _running = wanted;
            if (!wanted.Enabled)
            {
                reportStatus?.Invoke("已关闭");
                return;
            }
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls($"http://127.0.0.1:{wanted.Port}");
                builder.Services.AddDoushaMcp(backend).WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless);
                var app = builder.Build();
                app.Use(Guard);
                app.MapMcp(McpServerSetup.Path);
                await app.StartAsync();
                _app = app;
                reportStatus?.Invoke($"运行中：{Url}");
                Log.Info("MCP", $"MCP server listening on {Url}");
            }
            catch (Exception e)
            {
                reportStatus?.Invoke($"启动失败：{e.Message}");
                Log.Error("MCP", $"MCP server could not start on port {wanted.Port}: {e.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Rejects pages of other sites (DNS rebinding) and, when a token is set, requests without it.</summary>
    private async Task Guard(HttpContext context, RequestDelegate next)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !IsLocalOrigin(origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var token = settings().Token;
        if (!string.IsNullOrEmpty(token))
        {
            var header = context.Request.Headers.Authorization.ToString();
            var given = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }
        }
        await next(context);
    }

    private static bool IsLocalOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host == "localhost");

    private async Task StopCoreAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }
}
