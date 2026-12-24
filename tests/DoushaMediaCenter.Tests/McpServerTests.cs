using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Mcp;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DoushaMediaCenter.Tests;

/// <summary>The MCP server hosted in-process on a free localhost port, driven by the SDK client.</summary>
public sealed class McpServerTests : IAsyncLifetime
{
    private const string Token = "mcp-test-token";

    private readonly TestDatabase _db = new();
    private readonly McpSettings _mcpSettings = new() { Port = FreePort(), Token = Token };
    private McpBackend _backend = null!;
    private McpHttpServer _server = null!;
    private McpClient _client = null!;
    private string _video = null!;
    private TestStorages _storages = null!;

    public async Task InitializeAsync()
    {
        _video = _db.AddVideo();
        // Not saved: the file name only decides where Save() would write.
        var pipeline = new JsonSettings<PipelineSettings>($"mcp-test-{Guid.NewGuid():N}.json");
        _storages = new TestStorages(_db);
        _storages.AddLocalArchive();
        var tasks = new TaskCenter();
        var files = new FileRegistry(_db.Database, tasks);
        _backend = new McpBackend
        {
            Database = _db.Database,
            Transcode = new TranscodeService(_db.Database, pipeline, tasks, files, _storages.Store)
            {
                StorageFactory = _storages.Create,
            },
        };
        _server = new McpHttpServer(_backend, () => _mcpSettings);
        await _server.ApplyAsync();
        Assert.True(_server.IsRunning);
        _client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(_server.Url),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" },
        }));
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
        _db.Dispose();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<(bool IsError, string Text)> CallAsync(string tool, Dictionary<string, object?>? args = null)
    {
        var result = await _client.CallToolAsync(tool, args ?? []);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        return (result.IsError == true, text);
    }

    private async Task<JsonElement> CallJsonAsync(string tool, Dictionary<string, object?>? args = null)
    {
        var (isError, text) = await CallAsync(tool, args);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task Offers_only_the_transcode_tools()
    {
        var tools = (await _client.ListToolsAsync()).Select(t => t.Name).Order();
        Assert.Equal(["list_files", "list_presets", "plan_transcode", "queue_transcode"], tools);
        Assert.Null(_client.ServerCapabilities.Resources);
    }

    [Fact]
    public async Task Plan_transcode_infers_a_plan_without_side_effects()
    {
        var json = await CallJsonAsync("plan_transcode", new() { ["sha256"] = _video[..12], ["preset"] = "兼容 H.264" });
        Assert.Equal(_video, json.GetProperty("sha256").GetString());
        Assert.Equal("兼容 H.264", json.GetProperty("preset").GetString());
        var rungs = json.GetProperty("plan").GetProperty("video").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Equal("1080-h264", rungs[0]);
        Assert.All(rungs, id => Assert.EndsWith("-h264", id));
        Assert.Single(json.GetProperty("plan").GetProperty("audio").EnumerateArray());
        Assert.Empty(_backend.Jobs.List());

        var (isError, text) = await CallAsync("plan_transcode", new() { ["sha256"] = _video, ["preset"] = "no such preset" });
        Assert.True(isError);
        Assert.Contains("no such preset", text);
    }

    [Fact]
    public async Task Names_are_neither_listed_nor_searchable()
    {
        _backend.Jobs.Add(Guid.NewGuid().ToString(), _video, "secret movie.mkv", @"C:\films\secret movie.mkv", TranscodePreset.StandardName, "{}", JobState.Pending);

        var (isError, text) = await CallAsync("list_files", new() { ["query"] = _video[..8] });
        Assert.False(isError, text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("fileName", text, StringComparison.OrdinalIgnoreCase);
        var file = Assert.Single(JsonDocument.Parse(text).RootElement.GetProperty("files").EnumerateArray());
        Assert.Equal(_video, file.GetProperty("sha256").GetString());
        Assert.Equal(1920, file.GetProperty("width").GetInt32());

        Assert.Equal(0, (await CallJsonAsync("list_files", new() { ["query"] = "secret" })).GetProperty("total").GetInt32());
        Assert.DoesNotContain("secret", (await CallAsync("queue_transcode", new() { ["sha256"] = new[] { _video } })).Text);
    }

    [Fact]
    public async Task Queue_transcode_adds_a_pending_job_once()
    {
        var args = new Dictionary<string, object?> { ["sha256"] = new[] { _video }, ["confirm"] = false };
        var first = await CallJsonAsync("queue_transcode", args);
        var id = first.GetProperty("results")[0].GetProperty("jobId").GetString();
        Assert.Equal("Pending", first.GetProperty("results")[0].GetProperty("state").GetString());

        var second = await CallJsonAsync("queue_transcode", args);
        Assert.Equal(id, second.GetProperty("results")[0].GetProperty("jobId").GetString());
        Assert.True(second.GetProperty("results")[0].GetProperty("alreadyQueued").GetBoolean());

        using var plan = JsonDocument.Parse(_backend.Jobs.Get(id!)!.Plan);
        Assert.Equal("1080-h265", plan.RootElement.GetProperty("video")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Queue_transcode_is_refused_without_an_archive_storage()
    {
        _storages.Store.Delete(_storages.Store.Archive!.Id);
        var (isError, text) = await CallAsync("queue_transcode", new() { ["sha256"] = new[] { _video }, ["confirm"] = false });
        Assert.True(isError);
        Assert.Contains("未设置归档存储", text);
        Assert.Empty(new DoushaMediaCenter.Data.TranscodeStore(_db.Database).List());
    }

    [Fact]
    public async Task Requests_without_the_token_or_from_other_sites_are_refused()
    {
        using var http = new HttpClient();
        var body = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        using var noToken = new StringContent(body, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(_server.Url, noToken)).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, _server.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Authorization", $"Bearer {Token}");
        request.Headers.Add("Origin", "http://evil.example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Stream_transport_serves_the_same_tools_and_ends_with_the_client()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var server = McpServerSetup.RunStreamAsync(_backend, toServer.Reader.AsStream(), toClient.Writer.AsStream());
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())))
        {
            var tools = await client.ListToolsAsync();
            Assert.Contains(tools, t => t.Name == "queue_transcode");
        }
        // As when the agent closes stdin.
        await toServer.Writer.CompleteAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Client_config_has_http_and_stdio_forms()
    {
        using var json = JsonDocument.Parse(McpServerSetup.ClientConfig(8781, "abc", @"C:\apps\DoushaMediaCenter.exe"));
        var servers = json.RootElement.GetProperty("mcpServers");
        Assert.Equal("http://127.0.0.1:8781/mcp", servers.GetProperty("doushamedia").GetProperty("url").GetString());
        Assert.Equal("Bearer abc", servers.GetProperty("doushamedia").GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Equal("--mcp-stdio", servers.GetProperty("doushamedia-stdio").GetProperty("args")[0].GetString());
    }
}
