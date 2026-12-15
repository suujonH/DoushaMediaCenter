using System.ComponentModel;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DoushaMediaCenter.Mcp;

/// <summary>
/// The MCP tools. Each works through the app's own services and stores, so the UI reflects every change; results
/// are JSON text. Destructive tools refuse to run without confirm=true.
/// </summary>
[McpServerToolType]
public sealed class McpTools(McpBackend backend)
{
    /// <summary>A worker counts as online when it made a request this recently (as in the Worker panel).</summary>
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(45);

    private const string FileSummary =
        "SELECT f.Sha256, f.Size, f.LastModified, f.Mime, f.Imported, m.Duration, m.Width, m.Height, m.Codec, " +
        "(SELECT j.FileName FROM TranscodeJob j WHERE j.Sha256 = f.Sha256 ORDER BY j.CreatedAt DESC LIMIT 1) AS FileName, " +
        "(SELECT j.State FROM TranscodeJob j WHERE j.Sha256 = f.Sha256 ORDER BY j.CreatedAt DESC LIMIT 1) AS JobState, " +
        "EXISTS (SELECT 1 FROM TranscodeOutput o WHERE o.Sha256 = f.Sha256) AS HasOutput " +
        "FROM File f LEFT JOIN MediaInfo m ON m.Sha256 = f.Sha256";

    // Files

    [McpServerTool(Name = "list_files", ReadOnly = true)]
    [Description("列出已登记的文件（最新在前）。List recorded files, newest first, with a short media summary.")]
    public string ListFiles(
        [Description("最多返回条数 / max rows (1-500)")] int limit = 50,
        [Description("跳过条数 / rows to skip")] int offset = 0,
        [Description("按 sha256 前缀或文件名筛选 / filter by sha256 prefix or file name")] string? query = null,
        [Description("按 MIME 前缀筛选，如 video/ / filter by MIME prefix")] string? mime = null,
        [Description("只列用户添加的文件 / only files the user added")] bool importedOnly = false)
    {
        const string where = " WHERE ($imported = 0 OR f.Imported = 1) AND ($mime IS NULL OR f.Mime LIKE $mime || '%') " +
                             "AND ($q IS NULL OR f.Sha256 LIKE $q || '%' OR EXISTS (SELECT 1 FROM TranscodeJob j " +
                             "WHERE j.Sha256 = f.Sha256 AND j.FileName LIKE '%' || $q || '%'))";
        (string, object?)[] values =
            [("$imported", importedOnly ? 1 : 0), ("$mime", Blank(mime)), ("$q", Blank(query))];
        var total = McpJson.Scalar(backend.Database, "SELECT count(*) FROM File f" + where, values);
        var rows = McpJson.Rows(backend.Database, FileSummary + where + " ORDER BY f.LastModified DESC LIMIT $limit OFFSET $offset",
            [.. values, ("$limit", Math.Clamp(limit, 1, 500)), ("$offset", Math.Max(0, offset))]);
        return McpJson.Serialize(new { total, files = rows });
    }

    [McpServerTool(Name = "get_file", ReadOnly = true)]
    [Description("文件详情：媒体/音轨/字幕/图片/章节、派生关系、转码任务与产物。File details: media, audio, subtitles, image, chapters, derivations, jobs, output.")]
    public string GetFile([Description("文件 sha256（可用唯一前缀）/ file sha256 or a unique prefix")] string sha256)
    {
        var sha = ResolveSha(sha256);
        var db = backend.Database;
        (string, object?) p = ("$sha", sha);
        var output = McpJson.FirstRow(db, "SELECT JobId, Manifest, CompletedAt FROM TranscodeOutput WHERE Sha256 = $sha", p);
        return McpJson.Serialize(new
        {
            file = McpJson.FirstRow(db, FileSummary + " WHERE f.Sha256 = $sha", p),
            mediaInfo = McpJson.FirstRow(db, "SELECT * FROM MediaInfo WHERE Sha256 = $sha", p),
            audio = McpJson.Rows(db, "SELECT * FROM AudioInfo WHERE Sha256 = $sha ORDER BY TrackIndex", p),
            subtitles = McpJson.Rows(db, "SELECT * FROM SubtitleInfo WHERE Sha256 = $sha ORDER BY TrackIndex", p),
            image = McpJson.FirstRow(db, "SELECT * FROM ImageInfo WHERE Sha256 = $sha", p),
            chapters = McpJson.Rows(db, "SELECT * FROM Chapter WHERE Sha256 = $sha ORDER BY ChapterIndex", p),
            parents = McpJson.Rows(db, "SELECT d.Parent AS Sha256, d.Kind, f.Mime FROM FileDerivation d JOIN File f ON f.Sha256 = d.Parent WHERE d.Child = $sha", p),
            children = McpJson.Rows(db, "SELECT d.Child AS Sha256, d.Kind, f.Mime FROM FileDerivation d JOIN File f ON f.Sha256 = d.Child WHERE d.Parent = $sha", p),
            jobs = backend.Jobs.List().Where(j => j.Sha256 == sha).Select(JobSummary).ToList(),
            output,
        });
    }

    [McpServerTool(Name = "find_orphans", ReadOnly = true)]
    [Description("列出无父文件、也非用户添加的派生文件（待清理）。List orphan files: derived files whose parents are gone.")]
    public string FindOrphans([Description("最多返回条数 / max rows")] int limit = 200)
    {
        var rows = McpJson.Rows(backend.Database, "SELECT * FROM OrphanFile LIMIT $limit", ("$limit", Math.Clamp(limit, 1, 5000)));
        return McpJson.Serialize(new { count = rows.Count, orphans = rows });
    }

    [McpServerTool(Name = "add_files", Destructive = false)]
    [Description("添加本机文件：排队“获取元数据”任务（哈希、探测、码率分析）。Add local files: queues metadata tasks; returns task ids.")]
    public async Task<string> AddFiles([Description("本机文件的绝对路径 / absolute local file paths")] string[] paths)
    {
        var files = backend.Files ?? throw Fail("此实例不能添加文件 / adding files is not available here");
        var tasks = backend.Tasks ?? throw Fail("任务中心不可用 / task center not available");
        if (paths is not { Length: > 0 })
            throw Fail("paths 为空 / paths is empty");

        var results = new List<object>();
        var accepted = new List<string>();
        foreach (var raw in paths)
        {
            string path;
            try
            {
                path = Path.GetFullPath(raw);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                results.Add(new { path = raw, status = "invalid", error = e.Message });
                continue;
            }
            if (!File.Exists(path))
                results.Add(new { path, status = "missing", error = Directory.Exists(path) ? "是文件夹，请列出其中的文件 / is a folder" : "文件不存在 / not found" });
            else
                accepted.Add(path);
        }

        await files.RegisterAllAsync(accepted);
        // Enqueue posts the new task to the UI list; this lookup is posted after it.
        var groups = await backend.UiAsync(() => tasks.Tasks.OfType<MetadataGroup>()
            .Select(g => (g.Id, g.FilePath, g.IsActive, g.Sha256)).ToList());
        var store = new FileStore(backend.Database);
        foreach (var path in accepted)
        {
            var match = groups.Where(g => string.Equals(g.FilePath, path, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.IsActive).FirstOrDefault();
            if (match.FilePath != null && match.IsActive)
            {
                results.Add(new { path, status = "queued", taskId = match.Id.ToString(), sha256 = match.Sha256 });
                continue;
            }
            var info = new FileInfo(path);
            var sha = store.FindHash(info.Length, new DateTimeOffset(info.LastWriteTimeUtc));
            results.Add(new { path, status = sha != null ? "recorded" : "unknown", taskId = match.FilePath != null ? match.Id.ToString() : null, sha256 = sha });
        }
        Log.Info("MCP", $"add_files: {accepted.Count} file(s)");
        return McpJson.Serialize(new { results });
    }

    // Tasks

    [McpServerTool(Name = "list_tasks", ReadOnly = true)]
    [Description("任务中心的顶层任务（本次运行，最新在前）。Top-level tasks of the task center (this session), newest first.")]
    public async Task<string> ListTasks(
        [Description("只列未结束的任务 / only queued or running tasks")] bool activeOnly = false,
        [Description("最多返回条数 / max rows")] int limit = 100)
    {
        var tasks = backend.Tasks ?? throw Fail("任务中心不可用 / task center not available");
        var list = await backend.UiAsync(() => tasks.Tasks.Where(t => !activeOnly || t.IsActive).Take(Math.Clamp(limit, 1, 1000))
            .Select(t => DescribeTask(t, false)).ToList());
        return McpJson.Serialize(new { count = list.Count, tasks = list });
    }

    [McpServerTool(Name = "get_task", ReadOnly = true)]
    [Description("任务详情（含子任务）。One task with its children.")]
    public async Task<string> GetTask([Description("任务 id / task id")] string id)
    {
        var tasks = backend.Tasks ?? throw Fail("任务中心不可用 / task center not available");
        if (!Guid.TryParse(id, out var guid))
            throw Fail("id 不是有效的任务 id / not a task id");
        var task = await backend.UiAsync(() =>
        {
            var found = Flatten(tasks.Tasks).FirstOrDefault(t => t.Id == guid);
            return found == null ? null : DescribeTask(found, true);
        });
        return McpJson.Serialize(task ?? throw Fail("找不到任务 / task not found"));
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
                results.Add(new { sha256 = sha, jobId = id, alreadyQueued = existing != null, state = job?.State, error = job?.Error });
            }
            catch (Exception e) when (e is McpException or InvalidOperationException or SqliteException)
            {
                results.Add(new { sha256 = raw, error = e.Message });
            }
        }
        Log.Info("MCP", $"queue_transcode: {sha256.Length} file(s) with preset {chosen.Name}");
        return McpJson.Serialize(new { preset = chosen.Name, confirm = confirmNow, results });
    }

    [McpServerTool(Name = "list_jobs", ReadOnly = true)]
    [Description("转码任务列表（最新在前）。List transcode jobs, newest first.")]
    public string ListJobs(
        [Description("按状态筛选 / filter by state: Pending (not confirmed or paused), Archiving (confirmed, being encoded and uploaded or waiting for the bucket), Queued, Running, Completed, Failed, Canceled")] string? state = null,
        [Description("最多返回条数 / max rows")] int limit = 100)
    {
        JobState? wanted = null;
        if (Blank(state) is { } s)
            wanted = Enum.TryParse<JobState>(s, true, out var parsed) ? parsed : throw Fail($"未知状态 / unknown state: {s}");
        var jobs = backend.Jobs.List().Where(j => wanted == null || j.State == wanted).ToList();
        return McpJson.Serialize(new { total = jobs.Count, jobs = jobs.Take(Math.Clamp(limit, 1, 1000)).Select(JobSummary) });
    }

    [McpServerTool(Name = "get_job", ReadOnly = true)]
    [Description("转码任务详情，含计划与错误日志。One transcode job with its plan and error log.")]
    public string GetJob([Description("任务 id（可用唯一前缀）/ job id or a unique prefix")] string id)
    {
        var job = ResolveJob(id);
        var summary = JsonSerializerNode(JobSummary(job));
        summary["sourcePath"] = job.SourcePath;
        summary["claimedAt"] = job.ClaimedAt;
        summary["lastReportAt"] = job.LastReportAt;
        summary["plan"] = McpJson.ParseOrText(job.Plan);
        summary["errorLog"] = job.ErrorLog;
        return summary.ToJsonString(McpJson.Options);
    }

    [McpServerTool(Name = "retry_job")]
    [Description("重试失败/已取消的任务（重试失败的那个阶段），或开始待处理的任务。Retry a failed job (its failed stage) or a canceled one, or confirm a pending one.")]
    public string RetryJob([Description("任务 id / job id")] string id)
    {
        var job = ResolveJob(id);
        if (job.State is not (JobState.Pending or JobState.Failed or JobState.Canceled))
            throw Fail($"任务状态为 {job.State}，不能重试 / cannot retry a job in state {job.State}");
        backend.Transcode.Retry(job.Id);
        Log.Info("MCP", $"retry_job: {job.FileName}");
        return McpJson.Serialize(JobSummary(backend.Jobs.Get(job.Id) ?? job));
    }

    [McpServerTool(Name = "cancel_job", Destructive = true)]
    [Description("取消未结束的转码任务（需 confirm=true）。Cancel an unfinished job; requires confirm=true.")]
    public string CancelJob(
        [Description("任务 id / job id")] string id,
        [Description("必须为 true 才会执行 / must be true to proceed")] bool confirm = false)
    {
        var job = ResolveJob(id);
        RequireConfirm(confirm, $"取消任务 {job.FileName}");
        if (job.IsFinished)
            throw Fail($"任务已结束（{job.State}）/ job already finished");
        backend.Transcode.Cancel(job.Id);
        Log.Info("MCP", $"cancel_job: {job.FileName}");
        return McpJson.Serialize(JobSummary(backend.Jobs.Get(job.Id) ?? job));
    }

    [McpServerTool(Name = "list_workers", ReadOnly = true)]
    [Description("已加入的转码节点（在线状态、槽位、正在运行的任务）。Registered workers: online, slots, running jobs.")]
    public string ListWorkers()
    {
        var store = backend.Workers ?? throw Fail("转码节点列表不可用 / worker list unavailable");
        var running = backend.Jobs.List().Where(j => j.State == JobState.Running).ToList();
        var now = DateTimeOffset.UtcNow;
        var workers = store.ListWorkers().Select(w => new
        {
            w.Id,
            w.Name,
            host = w.Host != null ? McpJson.ParseOrText(w.Host) : null,
            w.Version,
            w.Slots,
            online = now - w.LastSeen < OnlineWindow,
            w.LastSeen,
            w.CreatedAt,
            running = running.Where(j => j.WorkerId == w.Id).Select(j => new { j.Id, j.FileName, j.Phase, j.Progress, j.Speed }),
        }).ToList();
        return McpJson.Serialize(new { count = workers.Count, online = workers.Count(w => w.online), workers });
    }

    // Catalog

    [McpServerTool(Name = "export_catalog")]
    [Description("生成 catalog.db（不上传），返回路径与各表行数。Write catalog.db locally (no upload); returns its path and row counts.")]
    public async Task<string> ExportCatalog()
    {
        var publish = backend.Pipeline.Publish;
        var warnings = new List<string>();
        var path = backend.CatalogPath;
        var entries = await Task.Run(() =>
        {
            var media = new MediaInfoStore(backend.Database);
            var list = CatalogWriter.EntriesFrom(backend.Jobs.ListOutputs(), media.LoadChapters, warnings.Add);
            CatalogWriter.Write(path, list, publish.CatalogVersion, DateTimeOffset.UtcNow, publish.MediaBaseUrl);
            return list;
        });
        Log.Info("MCP", $"export_catalog: {entries.Count} video(s) to {path}");
        return McpJson.Serialize(new { path, version = publish.CatalogVersion, videos = entries.Count, tables = CountTables(path), warnings });
    }

    [McpServerTool(Name = "publish_catalog", Destructive = true, OpenWorld = true)]
    [Description("生成 catalog.db 并上传到 Backend（替换线上目录，需 confirm=true）。Build and upload catalog.db to the backend, replacing it; requires confirm=true.")]
    public async Task<string> PublishCatalog([Description("必须为 true 才会执行 / must be true to proceed")] bool confirm = false)
    {
        RequireConfirm(confirm, "发布 catalog.db 到 Backend");
        var publisher = backend.Publisher ?? throw Fail("发布不可用 / publishing is not available here");
        try
        {
            var message = await publisher.PublishAsync();
            return McpJson.Serialize(new { message, version = backend.Pipeline.Publish.CatalogVersion });
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException or SqliteException)
        {
            throw Fail($"发布失败 / publish failed: {e.Message}");
        }
    }

    // Settings

    [McpServerTool(Name = "get_settings", ReadOnly = true)]
    [Description("当前设置（密钥已隐藏）。Current settings with secrets redacted.")]
    public string GetSettings() => McpJson.Serialize(new
    {
        app = McpJson.Redact(backend.AppSettings),
        pipeline = McpJson.Redact(backend.Pipeline),
        mcp = McpJson.Redact(backend.McpSettings?.Invoke()),
    });

    // Helpers

    private static McpException Fail(string message) => new(message);

    private static void RequireConfirm(bool confirm, string action)
    {
        if (!confirm)
            throw Fail($"{action}需要 confirm=true / this action requires confirm=true");
    }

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

    private TranscodeJobRecord ResolveJob(string? id)
    {
        var key = (id ?? "").Trim();
        if (key.Length == 0)
            throw Fail("id 为空 / id is empty");
        if (backend.Jobs.Get(key) is { } exact)
            return exact;
        var matches = key.Length >= 6
            ? backend.Jobs.List().Where(j => j.Id.StartsWith(key, StringComparison.OrdinalIgnoreCase)).Take(2).ToList()
            : [];
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw Fail($"找不到任务 / job not found: {id}"),
            _ => throw Fail($"前缀对应多个任务 / prefix matches several jobs: {id}"),
        };
    }

    private TranscodePreset FindPreset(string? name)
    {
        if (Blank(name) is not { } wanted)
            return backend.Pipeline.FindPreset(null);
        return backend.Pipeline.Presets.FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase))
               ?? throw Fail($"找不到预设 / unknown preset: {wanted}（可用 / available: {string.Join("、", backend.Pipeline.Presets.Select(p => p.Name))}）");
    }

    private static object JobSummary(TranscodeJobRecord j) => new
    {
        j.Id,
        j.Sha256,
        j.FileName,
        j.Preset,
        j.State,
        j.Phase,
        j.Progress,
        j.Speed,
        j.WorkerId,
        j.Attempts,
        j.Error,
        stages = j.Stages.Select(st => new { st.Stage, st.State, st.Progress, st.Speed, st.SpeedIsMultiplier, st.Error }),
        j.SourceSize,
        j.CreatedAt,
        j.UpdatedAt,
        j.FinishedAt,
    };

    private static JsonObject JsonSerializerNode(object value) =>
        System.Text.Json.JsonSerializer.SerializeToNode(value, McpJson.Options)!.AsObject();

    private static IEnumerable<TrackedTask> Flatten(IEnumerable<TrackedTask> tasks) =>
        tasks.SelectMany(t => t is TaskGroup g ? Flatten(g.Children).Prepend(t) : [t]);

    /// <summary>UI thread only (task properties change there).</summary>
    private static JsonObject DescribeTask(TrackedTask task, bool withChildren)
    {
        var node = new JsonObject
        {
            ["id"] = task.Id.ToString(),
            ["kind"] = task.Kind.ToString(),
            ["title"] = task.Title,
            ["state"] = task.State.ToString(),
            ["progress"] = task.Progress,
            ["message"] = task.Message,
            ["error"] = task.Error,
            ["waitReason"] = task.WaitReason,
            ["createdAt"] = task.CreatedAt,
            ["startedAt"] = task.StartedAt,
            ["endedAt"] = task.EndedAt,
        };
        if (task is MetadataGroup metadata)
        {
            node["filePath"] = metadata.FilePath;
            node["sha256"] = metadata.Sha256;
        }
        if (task is TaskGroup group)
        {
            node["childCount"] = group.Children.Count;
            if (withChildren)
                node["children"] = new JsonArray(group.Children.Select(c => (JsonNode)DescribeTask(c, true)).ToArray());
        }
        return node;
    }

    private static Dictionary<string, long> CountTables(string path)
    {
        var counts = new Dictionary<string, long>();
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT count(*) FROM \"{table.Replace("\"", "\"\"")}\"";
            counts[table] = Convert.ToInt64(command.ExecuteScalar());
        }
        return counts;
    }
}
