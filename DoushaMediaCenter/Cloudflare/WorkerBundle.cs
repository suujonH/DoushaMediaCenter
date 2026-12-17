using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Cloudflare;

public sealed record WorkerBundleFiles(string Version, int SyncSchemaVersion, string CompatibilityDate, byte[] Module,
    string WebVersion, IReadOnlyList<(string Path, byte[] Data)> WebFiles);

/// <summary>Finds the Worker backend and web bundles: a local folder when configured, otherwise the latest GitHub Release of each repo (cached on disk).</summary>
public sealed class WorkerBundle(HttpClient http, Func<CloudflareSettings> settings, string cacheRoot)
{
    private const string BackendAsset = "dousha-backend-worker.zip";
    private const string WebAsset = "dousha-web.zip";

    public async Task<WorkerBundleFiles> LoadAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var current = settings();
        WorkerBundleFiles files;
        if (!string.IsNullOrWhiteSpace(current.BundleDirectory))
        {
            progress?.Report("读取本地包…");
            files = await Task.Run(() => LoadDirectory(current.BundleDirectory), ct);
        }
        else
        {
            progress?.Report("下载 Worker 包…");
            var backendZip = await DownloadAsync(current.BackendRepo, BackendAsset, ct);
            progress?.Report("下载网页包…");
            var webZip = await DownloadAsync(current.WebRepo, WebAsset, ct);
            files = await Task.Run(() => LoadZips(backendZip.Path, webZip.Path, webZip.Tag), ct);
        }

        if (files.SyncSchemaVersion != SyncSchema.Version)
            throw new InvalidOperationException(
                $"Worker 包的数据结构版本（{files.SyncSchemaVersion}）与本机（{SyncSchema.Version}）不一致");
        return files;
    }

    /// <summary>
    /// What an update would bring to the deployed Worker ("v0.6.1", or "网页 v0.3.2" when only the web is newer); null when it
    /// has the latest of both, when they come from a local folder, or when GitHub cannot be asked.
    /// </summary>
    public async Task<string?> UpdateForAsync(WorkerDeployment worker, CancellationToken ct)
    {
        var current = settings();
        if (!string.IsNullOrWhiteSpace(current.BundleDirectory))
            return null;
        if (await LatestVersionAsync(current.BackendRepo, ct) is { } backend && !Same(backend, worker.BackendVersion))
            return backend;
        return await LatestVersionAsync(current.WebRepo, ct) is { } web && !Same(web, worker.WebVersion) ? "网页 " + web : null;
    }

    /// <summary>The tag is "v0.6.1", the backend's manifest says "0.6.1".</summary>
    private static bool Same(string tag, string? deployed) => tag.TrimStart('v') == deployed?.TrimStart('v');

    /// <summary>Latest tag of a repo; any failure yields null.</summary>
    private async Task<string?> LatestVersionAsync(string repo, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = await GetReleaseAsync(repo, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        using (doc)
            return TagOf(doc);
    }

    private static string? TagOf(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;

    private async Task<JsonDocument> GetReleaseAsync(string repo, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DoushaMediaCenter", "1"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct);
        // GitHub answers 404 both for a repo without releases and for one that is missing or private.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException($"{repo} 还没有发布版本，无法下载");
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private async Task<(string Path, string Tag)> DownloadAsync(string repo, string assetName, CancellationToken ct)
    {
        using var release = await GetReleaseAsync(repo, ct);
        var root = release.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
        string? url = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var asset in assets.EnumerateArray())
                if (asset.TryGetProperty("name", out var name) && name.GetString() == assetName
                    && asset.TryGetProperty("browser_download_url", out var link))
                {
                    url = link.GetString();
                    break;
                }

        if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(url))
            throw new InvalidOperationException($"找不到发布包 {assetName}（{repo}）");

        var folder = Path.Combine(cacheRoot, repo[(repo.LastIndexOf('/') + 1)..]);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, SafeName(tag) + ".zip");
        if (File.Exists(target)) return (target, tag);

        var part = target + ".part";
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var output = File.Create(part);
            await source.CopyToAsync(output, ct);
        }

        File.Move(part, target, overwrite: true);
        return (target, tag);
    }

    private static string SafeName(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        return value;
    }

    private static WorkerBundleFiles LoadDirectory(string directory)
    {
        var module = File.ReadAllBytes(Path.Combine(directory, "worker", "worker.js"));
        var manifest = ParseManifest(File.ReadAllBytes(Path.Combine(directory, "worker", "manifest.json")));
        var webRoot = Path.Combine(directory, "web");
        var web = new List<(string Path, byte[] Data)>();
        if (Directory.Exists(webRoot))
            foreach (var file in Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories))
                web.Add((Path.GetRelativePath(webRoot, file).Replace('\\', '/'), File.ReadAllBytes(file)));
        web.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, data) in web)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(path));
            hash.AppendData(SHA256.HashData(data));
        }

        var webVersion = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()[..12];
        return new WorkerBundleFiles(manifest.Version, manifest.SyncSchemaVersion, manifest.CompatibilityDate, module, webVersion, web);
    }

    private static WorkerBundleFiles LoadZips(string backendZip, string webZip, string webTag)
    {
        byte[]? module = null, manifestBytes = null;
        using (var archive = ZipFile.OpenRead(backendZip))
        {
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName == "worker.js") module = ReadEntry(entry);
                else if (entry.FullName == "manifest.json") manifestBytes = ReadEntry(entry);
            }
        }

        if (module == null || manifestBytes == null)
            throw new InvalidOperationException("Worker 包缺少 worker.js 或 manifest.json");
        var manifest = ParseManifest(manifestBytes);

        var web = new List<(string Path, byte[] Data)>();
        using (var archive = ZipFile.OpenRead(webZip))
        {
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.Name.Length == 0) continue;
                web.Add((entry.FullName.Replace('\\', '/'), ReadEntry(entry)));
            }
        }

        return new WorkerBundleFiles(manifest.Version, manifest.SyncSchemaVersion, manifest.CompatibilityDate, module, webTag, web);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static (string Version, int SyncSchemaVersion, string CompatibilityDate) ParseManifest(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        return (root.GetProperty("version").GetString() ?? "",
            root.GetProperty("syncSchemaVersion").GetInt32(),
            root.GetProperty("compatibilityDate").GetString() ?? "");
    }
}
