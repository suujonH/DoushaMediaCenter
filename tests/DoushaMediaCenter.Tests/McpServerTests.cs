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
    private const string S3Secret = "s3-secret-value-123";
    private const string JoinSecret = "join-secret-value-456";
    private const string PublishToken = "publish-token-value-789";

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
        pipeline.Value.Storage.Distribution = new S3Location { Bucket = "dist", AccessKeyId = "AKIDDIST", SecretAccessKey = S3Secret };
        pipeline.Value.Dispatch.JoinSecret = JoinSecret;
        pipeline.Value.Publish.Token = PublishToken;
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
            Files = files,
            Libraries = new MediaLibrary.LibraryService(_db.Database, pipeline),
            Workers = new WorkerStore(_db.App),
            Tasks = tasks,
            AppSettings = new AppSettings(),
            McpSettings = () => _mcpSettings,
            CatalogPath = Path.Combine(_db.Directory, "catalog.db"),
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
    public async Task Lists_all_tools_and_resources()
    {
        var tools = (await _client.ListToolsAsync()).Select(t => t.Name).ToHashSet();
        string[] expected =
        [
            "list_files", "get_file", "find_orphans", "add_files", "list_tasks", "get_task", "list_presets", "plan_transcode",
            "queue_transcode", "list_jobs", "get_job", "retry_job", "cancel_job", "list_workers", "export_catalog",
            "publish_catalog", "get_settings", "create_library", "create_library_item", "move_item", "set_item_order",
        ];
        Assert.All(expected, name => Assert.Contains(name, tools));

        var resources = (await _client.ListResourcesAsync()).Select(r => r.Uri).ToList();
        Assert.Contains(McpResources.ArchitectureUri, resources);
        Assert.Contains(McpResources.SchemaUri, resources);
    }

    [Fact]
    public async Task Library_flow_is_drivable_end_to_end_without_leaving_copies_in_unsorted()
    {
        var store = _backend.Libraries!.Store;
        // The transcode flow adopts a recorded file into 未分类 first.
        store.CreateItems([(ItemRecord.New(LibraryStore.UnsortedId, null, ItemKind.Video, "散片") with { SortOrder = -1 }, _video)]);

        // No libraryId: must not land in 未分类, a 电影 library is created instead.
        var added = await CallJsonAsync("add_to_library", new() { ["sha256"] = new[] { _video }, ["title"] = "第一集" });
        Assert.NotEqual(LibraryStore.UnsortedId, added.GetProperty("libraryId").GetString());
        Assert.Empty(store.ListItems(LibraryStore.UnsortedId));

        var library = await CallJsonAsync("create_library", new() { ["name"] = "剧集", ["category"] = "Video" });
        var libraryId = library.GetProperty("id").GetString()!;
        var series = await CallJsonAsync("create_library_item", new() { ["libraryId"] = libraryId, ["kind"] = "Collection", ["name"] = "某剧" });
        var season = await CallJsonAsync("create_library_item", new()
        {
            ["libraryId"] = libraryId, ["kind"] = "Session", ["name"] = "第 1 季", ["number"] = 1,
            ["parentId"] = series.GetProperty("itemId").GetString(),
        });
        Assert.Equal(1, season.GetProperty("number").GetInt32());

        var episodeId = added.GetProperty("itemId").GetString()!;
        await CallJsonAsync("move_item", new() { ["itemId"] = episodeId, ["libraryId"] = libraryId, ["parentId"] = season.GetProperty("itemId").GetString() });
        var order = await CallJsonAsync("set_item_order", new() { ["itemId"] = episodeId, ["sortOrder"] = 3 });
        Assert.Equal(3, order.GetProperty("sortOrder").GetInt32());

        var moved = store.GetItem(episodeId)!;
        Assert.Equal(libraryId, moved.LibraryId);
        Assert.Equal(season.GetProperty("itemId").GetString(), moved.ParentId);
        Assert.Single(store.ListItems(libraryId).Where(i => i.Kind == ItemKind.Video));
    }

    [Fact]
    public async Task Library_tools_reject_bad_input()
    {
        Assert.True((await CallAsync("create_library", new() { ["name"] = "x", ["category"] = "Nope" })).IsError);
        Assert.True((await CallAsync("create_library_item", new() { ["libraryId"] = LibraryStore.UnsortedId, ["kind"] = "Collection", ["name"] = "x" })).IsError);
        Assert.True((await CallAsync("move_item", new() { ["itemId"] = "missing", ["libraryId"] = LibraryStore.UnsortedId })).IsError);
        Assert.True((await CallAsync("set_item_order", new() { ["itemId"] = "missing", ["sortOrder"] = 1 })).IsError);
    }

    [Fact]
    public async Task Get_settings_redacts_secrets()
    {
        var (isError, text) = await CallAsync("get_settings");
        Assert.False(isError, text);
        foreach (var secret in new[] { S3Secret, JoinSecret, PublishToken, Token, "AKIDDIST" })
            Assert.DoesNotContain(secret, text);
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(McpJson.Redacted, json.GetProperty("pipeline").GetProperty("storage").GetProperty("distribution").GetProperty("secretAccessKey").GetString());
        Assert.Equal(McpJson.Redacted, json.GetProperty("mcp").GetProperty("token").GetString());
        Assert.Equal("dist", json.GetProperty("pipeline").GetProperty("storage").GetProperty("distribution").GetProperty("bucket").GetString());
        Assert.Equal(_mcpSettings.Port, json.GetProperty("mcp").GetProperty("port").GetInt32());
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
    public async Task Get_file_returns_media_and_audio()
    {
        var json = await CallJsonAsync("get_file", new() { ["sha256"] = _video });
        Assert.Equal(1920, json.GetProperty("mediaInfo").GetProperty("width").GetInt32());
        Assert.Equal("aac", json.GetProperty("audio")[0].GetProperty("codec").GetString());

        var list = await CallJsonAsync("list_files", new() { ["query"] = _video[..8] });
        Assert.Equal(1, list.GetProperty("total").GetInt32());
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

        var job = await CallJsonAsync("get_job", new() { ["id"] = id });
        Assert.Equal("1080-h265", job.GetProperty("plan").GetProperty("video")[0].GetProperty("id").GetString());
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
    public async Task Destructive_tools_require_confirm()
    {
        var id = Guid.NewGuid().ToString();
        _backend.Jobs.Add(id, _video, "movie.mkv", null, TranscodePreset.StandardName, "{}", JobState.Pending);

        var (isError, text) = await CallAsync("cancel_job", new() { ["id"] = id });
        Assert.True(isError);
        Assert.Contains("confirm=true", text);
        Assert.Equal(JobState.Pending, _backend.Jobs.Get(id)!.State);

        (isError, _) = await CallAsync("cancel_job", new() { ["id"] = id, ["confirm"] = false });
        Assert.True(isError);
        Assert.Equal(JobState.Pending, _backend.Jobs.Get(id)!.State);

        var canceled = await CallJsonAsync("cancel_job", new() { ["id"] = id, ["confirm"] = true });
        Assert.Equal("Canceled", canceled.GetProperty("state").GetString());
        Assert.Equal(JobState.Canceled, _backend.Jobs.Get(id)!.State);

        (isError, text) = await CallAsync("publish_catalog");
        Assert.True(isError);
        Assert.Contains("confirm=true", text);
    }

    [Fact]
    public async Task Export_catalog_writes_the_file()
    {
        var json = await CallJsonAsync("export_catalog");
        Assert.True(File.Exists(json.GetProperty("path").GetString()));
        Assert.Equal(0, json.GetProperty("videos").GetInt32());
        Assert.True(json.GetProperty("tables").EnumerateObject().Any());
    }

    [Fact]
    public async Task Resources_return_schema_and_architecture()
    {
        var schema = await _client.ReadResourceAsync(McpResources.SchemaUri);
        var sql = string.Concat(schema.Contents.OfType<TextResourceContents>().Select(c => c.Text));
        Assert.Contains("CREATE TABLE File", sql);
        Assert.Contains("CREATE VIEW OrphanFile", sql);

        var architecture = await _client.ReadResourceAsync(McpResources.ArchitectureUri);
        Assert.Contains("DoushaMedia", string.Concat(architecture.Contents.OfType<TextResourceContents>().Select(c => c.Text)));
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
            Assert.Contains(tools, t => t.Name == "get_settings");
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
