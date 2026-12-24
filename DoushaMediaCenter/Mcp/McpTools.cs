using System.ComponentModel;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DoushaMediaCenter.Mcp;

/// <summary>
/// The MCP tools: only what setting a transcode needs. Each works through the app's own services and stores, so the UI
/// reflects every change; results are JSON text. File and media names are never returned, only hashes.
/// </summary>
[McpServerToolType]
public sealed class McpTools(McpBackend backend)
{
    private const string FileSummary =
        "SELECT f.Sha256, f.Size, f.LastModified, f.Mime, f.Imported, m.Duration, m.Width, m.Height, m.Codec, " +
        "(SELECT j.State FROM TranscodeJob j WHERE j.Sha256 = f.Sha256 ORDER BY j.CreatedAt DESC LIMIT 1) AS JobState, " +
        "EXISTS (SELECT 1 FROM TranscodeOutput o WHERE o.Sha256 = f.Sha256) AS HasOutput " +
        "FROM File f LEFT JOIN MediaInfo m ON m.Sha256 = f.Sha256";

    // Files

    [McpServerTool(Name = "list_files", ReadOnly = true)]
    [Description("列出已登记的文件（最新在前）。List recorded files by sha256, newest first, with a short media summary; names are never given.")]
    public string ListFiles(
        [Description("最多返回条数 / max rows (1-500)")] int limit = 50,
        [Description("跳过条数 / rows to skip")] int offset = 0,
        [Description("按 sha256 前缀筛选 / filter by sha256 prefix")] string? query = null,
        [Description("按 MIME 前缀筛选，如 video/ / filter by MIME prefix")] string? mime = null,
        [Description("只列用户添加的文件 / only files the user added")] bool importedOnly = false)
    {
        const string where = " WHERE ($imported = 0 OR f.Imported = 1) AND ($mime IS NULL OR f.Mime LIKE $mime || '%') " +
                             "AND ($q IS NULL OR f.Sha256 LIKE $q || '%')";
        (string, object?)[] values =
            [("$imported", importedOnly ? 1 : 0), ("$mime", Blank(mime)), ("$q", Blank(query))];
        var total = McpJson.Scalar(backend.Database, "SELECT count(*) FROM File f" + where, values);
        var rows = McpJson.Rows(backend.Database, FileSummary + where + " ORDER BY f.LastModified DESC LIMIT $limit OFFSET $offset",
            [.. values, ("$limit", Math.Clamp(limit, 1, 500)), ("$offset", Math.Max(0, offset))]);
        return McpJson.Serialize(new { total, files = rows });
    }

    // Transcoding

    [McpServerTool(Name = "list_presets", ReadOnly = true)]
    [Description("转码预设列表。List transcode presets (and the default).")]
    public string ListPresets()
    {
        var pipeline = backend.Pipeline;
        return McpJson.Serialize(new
        {
            defaultPreset = pipeline.FindPreset(null).Name,
            presets = pipeline.Presets,
        });
    }

    [McpServerTool(Name = "plan_transcode", ReadOnly = true)]
    [Description("按预设推算转码计划（无副作用）。Infer the transcode plan of a file for a preset, without side effects.")]
    public string PlanTranscode(
        [Description("文件 sha256（可用唯一前缀）/ file sha256 or a unique prefix")] string sha256,
        [Description("预设名，省略则用默认预设 / preset name; default preset if omitted")] string? preset = null)
    {
        var sha = ResolveSha(sha256);
        var chosen = FindPreset(preset);
        string plan;
        try
        {
            plan = backend.Transcode.CreatePlan(sha, chosen);
        }
        catch (InvalidOperationException e)
        {
            throw Fail($"无法推算计划 / cannot plan: {e.Message}");
        }
        return McpJson.Serialize(new { sha256 = sha, preset = chosen.Name, plan = McpJson.ParseOrText(plan) });
    }

    [McpServerTool(Name = "queue_transcode")]
    [Description("把已登记的视频加入转码列表。Add recorded videos to the transcode list. confirm=开始 now (archived, encoded on the GPU and uploaded; or queued for workers when 只用 GPU 转码 is off); not confirmed unless asked. Nothing is archived or uploaded before that.")]
    public async Task<string> QueueTranscode(
        [Description("文件 sha256 列表 / file hashes")] string[] sha256,
        [Description("预设名，省略则用默认预设 / preset name; default preset if omitted")] string? preset = null,
        [Description("是否立即开始；省略则不开始 / confirm now; not confirmed if omitted")] bool? confirm = null)
    {
        if (sha256 is not { Length: > 0 })
            throw Fail("sha256 为空 / sha256 is empty");
        var chosen = FindPreset(preset);
        if (backend.Transcode.AddBlockedReason is { } blocked)
            throw Fail(blocked);
        var confirmNow = confirm ?? false;
        var results = new List<object>();
        foreach (var raw in sha256)
        {
            try
            {
                var sha = ResolveSha(raw);
                var existing = backend.Jobs.FindActive(sha);
                // Reuse the path of an earlier job when the file is still there, so 确认编码 can read it locally.
                var path = backend.Jobs.List().Where(j => j.Sha256 == sha && j.SourcePath != null)
                    .Select(j => j.SourcePath!).FirstOrDefault(File.Exists) ?? Library.LocalPaths.Find(sha);
                var id = await Task.Run(() => backend.Transcode.AddRecorded(sha, path, chosen, confirmNow));
                var job = backend.Jobs.Get(id);
                results.Add(new { sha256 = sha, jobId = id, alreadyQueued = existing != null, state = job?.State });
            }
            catch (Exception e) when (e is McpException or InvalidOperationException or SqliteException)
            {
                results.Add(new { sha256 = raw, error = e.Message });
            }
        }
        Log.Info("MCP", $"queue_transcode: {sha256.Length} file(s) with preset {chosen.Name}");
        return McpJson.Serialize(new { preset = chosen.Name, confirm = confirmNow, results });
    }

    // Helpers

    private static McpException Fail(string message) => new(message);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A full hash, or the only recorded file starting with this prefix (6+ hex characters).</summary>
    private string ResolveSha(string? sha256)
    {
        var prefix = (sha256 ?? "").Trim().ToLowerInvariant();
        if (prefix.Length < 6 || prefix.Length > 64 || !prefix.All(Uri.IsHexDigit))
            throw Fail($"不是有效的 sha256 / not a sha256 (6-64 hex chars): {sha256}");
        var matches = McpJson.Rows(backend.Database, "SELECT Sha256 FROM File WHERE Sha256 LIKE $p || '%' LIMIT 2", ("$p", prefix));
        return matches.Count switch
        {
            0 => throw Fail($"找不到文件 / file not found: {sha256}"),
            1 => (string)matches[0]["sha256"]!,
            _ => throw Fail($"前缀对应多个文件 / prefix matches several files: {sha256}"),
        };
    }

    private TranscodePreset FindPreset(string? name)
    {
        if (Blank(name) is not { } wanted)
            return backend.Pipeline.FindPreset(null);
        return backend.Pipeline.Presets.FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase))
               ?? throw Fail($"找不到预设 / unknown preset: {wanted}（可用 / available: {string.Join("、", backend.Pipeline.Presets.Select(p => p.Name))}）");
    }
}
