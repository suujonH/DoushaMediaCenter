using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// The transcode list: adds files with a preset (plan inferred from their recorded media info), and drives the
/// local steps of a job (确认编码 = archive + upload). Workers take it from there through the dispatch server.
/// </summary>
public sealed class TranscodeService(ResourceDatabase database, JsonSettings<PipelineSettings> settings, TaskCenter tasks, FileRegistry files)
{
    private readonly MediaInfoStore _media = new(database);

    // Paths of dropped files are saved in File.LocalPath from now on.
    private readonly bool _pathsSaved = SavePaths(database);

    private static bool SavePaths(ResourceDatabase database)
    {
        Library.LocalPaths.Use(database);
        return true;
    }

    // Upload slots and speed limits follow the settings from the start.
    private readonly bool _transferApplied = ApplyTransfer(settings.Value.Transfer, tasks);

    private static bool ApplyTransfer(TransferSettings transfer, TaskCenter tasks)
    {
        tasks.Scheduler.SetCapacity(ResourcePools.Transfer, transfer.EffectiveMaxUploads);
        Throttle.Apply(transfer);
        return true;
    }

    /// <summary>Applies the 上传 settings (slots, speed limits) now; running transfers keep their slots.</summary>
    public void ApplyTransferSettings() => ApplyTransfer(settings.Value.Transfer, tasks);

    public TranscodeStore Store { get; } = new(database);

    public JsonSettings<PipelineSettings> Settings => settings;

    /// <summary>Makes the distribution bucket client; replaceable in tests.</summary>
    public Func<S3Location, ISourceBucket> BucketFactory { get; set; } = location => new S3Storage(location);

    private StorageSettings Storage => settings.Value.Storage;

    /// <summary>
    /// Clicking a stage icon: Running → pause, Paused → resume, Failed → retry that stage. Not started: Archive and Bucket
    /// start (e.g. after the NAS or bucket was set up). Others: nothing.
    /// </summary>
    public void ToggleStage(string jobId, JobStage stage)
    {
        if (Store.Get(jobId) is not { } job || job.State == JobState.Completed)
            return;
        switch (job.Stage(stage).State)
        {
            case StageState.Running:
                Pause(job, stage);
                break;
            case StageState.Paused:
                Resume(job, stage);
                break;
            case StageState.Failed:
                RetryStage(job, stage);
                break;
            case StageState.NotStarted when stage == JobStage.Archive:
                StartArchive(jobId, report: true);
                break;
            case StageState.NotStarted when stage == JobStage.Bucket:
                UploadToBucket(jobId);
                break;
        }
    }

    /// <summary>Uploads the job's source to the distribution bucket now, whatever the auto-upload setting says.</summary>
    public void UploadToBucket(string jobId)
    {
        if (Store.Get(jobId) is not { } job || job.State == JobState.Completed || job.Stage(JobStage.Bucket).State is StageState.Running or StageState.Done)
            return;
        // A job that failed on the bucket becomes active again; the upload's result settles its state.
        if (job.State == JobState.Failed && job.Stage(JobStage.Bucket).State == StageState.Failed)
            Store.Reopen(jobId);
        StartBucket(jobId, report: true);
        Advance(jobId);
    }

    /// <summary>A readable copy of the job's source: the original file, another local copy, else the NAS archive.</summary>
    public string? LocateSource(TranscodeJobRecord job)
    {
        var root = settings.Value.Storage.ArchiveRoot?.Trim();
        var archived = string.IsNullOrEmpty(root) ? null : Archive.FullPath(root, job.Sha256, job.FileName);
        return new[] { job.SourcePath, Library.LocalPaths.Find(job.Sha256), archived }
            .FirstOrDefault(p => p != null && File.Exists(p));
    }

    /// <summary>The video's length as probed when it was added; null if unknown.</summary>
    public TimeSpan? RecordedDuration(string sha256) =>
        _media.LoadSource(sha256)?.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;

    /// <summary>The file as it is (metadata panel, view only).</summary>
    public IReadOnlyList<Playback.MetadataEntry> DescribeFile(string sha256, string? fileName) =>
        WithArchive(_media.Describe(sha256, fileName, DescribeMode.Metadata), sha256, fileName);

    /// <summary>What 删除属性和个人信息 removes: the file's descriptive tags as ffprobe reads them (name shown, value).</summary>
    public IReadOnlyList<(string Key, string Name, string Value)> FileTagsToDelete(string sha256) =>
        _media.FileTags(sha256).Where(t => !string.IsNullOrWhiteSpace(t.Value))
            .Select(t => (t.Key, MediaInfoStore.TagName(t.Key), t.Value)).ToList();

    /// <summary>删除属性和个人信息: rewrites the file without its descriptive tags (see <see cref="SaveMetadataAsync"/>).</summary>
    public Task<string> DeleteFileTagsAsync(string sha256, IProgress<(double Done, string Text)>? progress = null) =>
        SaveMetadataAsync(sha256, FileTagsToDelete(sha256).ToDictionary(t => $"file:0:{t.Key}", t => (string?)""),
            CancellationToken.None, progress);

    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName = null, bool preview = false) =>
        WithArchive(_media.Describe(sha256, fileName, preview), sha256, fileName);

    /// <summary>First row under 文件: where the file is (or will be) kept in the NAS archive.</summary>
    private IReadOnlyList<Playback.MetadataEntry> WithArchive(IReadOnlyList<Playback.MetadataEntry> rows, string sha256, string? fileName)
    {
        var root = settings.Value.Storage.ArchiveRoot?.Trim();
        var header = rows.ToList().FindIndex(e => e.IsHeader && e.Name == "文件");
        if (string.IsNullOrEmpty(root) || fileName == null || header < 0)
            return rows;
        var list = rows.ToList();
        list.Insert(header + 1, new Playback.MetadataEntry("归档目录", Archive.FullPath(root, sha256, fileName), Section: list[header].Section));
        return list;
    }

    /// <summary>Stores a metadata edit (null = back to the probed value). Applied when shown and when published.</summary>
    public void SetMetadata(string sha256, string key, string? value)
    {
        new MediaEditStore(database).Set(sha256, MediaField.Parse(key), value);
        Log.Info("Metadata", $"{key} of {sha256[..12]}… = {value ?? "(原值)"}");
    }

    /// <summary>Sends a file to the Windows Recycle Bin; replaceable so tests do not fill the user's bin.</summary>
    public static Action<string> RecycleFile { get; set; } = path =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    /// <summary>
    /// Writes metadata edits into the file itself: a lossless ffmpeg remux (a .ts becomes .mkv), then the new content
    /// replaces the old in the NAS archive (if it was archived) and in the local copy (the old local file goes to the
    /// Recycle Bin), and everything recorded for the old hash moves to the new one. Unfinished jobs of the file go back
    /// to awaiting confirmation; nothing is queued or uploaded. Returns the new SHA-256.
    /// </summary>
    /// <param name="changes">MediaField keys ("audio:0:language", "file:0:publisher"…); a null value keeps the file's own.</param>
    /// <param name="progress">Share done (0–1) and what is happening.</param>
    public Task<string> SaveMetadataAsync(string sha256, IReadOnlyDictionary<string, string?> changes,
        CancellationToken cancellationToken = default, IProgress<(double Done, string Text)>? progress = null) =>
        ReplaceFileAsync(sha256, async (source, ct) =>
        {
            var plan = await MetadataRewriter.PlanAsync(source, changes, ct);
            if (plan.Applied.Count == 0)
            {
                Log.Info("Metadata", $"{sha256[..12]}…: 没有需要写入文件的修改");
                return null;
            }
            return new Replacement("写入元数据", "正在写入文件", plan.Extension, plan.Applied, Remeasure: false, WorkShare: 0.5,
                (temp, report, ct2) => MetadataRewriter.RemuxAsync(source, temp, plan, ct2, report));
        }, cancellationToken, progress);

    /// <summary>
    /// 去除 LOGO: repaints the given boxes (or, with <paramref name="track"/>, logos that move, followed from where they are in
    /// the frame at <paramref name="at"/> seconds) with LTX-Video, then replaces the file like <see cref="SaveMetadataAsync"/> (new hash, archive
    /// and local copy). The picture is re-encoded (deinterlaced); every other stream is copied.
    /// </summary>
    public Task<string> RemoveLogosAsync(string sha256, IReadOnlyList<LogoBox> boxes, bool track, double at,
        CancellationToken cancellationToken = default, IProgress<(double Done, string Text)>? progress = null) =>
        ReplaceFileAsync(sha256, (source, _) => Task.FromResult<Replacement?>(new Replacement(
            "去除 LOGO", "正在去除 LOGO", ".mkv", [], Remeasure: true, WorkShare: 0.95,
            (temp, report, ct) => Delogo.RemoveAsync(source, temp, boxes, track, at, report, ct))), cancellationToken, progress);

    /// <summary>Logos burned into the picture (static overlays), found in frames sampled over the whole file.</summary>
    public async Task<LogoDetection> DetectLogosAsync(string sha256, CancellationToken cancellationToken = default)
    {
        var (_, _, local, archived, _) = FindFile(sha256);
        var source = local ?? archived ?? throw new InvalidOperationException("本地文件和 NAS 归档副本都不存在");
        var frame = Path.Combine(settings.Value.Storage.EffectiveWorkingDirectory, "delogo", $"{sha256}.png");
        return await Delogo.DetectAsync(source, frame, cancellationToken);
    }

    /// <summary>
    /// How a file is replaced: <see cref="Action"/> names it in the log, <see cref="Status"/> in the progress bar while
    /// <see cref="WriteAsync"/> (temp path, progress 0..1) writes the new file, which takes <see cref="WorkShare"/> of the
    /// bar. <see cref="Remeasure"/>: the streams were re-encoded, so bit rates are measured again.
    /// </summary>
    private sealed record Replacement(string Action, string Status, string Extension, IReadOnlyList<MediaField> Applied,
        bool Remeasure, double WorkShare, Func<string, Action<double>, CancellationToken, Task> WriteAsync);

    /// <summary>The file's record, its jobs, the local copy (only if it is the recorded content) and its archive copy.</summary>
    private (FileRecord Old, List<TranscodeJobRecord> Jobs, string? Local, string? Archived, string? Root) FindFile(string sha256)
    {
        var old = new FileStore(database).Get(sha256) ?? throw new InvalidOperationException("数据库中没有这个文件的记录");
        var jobs = Store.List().Where(j => j.Sha256 == sha256).ToList();
        var local = jobs.Select(j => j.SourcePath).Append(Library.LocalPaths.Find(sha256))
            .FirstOrDefault(p => p != null && File.Exists(p) && new FileInfo(p).Length == old.Size);
        var root = settings.Value.Storage.ArchiveRoot?.Trim();
        var archived = string.IsNullOrEmpty(root)
            ? null
            : jobs.Select(j => j.FileName).Append(local is null ? null : Path.GetFileName(local))
                .Where(n => !string.IsNullOrEmpty(n)).Select(n => Archive.FullPath(root, sha256, n!)).Distinct()
                .FirstOrDefault(File.Exists);
        return (old, jobs, local, archived, string.IsNullOrEmpty(root) ? null : root);
    }

    /// <summary>
    /// Writes a new version of a file (see <see cref="Replacement"/>) and switches everything over to it: the local copy
    /// (the old one is recycled), the archive (only if it was archived), the database (new hash) and unfinished jobs.
    /// Returns the new hash, or the old one when nothing changed.
    /// </summary>
    private async Task<string> ReplaceFileAsync(string sha256, Func<string, CancellationToken, Task<Replacement?>> prepare,
        CancellationToken cancellationToken, IProgress<(double Done, string Text)>? progress)
    {
        var fileStore = new FileStore(database);
        var (old, jobs, local, archived, root) = FindFile(sha256);
        if (jobs.Any(j => j.State is JobState.Archiving or JobState.Running ||
                          j.Stages.Any(st => st.State == StageState.Running && st.Stage is JobStage.Archive or JobStage.Bucket)))
            throw new InvalidOperationException("文件正在归档、上传或转码，请先取消或等待结束");
        var source = local ?? archived
            ?? throw new InvalidOperationException("本地文件和 NAS 归档副本都不存在，无法修改");

        if (await prepare(source, cancellationToken) is not { } plan)
            return sha256;

        var displayName = local != null ? Path.GetFileName(local)
            : jobs.Select(j => j.FileName).FirstOrDefault(n => Path.GetExtension(n).Length > 0) ?? Path.GetFileName(archived!);
        var newFileName = Path.ChangeExtension(displayName, plan.Extension);
        string? localTarget = null;
        string temp;
        if (local != null)
        {
            localTarget = Path.Combine(Path.GetDirectoryName(local)!, newFileName);
            if (!string.Equals(localTarget, local, StringComparison.OrdinalIgnoreCase))
            {
                for (var n = 2; File.Exists(localTarget); n++)
                    localTarget = Path.Combine(Path.GetDirectoryName(local)!, $"{Path.GetFileNameWithoutExtension(newFileName)} ({n}){plan.Extension}");
                newFileName = Path.GetFileName(localTarget);
            }
            temp = localTarget + ".part";
        }
        else
        {
            var work = settings.Value.Storage.EffectiveWorkingDirectory;
            Directory.CreateDirectory(work);
            temp = Path.Combine(work, $"{Guid.NewGuid():N}.part");
        }

        string? newArchive = null, movedLocal = null;
        var committed = false;
        try
        {
            Log.Info("Metadata", $"正在{plan.Action}：{displayName}");
            // Shares of the bar: writing, hashing, then copying to the archive (when there is one).
            var rest = 1 - plan.WorkShare;
            var (remuxShare, hashShare) = archived != null ? (plan.WorkShare, rest * 0.3) : (1 - rest * 0.5, rest * 0.5);
            progress?.Report((0, plan.Status));
            await plan.WriteAsync(temp, done => progress?.Report((done * remuxShare, plan.Status)), cancellationToken);
            var newSha = await Archive.HashAsync(temp, (done, total, _) =>
                progress?.Report((remuxShare + hashShare * done / Math.Max(1, total), "正在校验")), cancellationToken);
            if (newSha == sha256)
            {
                // Already what the file says: only the stored edits are obsolete.
                File.Delete(temp);
                foreach (var field in plan.Applied)
                    new MediaEditStore(database).Set(sha256, field, null);
                return sha256;
            }
            if (fileStore.Get(newSha) != null)
                throw new InvalidOperationException("数据库中已有内容相同的文件，无法替换");

            var info = new FileInfo(temp);
            var head = new byte[MimeType.HeadLength];
            int read;
            await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read))
                read = await stream.ReadAsync(head, cancellationToken);
            var record = new FileRecord(newSha, info.Length, new DateTimeOffset(info.LastWriteTimeUtc), MimeType.Detect(head.AsSpan(0, read), newFileName));

            // Only a file that was archived before is archived again; Confirm archives the others when needed.
            if (!string.IsNullOrEmpty(root) && archived != null)
            {
                newArchive = Archive.FullPath(root, newSha, newFileName);
                await Archive.CopyVerifiedAsync(temp, newArchive, newSha, (done, total, _) =>
                    progress?.Report((remuxShare + hashShare + (1 - remuxShare - hashShare) * done / Math.Max(1, total), "正在保存到归档目录")),
                    cancellationToken);
            }
            var inPlace = local != null && string.Equals(localTarget, local, StringComparison.OrdinalIgnoreCase);
            if (local != null && !inPlace)
            {
                File.Move(temp, localTarget!);
                movedLocal = localTarget;
            }
            FileRekey.Run(database, sha256, record, localTarget, newFileName, plan.Applied);
            committed = true;

            // Committed: now the old copies go. The user's local file is only ever recycled.
            if (local != null)
            {
                RecycleFile(local);
                if (inPlace)
                    File.Move(temp, localTarget!);
                Library.LocalPaths.Remember(newSha, localTarget!);
            }
            else
                Archive.TryDelete(temp);
            if (archived != null && newArchive != null && !string.Equals(archived, newArchive, StringComparison.OrdinalIgnoreCase))
                Archive.TryDelete(archived);
            Log.Info("Metadata", $"已{plan.Action}：{newFileName}（SHA-256 {sha256[..12]}… → {newSha[..12]}…）");

            await ReprobeAsync(newSha, localTarget ?? newArchive ?? source, plan.Remeasure, cancellationToken);
            foreach (var job in jobs.Where(j => j.State != JobState.Completed))
            {
                try
                {
                    Store.SetPlan(job.Id, job.Preset, CreatePlan(newSha, settings.Value.FindPreset(job.Preset)));
                }
                catch (InvalidOperationException e)
                {
                    Log.Warning("Metadata", $"任务 {job.Id} 的编码方案未更新：{e.Message}");
                }
            }
            if (localTarget != null)
            {
                foreach (var job in jobs)
                    Store.SetSource(job.Id, localTarget, newFileName);
            }
            return newSha;
        }
        catch
        {
            // Before the database switched over, leave everything as it was.
            if (!committed)
            {
                if (movedLocal != null)
                    Archive.TryDelete(movedLocal);
                if (newArchive != null)
                    Archive.TryDelete(newArchive);
                Archive.TryDelete(temp);
            }
            throw;
        }
    }

    /// <summary>
    /// Reads the rewritten file's streams again (container, tags, flags, chapters). Bit rates and frame timing come from
    /// a packet analysis that a stream copy does not change, so the recorded values are kept.
    /// </summary>
    private async Task ReprobeAsync(string sha256, string path, bool remeasure, CancellationToken cancellationToken)
    {
        MediaProbeResult? probe;
        try
        {
            probe = await Ffprobe.ProbeAsync(path, cancellationToken);
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or IOException)
        {
            Log.Warning("Metadata", $"重新读取流信息失败：{e.Message}");
            return;
        }
        if (probe == null)
        {
            Log.Warning("Metadata", $"重新读取流信息失败：{path}");
            return;
        }

        long? videoBitRate = null;
        bool? variable = null, interlaced = null;
        var audio = new Dictionary<int, (long BitRate, long Duration)>();
        if (remeasure)
        {
            // Re-encoded: measure the new streams (the picture is progressive now).
            var streams = new[] { probe.Video?.StreamIndex }.OfType<int>().Concat(probe.Audio.Select(a => a.StreamIndex)).ToList();
            var analysis = await Ffprobe.AnalyzePacketsAsync(path, streams, probe.Video?.StreamIndex, probe.Duration, _ => { },
                cancellationToken);
            if (probe.Video is { } pv && analysis.Streams.TryGetValue(pv.StreamIndex, out var vm))
                videoBitRate = vm.BitRate;
            variable = analysis.IsVariableFrameRate;
            interlaced = false;
            foreach (var a in probe.Audio)
                if (analysis.Streams.TryGetValue(a.StreamIndex, out var am))
                    audio[a.TrackIndex] = (am.BitRate, am.Duration);
        }
        else
        using (var connection = database.Open())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT BitRate, IsVariableFrameRate, Interlaced FROM MediaInfo WHERE Sha256 = $sha";
                command.Parameters.AddWithValue("$sha", sha256);
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    videoBitRate = reader.GetInt64(0);
                    variable = reader.IsDBNull(1) ? null : reader.GetInt64(1) != 0;
                    interlaced = reader.IsDBNull(2) ? null : reader.GetInt64(2) != 0;
                }
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT TrackIndex, BitRate, Duration FROM AudioInfo WHERE Sha256 = $sha";
                command.Parameters.AddWithValue("$sha", sha256);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    audio[reader.GetInt32(0)] = (reader.GetInt64(1), reader.GetInt64(2));
            }
        }

        var result = probe with
        {
            Video = probe.Video is { } v
                ? v with
                {
                    BitRate = videoBitRate ?? v.BitRate ?? 0,
                    Rotation = v.Rotation ?? 0,
                    IsVariableFrameRate = variable ?? v.IsVariableFrameRate,
                    IsInterlaced = interlaced ?? v.IsInterlaced ?? false,
                }
                : null,
            Audio = probe.Audio.Select(a => a with
            {
                BitRate = audio.TryGetValue(a.TrackIndex, out var kept) ? kept.BitRate : a.BitRate ?? 0,
                Duration = audio.TryGetValue(a.TrackIndex, out kept) ? kept.Duration : a.Duration ?? (long)Math.Round((probe.Duration ?? 0) * 1000),
                ChannelLayout = a.ChannelLayout ?? $"{a.Channels} channels",
            }).ToList(),
        };
        await Task.Run(() => _media.Replace(sha256, result), cancellationToken);
    }

    public FrameCache Frames { get; } = new();

    /// <summary>The job's preview picture: its cover if it has one, else its first frame (cached).</summary>
    public Task<string?> PreviewFrameAsync(TranscodeJobRecord job) => PreviewAsync(job.Sha256, () => LocateSource(job));

    private Task<string?> PreviewAsync(string sha256, Func<string?> locate) =>
        _media.CoverPath(sha256) is { } cover ? Task.FromResult<string?>(cover) : Frames.GetAsync(sha256, locate);

    /// <summary>Adds each file (recording its metadata first if needed). Returns how many jobs were added.</summary>
    public async Task<int> AddFilesAsync(IEnumerable<string> paths, TranscodePreset? preset = null, bool? confirm = null)
    {
        preset ??= settings.Value.FindPreset(null);
        var confirmNow = confirm ?? false;
        var added = await Task.WhenAll(paths.Select(p => AddFileAsync(p, preset, confirmNow)));
        return added.Count(id => id != null);
    }

    public async Task<string?> AddFileAsync(string path, TranscodePreset preset, bool confirm)
    {
        var sha256 = await files.EnsureRecordedAsync(path);
        if (sha256 == null)
        {
            Log.Warning("Transcode", $"Not added, not a readable video: {path}");
            return null;
        }
        Library.LocalPaths.Remember(sha256, path);
        try
        {
            var id = await Task.Run(() => AddRecorded(sha256, path, preset, confirm));
            // Grab the preview frame now, while the original is surely at hand.
            _ = PreviewAsync(sha256, () => path);
            return id;
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Error("Transcode", $"Could not add {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>Adds a recorded file; a file already in the list (not finished) is not added twice.</summary>
    public string AddRecorded(string sha256, string? path, TranscodePreset preset, bool confirm)
    {
        path ??= Library.LocalPaths.Find(sha256);
        if (Store.FindActive(sha256) is { } existing)
        {
            Log.Info("Transcode", $"Already in the transcode list: {existing.FileName}");
            return existing.Id;
        }
        var plan = CreatePlan(sha256, preset);
        var id = Guid.CreateVersion7().ToString();
        var name = path != null ? Path.GetFileName(path) : sha256;
        Store.Add(id, sha256, name, path, preset.Name, plan, JobState.Pending);
        Log.Info("Transcode", $"Added {name} with preset {preset.Name}");
        // Archiving starts now (it does not wait for confirmation); so does the bucket upload if the setting says so.
        StartArchive(id, report: false);
        if (Storage.AutoUploadBucket)
            StartBucket(id, report: false);
        if (confirm)
            Confirm(id);
        return id;
    }

    public string CreatePlan(string sha256, TranscodePreset preset)
    {
        var source = _media.LoadSource(sha256) ?? throw new InvalidOperationException("没有视频信息");
        return JsonSerializer.Serialize(TranscodePlanner.Plan(source, preset, settings.Value.Audio), ProtocolJson.Options);
    }

    /// <summary>Re-plans a job that no worker has taken yet with another preset.</summary>
    public void ChangePreset(string id, TranscodePreset preset)
    {
        if (Store.Get(id) is not { State: JobState.Pending or JobState.Failed or JobState.Canceled } job)
            return;
        Store.SetPlan(id, preset.Name, CreatePlan(job.Sha256, preset));
    }

    // Stage tasks

    /// <summary>One started archive or bucket task. <see cref="Wanted"/> is cleared by pause/cancel; <see cref="Stopped"/> is set when the task is over.</summary>
    private sealed class StageRun
    {
        public volatile bool Wanted = true;
        public StageTask? Task;
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _runsGate = new();
    private readonly Lock _advanceGate = new();
    private readonly Dictionary<(string, JobStage), StageRun> _runs = [];

    /// <summary>The local original if it is still there unchanged (same size); else the archive copy is read.</summary>
    private static string? FindLocal(TranscodeJobRecord job) =>
        new[] { job.SourcePath, Library.LocalPaths.Find(job.Sha256) }
            .FirstOrDefault(path => path != null && File.Exists(path) && new FileInfo(path).Length == job.SourceSize);

    private string? ArchivePathOf(TranscodeJobRecord job) =>
        Storage.ArchiveRoot?.Trim() is { Length: > 0 } root ? Archive.FullPath(root, job.Sha256, job.FileName) : null;

    /// <summary>Starts the archive copy if an archive root is set and the stage is not already running or done.</summary>
    private void StartArchive(string id, bool report)
    {
        var root = Storage.ArchiveRoot?.Trim();
        if (string.IsNullOrEmpty(root))
        {
            if (report)
                Store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Failed, Error: "未设置 NAS 归档目录（设置 › 存储）"));
            return;
        }
        RunStage(id, JobStage.Archive, (job, finished) => new ArchiveTask(Store, job, root, FindLocal(job), finished));
    }

    /// <summary>Starts the bucket upload if the bucket is set up (else, when <paramref name="report"/>, the stage fails with a hint).</summary>
    private void StartBucket(string id, bool report)
    {
        if (!Storage.Distribution.IsConfigured)
        {
            if (report)
                Store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Failed, Error: "未设置 S3 分发桶（设置 › 存储）"));
            return;
        }
        var location = Storage.Distribution;
        RunStage(id, JobStage.Bucket, (job, finished) =>
            new UploadSourceTask(Store, job, BucketFactory(location), ArchivePathOf(job), FindLocal(job), finished));
    }

    /// <summary>
    /// Sets the stage Running and runs its task as soon as an earlier (paused or canceled) task of the same stage has
    /// stopped, so two never write the same .part file. Nothing happens if one is already going.
    /// </summary>
    private void RunStage(string id, JobStage stage, Func<TranscodeJobRecord, Action, StageTask> create)
    {
        var key = (id, stage);
        if (Store.Get(id) is not { } job || job.State == JobState.Completed)
            return;
        if (job.Stage(stage).State == StageState.Done)
            return;
        var run = new StageRun();
        StageRun? previous;
        lock (_runsGate)
        {
            _runs.TryGetValue(key, out previous);
            if (previous is { Wanted: true })
                return;
            _runs[key] = run;
        }
        Store.SetStage(id, new StageRecord(stage, StageState.Running, 0, Total: job.SourceSize));

        _ = Task.Run(async () =>
        {
            try
            {
                if (previous != null)
                    await previous.Stopped.Task;
                // Paused or canceled while waiting?
                if (!run.Wanted || Store.Get(id) is not { } fresh || fresh.Stage(stage).State != StageState.Running)
                {
                    End(key, run);
                    return;
                }
                var task = create(fresh, () =>
                {
                    End(key, run);
                    OnStageFinished(id);
                });
                run.Task = task;
                tasks.Enqueue(task);
            }
            catch (Exception e)
            {
                Store.EndStage(id, stage, StageState.Running, StageState.Failed, e.Message);
                End(key, run);
                OnStageFinished(id);
            }
        });
    }

    private void End((string, JobStage) key, StageRun run)
    {
        lock (_runsGate)
        {
            if (_runs.TryGetValue(key, out var current) && current == run)
                _runs.Remove(key);
        }
        run.Stopped.TrySetResult();
    }

    /// <summary>Stops the task of a stage (the caller has already set the stage state, which keeps the task from overwriting it).</summary>
    private void StopRun(string id, JobStage stage)
    {
        StageRun? run;
        lock (_runsGate)
            _runs.TryGetValue((id, stage), out run);
        if (run == null)
            return;
        run.Wanted = false;
        if (run.Task is { } task)
        {
            task.Cancel();
            // Canceled while still queued: ExecuteAsync never runs, so nothing else would mark it over.
            if (!task.Started)
                End((id, stage), run);
        }
    }

    private void OnStageFinished(string id)
    {
        try
        {
            Advance(id);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.Warning("Transcode", $"Could not update job {id}: {e.Message}");
        }
    }

    /// <summary>
    /// Settles the state of a job no worker has (the dispatcher only claims Queued). Pending: not confirmed, or Transcode /
    /// Process paused. Archiving: confirmed, waiting for the bucket. Queued: confirmed and in the bucket. Failed: confirmed
    /// but the bucket upload failed. Archive does not hold anything back. Also deletes the app's working copy once the
    /// archive and the bucket both have the file.
    /// </summary>
    public void Advance(string id)
    {
        TranscodeJobRecord job;
        // Read and write under one lock, or a stale reading could overwrite a newer state.
        lock (_advanceGate)
        {
            if (Store.Get(id) is not { State: JobState.Pending or JobState.Archiving or JobState.Queued } current)
                return;
            job = current;
            var bucket = job.Stage(JobStage.Bucket);
            var held = job.Stage(JobStage.Transcode).State == StageState.Paused || job.Stage(JobStage.Process).State == StageState.Paused;
            if (job.Stage(JobStage.Confirm).State != StageState.Done || held)
                Store.MoveTo(id, JobState.Pending);
            else if (bucket.State == StageState.Done)
                Store.MoveTo(id, JobState.Queued);
            else if (bucket.State == StageState.Failed)
                Store.MoveTo(id, JobState.Failed, bucket.Error ?? "上传分发桶失败");
            else
                Store.MoveTo(id, JobState.Archiving);
        }

        if (job.Stage(JobStage.Archive).State == StageState.Done && job.Stage(JobStage.Bucket).State == StageState.Done)
            DeleteWorkingCopy(job);
    }

    /// <summary>The app's own copy (in the working directory) goes once the NAS and the bucket have the file; the user's own files never.</summary>
    private void DeleteWorkingCopy(TranscodeJobRecord job)
    {
        if (ArchivePathOf(job) is not { } archived || !File.Exists(archived) || new FileInfo(archived).Length != job.SourceSize)
            return;
        var work = Storage.EffectiveWorkingDirectory;
        if (FindLocal(job) is { } local && Archive.IsInside(local, work))
        {
            Archive.TryDelete(local);
            Log.Info("Archive", $"Deleted working copy {local}");
        }
    }

    /// <summary>
    /// Starts what unfinished jobs are waiting for: the archive copy (when an archive root is set), the bucket upload
    /// (when auto-upload is on, or the job is confirmed), and restarts stages left Running by a previous session.
    /// Called at startup and after storage settings change. Never retries Failed or Paused stages.
    /// </summary>
    public void StartPendingWork()
    {
        ApplyTransferSettings();
        foreach (var job in Store.List().Where(j => !j.IsFinished && j.State != JobState.Running))
        {
            var archive = job.Stage(JobStage.Archive).State;
            if (archive is StageState.NotStarted or StageState.Running)
                StartArchive(job.Id, report: false);
            var bucket = job.Stage(JobStage.Bucket).State;
            if (bucket == StageState.Running || (bucket == StageState.NotStarted && (Storage.AutoUploadBucket || job.Stage(JobStage.Confirm).State == StageState.Done)))
                StartBucket(job.Id, report: false);
            Advance(job.Id);
        }
    }

    // Transitions the user asks for

    private void Pause(TranscodeJobRecord job, JobStage stage)
    {
        switch (stage)
        {
            case JobStage.Archive or JobStage.Bucket:
                if (Store.EndStage(job.Id, stage, StageState.Running, StageState.Paused))
                    StopRun(job.Id, stage);
                break;
            case JobStage.Transcode or JobStage.Process:
                // The job leaves the worker: its next progress or completion gets a 409 and it drops the job.
                Store.PauseWorkerJob(job.Id);
                break;
        }
        Advance(job.Id);
    }

    private void Resume(TranscodeJobRecord job, JobStage stage)
    {
        switch (stage)
        {
            case JobStage.Archive:
                StartArchive(job.Id, report: true);
                break;
            case JobStage.Bucket:
                StartBucket(job.Id, report: true);
                break;
            case JobStage.Transcode or JobStage.Process:
                // The worker protocol cannot continue a job: queue it again from the start.
                Store.ResetStages(job.Id, JobStage.Transcode, JobStage.Process);
                Proceed(job.Id);
                return;
        }
        Advance(job.Id);
    }

    private void RetryStage(TranscodeJobRecord job, JobStage stage)
    {
        // A failed job becomes active again; Proceed then makes sure the source is on its way to the bucket.
        var reopened = false;
        switch (stage)
        {
            case JobStage.Archive:
                reopened = job.State == JobState.Failed && Store.Reopen(job.Id);
                StartArchive(job.Id, report: true);
                break;
            case JobStage.Bucket:
                reopened = job.State == JobState.Failed && Store.Reopen(job.Id);
                StartBucket(job.Id, report: true);
                break;
            case JobStage.Transcode or JobStage.Process:
                if (job.State != JobState.Failed)
                    return;
                Store.Reopen(job.Id);
                Store.ResetStages(job.Id, JobStage.Transcode, JobStage.Process);
                reopened = true;
                break;
        }
        if (reopened)
            Proceed(job.Id);
        else
            Advance(job.Id);
    }

    /// <summary>For a confirmed job: makes sure the source is on its way to the bucket (it was deleted after a failure), then settles the state.</summary>
    private void Proceed(string id)
    {
        if (Store.Get(id) is { } job && job.Stage(JobStage.Confirm).State == StageState.Done &&
            job.Stage(JobStage.Bucket).State is StageState.NotStarted or StageState.Paused or StageState.Failed)
            StartBucket(id, report: true);
        Advance(id);
    }

    /// <summary>
    /// 确认编码: the settings and edits are final. Instant: Confirm is Done and the job is queued for workers as soon as the
    /// source is in the bucket (the upload starts now if it has not). Archiving is not waited for. On a paused job (Transcode /
    /// Process paused) it resumes; on a failed or canceled one it starts over.
    /// </summary>
    public void Confirm(string id)
    {
        if (Store.Get(id) is not { State: JobState.Pending or JobState.Failed or JobState.Canceled } job)
            return;
        if (job.SourcePath is null && Library.LocalPaths.Find(job.Sha256) is { } seen)
        {
            // Queued without a path (e.g. by hash): take the name and extension from where the file was seen.
            Store.SetSource(id, seen, Path.GetFileName(seen));
            job = Store.Get(id) ?? job;
        }
        if (job.State is JobState.Failed or JobState.Canceled)
            Store.Reopen(id);
        Store.ResetStages(id, JobStage.Transcode, JobStage.Process);
        Store.SetStage(id, new StageRecord(JobStage.Confirm, StageState.Done, 100));
        if (job.Stage(JobStage.Archive).State == StageState.NotStarted)
            StartArchive(id, report: false);
        if (job.Stage(JobStage.Bucket).State is StageState.NotStarted or StageState.Paused or StageState.Failed)
            StartBucket(id, report: true);
        Advance(id);
    }

    /// <summary>Retries a failed or canceled job (the stage that failed), or confirms a pending one.</summary>
    public void Retry(string id)
    {
        if (Store.Get(id) is not { } job)
            return;
        if (job.State == JobState.Failed && job.Stages.LastOrDefault(s => s.State == StageState.Failed) is { } failed)
            RetryStage(job, failed.Stage);
        else
            Confirm(id);
    }

    /// <summary>Stops a job wherever it is; a worker running it is told by a 409 on its next report.</summary>
    public void Cancel(string id)
    {
        if (Store.Get(id) is not { IsFinished: false } job)
            return;
        var bucketUsed = job.Stage(JobStage.Bucket).State is StageState.Running or StageState.Paused or StageState.Done;
        Store.SetState(id, JobState.Canceled);
        StopRun(id, JobStage.Archive);
        StopRun(id, JobStage.Bucket);
        if (bucketUsed)
        {
            Store.ResetStages(id, JobStage.Bucket);
            _ = DeleteSourceAsync(job.Sha256);
        }
    }

    /// <summary>Removes finished jobs from the list (outputs stay).</summary>
    public void Remove(string id)
    {
        if (Store.Get(id) is { IsFinished: true })
            Store.Delete(id);
    }

    /// <summary>Deletes source/&lt;sha256&gt; from the distribution bucket unless another job still needs it. Never throws.</summary>
    public async Task DeleteSourceAsync(string sha256)
    {
        try
        {
            if (Store.FindActive(sha256) != null)
                return;
            using var s3 = BucketFactory(settings.Value.Storage.Distribution);
            await s3.DeleteAsync(S3Storage.SourceKey(sha256), CancellationToken.None);
            Log.Info("Transcode", $"Deleted source/{sha256[..12]}… from the distribution bucket");
        }
        catch (Exception e)
        {
            Log.Warning("Transcode", $"Could not delete source/{sha256} from the distribution bucket: {e.Message}");
        }
    }
}
