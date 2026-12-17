using System.IO.Compression;
using System.Net;
using System.Text;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Tests;

/// <summary>WorkerBundle against a stub handler and local zip fixtures (never the network).</summary>
public sealed class WorkerBundleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dousha-wb-" + Guid.NewGuid().ToString("N"));

    public WorkerBundleTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class StubHandler(Func<Uri, (HttpStatusCode, byte[])> route) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            var (status, body) = route(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
        }
    }

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }

        return memory.ToArray();
    }

    private static string Manifest(int schema) =>
        $$"""{"version":"0.6.0","syncSchemaVersion":{{schema}},"compatibilityDate":"2025-06-01"}""";

    private static byte[] Json(string text) => Encoding.UTF8.GetBytes(text);

    private static string Release(string tag, string asset) =>
        $$"""{"tag_name":"{{tag}}","assets":[{"name":"{{asset}}","browser_download_url":"https://example.test/{{tag}}/{{asset}}"}]}""";

    private WorkerBundle Bundle(StubHandler handler, CloudflareSettings? settings = null)
    {
        settings ??= new CloudflareSettings();
        return new WorkerBundle(new HttpClient(handler), () => settings, Path.Combine(_root, "cache"));
    }

    private static StubHandler GithubStub(int schema = SyncSchema.Version) => new(uri =>
    {
        var url = uri.AbsoluteUri;
        if (url.EndsWith("DoushaMediaBackend/releases/latest")) return (HttpStatusCode.OK, Json(Release("v0.6.0", "dousha-backend-worker.zip")));
        if (url.EndsWith("DoushaMediaWeb/releases/latest")) return (HttpStatusCode.OK, Json(Release("v1.2.3", "dousha-web.zip")));
        if (url.EndsWith("dousha-backend-worker.zip"))
            return (HttpStatusCode.OK, Zip(("worker.js", "export default {}"), ("manifest.json", Manifest(schema))));
        if (url.EndsWith("dousha-web.zip"))
            return (HttpStatusCode.OK, Zip(("index.html", "<html/>"), ("assets/app.js", "x"), ("assets/", "")));
        return (HttpStatusCode.NotFound, []);
    });

    [Fact]
    public async Task LoadsFromLocalDirectoryWithoutNetwork()
    {
        var dir = Path.Combine(_root, "bundle");
        Directory.CreateDirectory(Path.Combine(dir, "worker"));
        Directory.CreateDirectory(Path.Combine(dir, "web", "assets"));
        File.WriteAllText(Path.Combine(dir, "worker", "worker.js"), "export default {}");
        File.WriteAllText(Path.Combine(dir, "worker", "manifest.json"), Manifest(SyncSchema.Version));
        File.WriteAllText(Path.Combine(dir, "web", "index.html"), "<html/>");
        File.WriteAllText(Path.Combine(dir, "web", "assets", "app.js"), "x");

        var handler = GithubStub();
        var bundle = Bundle(handler, new CloudflareSettings { BundleDirectory = dir });
        var files = await bundle.LoadAsync(null, CancellationToken.None);

        Assert.Empty(handler.Requests);
        Assert.Equal("0.6.0", files.Version);
        Assert.Equal("2025-06-01", files.CompatibilityDate);
        Assert.Equal("export default {}", Encoding.UTF8.GetString(files.Module));
        Assert.Equal(["assets/app.js", "index.html"], files.WebFiles.Select(f => f.Path).ToArray());
        Assert.Equal(12, files.WebVersion.Length);

        var again = await bundle.LoadAsync(null, CancellationToken.None);
        Assert.Equal(files.WebVersion, again.WebVersion);
        File.WriteAllText(Path.Combine(dir, "web", "index.html"), "<html>changed</html>");
        Assert.NotEqual(files.WebVersion, (await bundle.LoadAsync(null, CancellationToken.None)).WebVersion);
    }

    [Fact]
    public async Task DownloadsReleasesAndCachesThem()
    {
        var handler = GithubStub();
        var bundle = Bundle(handler);
        var messages = new List<string>();

        var files = await bundle.LoadAsync(new Progress<string>(messages.Add), CancellationToken.None);

        Assert.Equal("0.6.0", files.Version);
        Assert.Equal("v1.2.3", files.WebVersion);
        Assert.Equal(["assets/app.js", "index.html"], files.WebFiles.Select(f => f.Path).Order().ToArray());
        Assert.True(File.Exists(Path.Combine(_root, "cache", "DoushaMediaBackend", "v0.6.0.zip")));
        Assert.True(File.Exists(Path.Combine(_root, "cache", "DoushaMediaWeb", "v1.2.3.zip")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "cache"), "*.part", SearchOption.AllDirectories));

        var downloads = handler.Requests.Count(u => u.AbsoluteUri.StartsWith("https://example.test/"));
        Assert.Equal(2, downloads);
        await bundle.LoadAsync(null, CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count(u => u.AbsoluteUri.StartsWith("https://example.test/")));
    }

    [Fact]
    public async Task SchemaMismatchIsRejected()
    {
        var bundle = Bundle(GithubStub(SyncSchema.Version + 1));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bundle.LoadAsync(null, CancellationToken.None));
        Assert.Contains("不一致", ex.Message);
    }

    [Fact]
    public async Task MissingAssetIsReported()
    {
        var handler = new StubHandler(_ => (HttpStatusCode.OK, Json("""{"tag_name":"v1","assets":[]}""")));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Bundle(handler).LoadAsync(null, CancellationToken.None));
        Assert.Contains("dousha-backend-worker.zip", ex.Message);
    }

    [Fact]
    public async Task RepoWithoutReleasesIsNamed()
    {
        var bundle = Bundle(new StubHandler(_ => (HttpStatusCode.NotFound, [])), new CloudflareSettings());
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => bundle.LoadAsync(null, CancellationToken.None));
        Assert.Equal("suujonH/DoushaMediaBackend 还没有发布版本，无法下载", e.Message);
    }

    [Fact]
    public async Task An_update_is_offered_only_when_something_is_newer()
    {
        static WorkerDeployment Deployed(string backend, string web) => new() { BackendVersion = backend, WebVersion = web };
        var bundle = Bundle(GithubStub());
        // As recorded after an update: the manifest's version has no v, the web's is its tag.
        Assert.Null(await bundle.UpdateForAsync(Deployed("0.6.0", "v1.2.3"), CancellationToken.None));
        Assert.Equal("v0.6.0", await bundle.UpdateForAsync(Deployed("0.5.0", "v1.2.3"), CancellationToken.None));
        Assert.Equal("网页 v1.2.3", await bundle.UpdateForAsync(Deployed("0.6.0", "v1.2.2"), CancellationToken.None));

        var local = Bundle(GithubStub(), new CloudflareSettings { BundleDirectory = _root });
        Assert.Null(await local.UpdateForAsync(Deployed("0.5.0", "x"), CancellationToken.None));
        var failing = new StubHandler(_ => (HttpStatusCode.InternalServerError, []));
        Assert.Null(await Bundle(failing).UpdateForAsync(Deployed("0.5.0", "x"), CancellationToken.None));
    }
}
