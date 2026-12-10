using System.ComponentModel;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DoushaMediaCenter.Mcp;

/// <summary>Media library tools: browse libraries, search metadata sites and add recorded files as library items.</summary>
[McpServerToolType]
public sealed class McpLibraryTools(McpBackend backend)
{
    private LibraryService Libraries => backend.Libraries ?? throw new McpException("媒体库不可用 / library service unavailable");

    [McpServerTool(Name = "list_libraries", ReadOnly = true)]
    [Description("媒体库列表与条目数。Media libraries with item counts.")]
    public string ListLibraries()
    {
        var items = Libraries.Store.ListAllItems();
        return McpJson.Serialize(Libraries.Store.ListLibraries().Select(l => new
        {
            l.Id, l.Name, category = l.Category.ToString(), l.SortOrder,
            itemCount = items.Count(i => i.LibraryId == l.Id),
        }));
    }

    [McpServerTool(Name = "list_library_items", ReadOnly = true)]
    [Description("媒体库的条目树（合集/分组/视频…），含源文件与是否已转码。Item tree of a library with source file and transcode state.")]
    public string ListLibraryItems([Description("库 id / library id")] string libraryId)
    {
        var store = Libraries.Store;
        if (store.GetLibrary(libraryId) == null)
            throw new McpException($"找不到库 / library not found: {libraryId}");
        var items = store.ListItems(libraryId);
        var sources = store.ListFiles().Where(f => f.Role == "Source").ToDictionary(f => f.ItemId, f => f.Sha256);
        var done = backend.Jobs.ListOutputs().Select(o => o.Sha256).ToHashSet();
        object Node(ItemRecord item)
        {
            sources.TryGetValue(item.Id, out var sha);
            return new
            {
                item.Id, kind = item.Kind.ToString(), item.Name, item.Year, item.SortOrder, item.ProviderIds,
                sha256 = sha, transcoded = sha != null && done.Contains(sha),
                children = items.Where(c => c.ParentId == item.Id).OrderBy(c => c.SortOrder).Select(Node).ToList(),
            };
        }
        return McpJson.Serialize(items.Where(i => i.ParentId == null).OrderBy(i => i.SortOrder).Select(Node));
    }

    [McpServerTool(Name = "search_metadata", ReadOnly = true)]
    [Description("在刮削站点搜索。Search a metadata site. provider: TmdbMovie, TmdbSeries or MetaTube:<name> (see list_libraries / settings).")]
    public async Task<string> SearchMetadata(
        [Description("站点 / provider key, e.g. TmdbMovie")] string provider,
        [Description("关键词 / query")] string query,
        [Description("年份 / year")] int? year = null,
        CancellationToken cancellationToken = default)
    {
        var source = Libraries.FindProvider(provider) ?? throw new McpException($"未知站点 / unknown provider: {provider}");
        try
        {
            return McpJson.Serialize(await source.SearchAsync(query, year, cancellationToken));
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            throw new McpException($"搜索失败 / search failed: {e.Message}");
        }
    }

    [McpServerTool(Name = "add_to_library")]
    [Description("把已登记的文件加入媒体库。Add recorded files to a library as one work: with provider+id the metadata and images are scraped; " +
                 "otherwise title (default: file name) is used. One file = one item, several = a collection. A missing library is created (电影).")]
    public async Task<string> AddToLibrary(
        [Description("文件 sha256 列表 / file hashes")] string[] sha256,
        [Description("库 id；为空时用第一个视频库或新建「电影」/ library id; default: first video library")] string? libraryId = null,
        [Description("刮削站点 / provider key")] string? provider = null,
        [Description("站点内 id 或网址 / provider id or URL")] string? id = null,
        [Description("标题（不刮削时）/ title when not scraping")] string? title = null,
        [Description("年份 / year")] int? year = null,
        CancellationToken cancellationToken = default)
    {
        var libraries = Libraries;
        if (sha256.Length == 0)
            throw new McpException("没有文件 / no files");
        var files = sha256.Select(s => ToMediaFile(s.Trim().ToLowerInvariant())).ToList();

        ScrapedMetadata metadata;
        if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(id))
        {
            var source = libraries.FindProvider(provider) ?? throw new McpException($"未知站点 / unknown provider: {provider}");
            try
            {
                metadata = await source.GetByIdAsync(id, cancellationToken);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                throw new McpException($"刮削失败 / scrape failed: {e.Message}");
            }
        }
        else
        {
            var name = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(files[0].Name) : title.Trim();
            metadata = new ScrapedMetadata("", name, Year: year);
        }

        var library = string.IsNullOrWhiteSpace(libraryId)
            ? libraries.Store.ListLibraries().FirstOrDefault(l => l.Category == LibraryCategory.Video) ?? libraries.Store.CreateLibrary("电影", LibraryCategory.Video)
            : libraries.Store.GetLibrary(libraryId) ?? throw new McpException($"找不到库 / library not found: {libraryId}");
        var result = await libraries.AddWorkAsync(library.Id, null, metadata, files, cancellationToken: cancellationToken);
        return McpJson.Serialize(new
        {
            libraryId = library.Id, library = library.Name, itemId = result.Root.Id, result.Root.Name,
            created = result.Created.Count, result.Warnings,
        });
    }

    [McpServerTool(Name = "delete_library_item", Destructive = true)]
    [Description("删除媒体库条目（含子项，不删文件）；需 confirm=true。Delete a library item and its children (files stay); requires confirm=true.")]
    public string DeleteLibraryItem([Description("条目 id / item id")] string itemId, [Description("确认删除 / confirm")] bool confirm = false)
    {
        var item = Libraries.Store.GetItem(itemId) ?? throw new McpException($"找不到条目 / item not found: {itemId}");
        if (!confirm)
            throw new McpException($"将删除「{item.Name}」及其子项；确认请传 confirm=true / pass confirm=true to delete");
        Libraries.Store.DeleteItem(itemId);
        return McpJson.Serialize(new { deleted = itemId, item.Name });
    }

    /// <summary>A recorded file with its best known name (transcode job file name, else the hash).</summary>
    private MediaFile ToMediaFile(string sha)
    {
        var row = McpJson.Rows(backend.Database,
            "SELECT f.Sha256, f.Mime, (SELECT j.FileName FROM TranscodeJob j WHERE j.Sha256 = f.Sha256 ORDER BY j.CreatedAt DESC LIMIT 1) AS FileName " +
            "FROM File f WHERE f.Sha256 LIKE $p || '%' LIMIT 2", ("$p", sha));
        if (row.Count != 1)
            throw new McpException(row.Count == 0 ? $"找不到文件 / file not found: {sha}" : $"前缀对应多个文件 / ambiguous prefix: {sha}");
        var full = (string)row[0]["sha256"]!;
        var fileName = row[0]["fileName"]?.GetValue<string>()
                       ?? (Library.LocalPaths.Find(full) is { } path ? Path.GetFileName(path) : full);
        return new MediaFile(full, fileName, (string)row[0]["mime"]!);
    }
}
