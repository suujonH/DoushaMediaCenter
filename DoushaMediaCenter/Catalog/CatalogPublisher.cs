using System.Net.Http.Headers;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Catalog;

/// <summary>发布: builds catalog.db from finished jobs and uploads it to the backend (POST /dousha/v1/catalog).</summary>
public sealed class CatalogPublisher(ResourceDatabase database, JsonSettings<PipelineSettings> settings)
{
    public static string CatalogPath => Path.Combine(AppContext.BaseDirectory, "catalog.db");

    /// <summary>The libraries of resource.db with image bytes read from the image cache.</summary>
    public CatalogLibraries LoadLibraries()
    {
        var store = new LibraryStore(database);
        var images = new MediaLibrary.ImageImporter(database, Http);
        return new CatalogLibraries(store.ListLibraries(), store.ListAllItems(), store.ListFiles(), store.ListImages(), images.Read);
    }

    private static readonly HttpClient Http = new();

    /// <summary>The transcoded videos to publish. One in no library was deleted from it and stays out.</summary>
    internal List<CatalogEntry> LoadEntries(CatalogLibraries libraries)
    {
        var media = new MediaInfoStore(database);
        var edits = new MediaEditStore(database);
        var used = libraries.Files.Select(f => f.Sha256).ToHashSet();
        return CatalogWriter.EntriesFrom(new TranscodeStore(database).ListOutputs(), media.LoadChapters, m => Log.Warning("Publish", m))
            .Where(e => used.Contains(e.Sha256))
            .Select(e => CatalogWriter.ApplyEdits(e, edits.Load(e.Sha256), media.FileTags(e.Sha256))).ToList();
    }

    /// <summary>Returns a short result for the user; throws with a readable message on failure.</summary>
    public async Task<string> PublishAsync(CancellationToken cancellationToken = default)
    {
        var publish = settings.Value.Publish;
        var version = publish.CatalogVersion + 1;
        var entries = await Task.Run(() =>
        {
            var libraries = LoadLibraries();
            var list = LoadEntries(libraries);
            CatalogWriter.Write(CatalogPath, list, version, DateTimeOffset.UtcNow, publish.MediaBaseUrl, libraries);
            return list;
        }, cancellationToken);
        Log.Info("Publish", $"Wrote catalog version {version} with {entries.Count} video(s) to {CatalogPath}");

        if (string.IsNullOrWhiteSpace(publish.BackendUrl))
            return $"已生成 catalog.db（{entries.Count} 个视频），未设置 Backend 地址，未上传";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        await using var file = File.OpenRead(CatalogPath);
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.sqlite3");
        using var request = new HttpRequestMessage(HttpMethod.Post, publish.BackendUrl.TrimEnd('/') + "/dousha/v1/catalog") { Content = content };
        if (!string.IsNullOrEmpty(publish.Token))
            request.Headers.Add("X-Emby-Token", publish.Token);
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            throw new InvalidOperationException($"Backend 返回 {(int)response.StatusCode}{(body.Length > 0 ? "：" + body[..Math.Min(body.Length, 300)] : "")}");
        }
        publish.CatalogVersion = version;
        settings.Save();
        Log.Info("Publish", $"Published catalog version {version}");
        return $"已发布版本 {version}（{entries.Count} 个视频）";
    }
}
