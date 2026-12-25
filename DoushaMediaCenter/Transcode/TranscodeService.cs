using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// The transcode list: adds files with a preset (plan inferred from their recorded media info), and drives the
/// local steps of a job. Until 开始 everything stays on this computer; confirming archives and uploads it. Workers take it from there through the dispatch server.
/// </summary>
public sealed partial class TranscodeService(ResourceDatabase database, JsonSettings<PipelineSettings> settings, TaskCenter tasks, FileRegistry files,
    StorageStore storages)
{
    private readonly MediaInfoStore _media = new(database);
    private readonly LibraryStore _libraries = new(database);

    // Paths of dropped files are saved in File.LocalPath from now on.
    private readonly bool _pathsSaved = SavePaths(database);

    private static bool SavePaths(ResourceDatabase database)
    {
        Library.LocalPaths.Use(database);
        return true;
    }

    // Encode slots, upload slots and speed limits follow the settings from the start.
    private readonly bool _transferApplied = ApplyTransfer(settings.Value.Transfer, tasks) && ApplyEncodes(settings.Value, tasks);

    private static bool ApplyEncodes(PipelineSettings pipeline, TaskCenter tasks)
    {
        tasks.Scheduler.SetCapacity(ResourcePools.Encoder, pipeline.EffectiveMaxEncodes);
        return true;
    }

    /// <summary>Applies 同时编码数量 now; with fewer slots the running encodes finish first.</summary>
    public void ApplyEncodeSettings() => ApplyEncodes(settings.Value, tasks);

    private static bool ApplyTransfer(TransferSettings transfer, TaskCenter tasks)
    {
        tasks.Scheduler.SetCapacity(ResourcePools.Transfer, transfer.EffectiveMaxUploads);
        Throttle.Apply(transfer);
        return true;
    }

    /// <summary>Applies the 上传 settings (slots, speed limits) now; running transfers keep their slots.</summary>
    public void ApplyTransferSettings() => ApplyTransfer(settings.Value.Transfer, tasks);

    public TranscodeStore Store { get; } = new(database);

    private readonly PurgeStore _purge = new(database);

    /// <summary>Raised with the file's hash when a job's Archive stage has finished (the archive layout may need tidying).</summary>
    public event Action<string>? ArchiveCompleted;

    /// <summary>Raised when the user started (confirmed) a job.</summary>
    public event Action? Confirmed;

    /// <summary>The transcode or packaging of a failed job is to be done again (job id); the job is active again.</summary>
    internal event Action<string>? Retried;

    // Hashes being replaced right now (SaveMetadataAsync / ReplaceWithFileAsync).
    private readonly Lock _replacingGate = new();
    private readonly HashSet<string> _replacing = [];

    /// <summary>True while a replacement of this file is in progress.</summary>
    private bool IsReplacing(string sha256)
    {
        lock (_replacingGate)
            return _replacing.Contains(sha256);
    }

    /// <summary>Queues the partial output a worker left in the job's output storage for deletion (Attempts is the attempt that wrote it).</summary>
    private void QueuePartialPurge(TranscodeJobRecord job)
    {
        if (job.Attempts > 0 && job.OutputStorageId is { } storageId)
            _purge.Add(storageId, StorageKeys.OutputPrefix(job.Id, job.Attempts), true, "partial", DateTimeOffset.UtcNow.AddMinutes(10));
    }

    public JsonSettings<PipelineSettings> Settings => settings;

    /// <summary>Makes the client of a storage; replaceable in tests.</summary>
    public Func<StorageRecord, IStorageClient> StorageFactory { get; set; } = StorageClients.Create;

    public StorageStore Storages => storages;

    private ArchiveAccess? _archives;

    /// <summary>Where files are archived, answered from the DB only.</summary>
    public ArchiveAccess Archives => _archives ??= new(database, storages, r => StorageFactory(r), () => Storage.EffectiveWorkingDirectory);

    /// <summary>
    /// Only the GPU of this computer encodes: a started job is archived, encoded and uploaded from here and is then completed
    /// (<see cref="Adopt.AdoptionService"/>); its source is not uploaded and no worker gets it. Set by the app from the settings.
    /// </summary>
    public Func<bool> GpuOnly { get; set; } = () => false;

    /// <summary>Raised with the file's hash when a job was completed on this computer.</summary>
    public event Action<string>? CompletedLocally;

    /// <summary>The output is uploaded: the job is done. Archiving may still be running.</summary>
    internal void CompleteLocal(string id)
    {
        if (!Store.CompleteLocal(id) || Store.Get(id) is not { } job)
            return;
        Log.Info("Transcode", $"已完成 {job.FileName}");
        Advance(id);
        CompletedLocally?.Invoke(job.Sha256);
    }

    internal void FailLocal(string id, JobStage stage, string error)
    {
        if (Store.FailLocal(id, stage, error))
            Log.Warning("Transcode", $"{Store.Get(id)?.FileName}：{error}");
    }

    /// <summary>Why nothing can be added right now (no archive storage), or null.</summary>
    public string? AddBlockedReason => storages.Archive == null ? "未设置归档存储，无法添加媒体。" : null;

    private StorageSettings Storage => settings.Value.Storage;

    /// <summary>
    /// Clicking a stage icon: Running → pause, Paused → resume, Failed → retry that stage. Not started: Confirm starts the
    /// job, Archive starts (e.g. after the NAS was set up). Others: nothing. A completed job may still need its archive.
    /// </summary>
    public void ToggleStage(string jobId, JobStage stage)
    {
        if (Store.Get(jobId) is not { } job || (job.State == JobState.Completed && stage != JobStage.Archive))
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
            case StageState.NotStarted when stage == JobStage.Confirm:
                Confirm(jobId);
                break;
        }
    }

    /// <summary>A readable copy of the job's source: the original file, another local copy, else the archive in a local folder (not probed).</summary>
    public string? LocateSource(TranscodeJobRecord job) => LocateSource(job.Sha256, job.SourcePath);

    public string? LocateSource(string sha256) => LocateSource(sha256, null);

    private string? LocateSource(string sha256, string? sourcePath) =>
        LocalCopy(sha256, sourcePath) ?? Archives.LocalPath(sha256);

    private static string? LocalCopy(string sha256, string? sourcePath) =>
        new[] { sourcePath, Library.LocalPaths.Find(sha256) }.FirstOrDefault(p => p != null && File.Exists(p));

    /// <summary>Like <see cref="LocateSource(TranscodeJobRecord)"/>, but downloads the archived copy from an object storage if needed.</summary>
    public async Task<string?> LocateOrFetchAsync(TranscodeJobRecord job, IProgress<double>? progress, CancellationToken ct) =>
        LocateSource(job) ?? (Archives.Find(job.Sha256) != null ? await Archives.FetchAsync(job.Sha256, progress, ct) : null);

    /// <summary>The video's length as probed when it was added; null if unknown.</summary>
    public TimeSpan? RecordedDuration(string sha256) =>
        _media.LoadSource(sha256)?.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;

    /// <summary>The video's source bit rate in bit/s as probed when it was added; null if unknown.</summary>
    public long? RecordedBitRate(string sha256) =>
        _media.LoadSource(sha256)?.BitRate is > 0 and var b ? b : null;

    /// <summary>The video's frame rate as probed when it was added; null if unknown.</summary>
    public (double? Fps, bool Variable) RecordedFrameRate(string sha256) =>
        _media.LoadSource(sha256) is { } s ? (s.FrameRate, s.VariableFrameRate) : (null, false);

    /// <summary>The file as it is (metadata panel, view only).</summary>
    public IReadOnlyList<Playback.MetadataEntry> DescribeFile(string sha256, string? fileName, string? sourcePath = null) =>
        WithPlaces(_media.Describe(sha256, fileName, DescribeMode.Metadata), sha256, sourcePath);

    /// <summary>What 删除属性和个人信息 removes: the file's descriptive tags as ffprobe reads them (name shown, value).</summary>
    public IReadOnlyList<(string Key, string Name, string Value)> FileTagsToDelete(string sha256) =>
        _media.FileTags(sha256).Where(t => !string.IsNullOrWhiteSpace(t.Value))
            .Select(t => (t.Key, MediaInfoStore.TagName(t.Key), t.Value)).ToList();

    /// <summary>删除属性和个人信息: rewrites the file without its descriptive tags (see <see cref="SaveMetadataAsync"/>).</summary>
    public Task<string> DeleteFileTagsAsync(string sha256, IProgress<(double Done, string Text)>? progress = null) =>
        SaveMetadataAsync(sha256, FileTagsToDelete(sha256).ToDictionary(t => $"file:0:{t.Key}", t => (string?)""),
            CancellationToken.None, progress);

    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName = null, bool preview = false) =>
        WithPlaces(_media.Describe(sha256, fileName, preview), sha256, null);

    /// <summary>First rows under 文件: where the file is kept in the archive storage, and the local file while it is still there.</summary>
    private IReadOnlyList<Playback.MetadataEntry> WithPlaces(IReadOnlyList<Playback.MetadataEntry> rows, string sha256, string? sourcePath)
    {
        var header = rows.ToList().FindIndex(e => e.IsHeader && e.Name == "文件");
        if (header < 0)
            return rows;
        var list = rows.ToList();
        var archived = Archives.LocalPath(sha256);
        // The file may be used from the archive itself: then it has one place only.
        if (LocalCopy(sha256, sourcePath) is { } local
            && (archived == null || !string.Equals(Path.GetFullPath(local), Path.GetFullPath(archived), StringComparison.OrdinalIgnoreCase)))
            list.Insert(header + 1, new Playback.MetadataEntry("文件位置", local, Section: list[header].Section, FilePath: local));
        if (Archives.Describe(sha256) is { } where)
            list.Insert(header + 1, new Playback.MetadataEntry("归档位置", where, Section: list[header].Section, FilePath: archived));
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
    /// How a file is replaced: <see cref="Action"/> names it in the log, <see cref="Status"/> in the progress bar while
    /// <see cref="WriteAsync"/> (temp path, progress 0..1) writes the new file, which takes <see cref="WorkShare"/> of the
    /// bar. <see cref="Remeasure"/>: the streams were re-encoded, so bit rates are measured again.
    /// </summary>
    private sealed record Replacement(string Action, string Status, string Extension, IReadOnlyList<MediaField> Applied,
        bool Remeasure, double WorkShare, Func<string, Action<double>, CancellationToken, Task> WriteAsync);

    /// <summary>The file's record, its jobs, the local copy (only if it is the recorded content) and its archive record.</summary>
    private (FileRecord Old, List<TranscodeJobRecord> Jobs, string? Local, FileArchive? Archived) FindFile(string sha256)
    {
        var old = new FileStore(database).Get(sha256) ?? throw new InvalidOperationException("数据库中没有这个文件的记录");
        var jobs = Store.List().Where(j => j.Sha256 == sha256).ToList();
        var local = jobs.Select(j => j.SourcePath).Append(Library.LocalPaths.Find(sha256))
            .FirstOrDefault(p => p != null && File.Exists(p) && new FileInfo(p).Length == old.Size);
        return (old, jobs, local, Archives.Find(sha256));
    }

    /// <summary>
    /// Writes a new version of a file (see <see cref="Replacement"/>) and switches everything over to it: the local copy
    /// (the old one is recycled), the archive (only if it was archived), the database (new hash) and unfinished jobs.
    /// Returns the new hash, or the old one when nothing changed.
    /// </summary>
    private async Task<string> ReplaceFileAsync(string sha256, Func<string, CancellationToken, Task<Replacement?>> prepare,
        CancellationToken cancellationToken, IProgress<(double Done, string Text)>? progress)
    {
        lock (_replacingGate)
        {
            if (!_replacing.Add(sha256))
                throw new InvalidOperationException("正在替换这个文件");
        }
        try
        {
            return await ReplaceFileCoreAsync(sha256, prepare, cancellationToken, progress);
        }
        finally
        {
            lock (_replacingGate)
                _replacing.Remove(sha256);
        }
    }

    /// <summary>Stops whatever is working on the file (archive, bucket upload, a worker) so nothing writes to the old copies while they are swapped.</summary>
    private async Task StopWorkAsync(string sha256)
    {
        var stopped = new List<Task>();
        foreach (var job in Store.List().Where(j => j.Sha256 == sha256 && (!j.IsFinished || j.Stage(JobStage.Archive).State == StageState.Running)))
        {
            foreach (var stage in new[] { JobStage.Archive, JobStage.Bucket })
            {
                if (job.Stage(stage).State == StageState.Running)
                    Store.EndStage(job.Id, stage, StageState.Running, StageState.Paused);
                StageRun? run;
                lock (_runsGate)
                    _runs.TryGetValue((job.Id, stage), out run);
                StopRun(job.Id, stage);
                if (run != null)
                    stopped.Add(run.Stopped.Task);
            }
            if (job.State == JobState.Running && Store.PauseWorkerJob(job.Id) != null)
                QueuePartialPurge(job);
        }
        await Task.WhenAny(Task.WhenAll(stopped), Task.Delay(TimeSpan.FromSeconds(10)));
    }

    private async Task<string> ReplaceFileCoreAsync(string sha256, Func<string, CancellationToken, Task<Replacement?>> prepare,
        CancellationToken cancellationToken, IProgress<(double Done, string Text)>? progress)
    {
        var fileStore = new FileStore(database);
        var (old, jobs, local, archived) = FindFile(sha256);
        var hadOutput = HasOutput(sha256);
        var archiveRecord = archived == null ? null
            : storages.Get(archived.StorageId) ?? throw new InvalidOperationException("归档存储已删除");
        var fetched = false;
        string source;
        if (local != null)
            source = local;
        else if (archived != null)
        {
            source = Archives.LocalPath(sha256)!;
            if (source == null)
            {
                source = await Archives.FetchAsync(sha256, null, cancellationToken);
                fetched = true;
            }
        }
        else
            throw new InvalidOperationException("本地文件和归档副本都不存在，无法修改");

        if (await prepare(source, cancellationToken) is not { } plan)
            return sha256;
        await StopWorkAsync(sha256);

        var displayName = local != null ? Path.GetFileName(local)
            : jobs.Select(j => j.FileName).FirstOrDefault(n => Path.GetExtension(n).Length > 0) ?? Path.GetFileName(archived!.Key);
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
            var work = Storage.EffectiveWorkingDirectory;
            Directory.CreateDirectory(work);
            temp = Path.Combine(work, $"{Guid.NewGuid():N}.part");
        }

        string? newKey = null, movedLocal = null, reprobePath = null, trash = null;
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
            if (archived != null && archiveRecord != null)
            {
                newKey = Path.ChangeExtension(archived.Key, plan.Extension);
                using var client = StorageFactory(archiveRecord);
                // The old archive is kept in the trash folder until the new output exists; a failure below moves it back.
                var trashKey = ArchiveAccess.FullKey(archiveRecord, $".replaced/{sha256}{Path.GetExtension(archived.Key)}");
                await client.MoveAsync(archived.Key, trashKey, cancellationToken);
                trash = trashKey;
                await client.PutFileAsync(temp, newKey, newSha, (done, total, _) =>
                    progress?.Report((remuxShare + hashShare + (1 - remuxShare - hashShare) * done / Math.Max(1, total), "正在保存到归档")),
                    cancellationToken);
            }
            var inPlace = local != null && string.Equals(localTarget, local, StringComparison.OrdinalIgnoreCase);
            if (local != null && !inPlace)
            {
                File.Move(temp, localTarget!);
                movedLocal = localTarget;
            }
            FileRekey.Run(database, sha256, record, localTarget, newFileName, plan.Applied, newKey);
            committed = true;
            NotifyRekeyed(sha256, newSha);
            if (trash != null)
                _purge.Add(archived!.StorageId, trash, false, "trash", DateTimeOffset.UtcNow.AddDays(30), afterOutputOf: newSha);

            // Committed: now the old copies go. The user's local file is only ever recycled.
            if (local != null)
            {
                RecycleFile(local);
                if (inPlace)
                    File.Move(temp, localTarget!);
                Library.LocalPaths.Remember(newSha, localTarget!);
            }
            else if (archived != null && Archives.LocalPath(newSha) == null)
            {
                // Object storage: keep the new content as the working-directory copy a later fetch would reuse.
                reprobePath = Path.Combine(Storage.EffectiveWorkingDirectory, "archive", newSha + Path.GetExtension(newKey!));
                Directory.CreateDirectory(Path.GetDirectoryName(reprobePath)!);
                File.Move(temp, reprobePath, overwrite: true);
            }
            else
                Archive.TryDelete(temp);
            if (fetched)
                Archive.TryDelete(source);
            Log.Info("Metadata", $"已{plan.Action}：{newFileName}（SHA-256 {sha256[..12]}… → {newSha[..12]}…）");

            // Stream copies keep every packet's size, so the frame data carries over to the new hash.
            if (!plan.Remeasure)
                PacketSizeStore.Default.TryCopy(sha256, newSha);
            await ReprobeAsync(newSha, localTarget ?? reprobePath ?? Archives.LocalPath(newSha) ?? source, plan.Remeasure, cancellationToken);
            foreach (var job in jobs.Where(j => j.State != JobState.Completed))
            {
                try
                {
                    // Manual CRFs (encode page) survive the re-plan.
                    Store.SetPlan(job.Id, job.Preset, KeepCrfs(job.Plan, CreatePlan(newSha, settings.Value.FindPreset(job.Preset))));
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
            // The old source copies in the distribution storage are obsolete.
            foreach (var storageId in jobs.Select(j => j.SourceStorageId).OfType<string>().Distinct())
                await DeleteSourceAsync(sha256, storageId);
            // A file that had an output gets a new one from the new content.
            if (hadOutput && Store.FindActive(newSha) == null)
            {
                try
                {
                    var preset = settings.Value.FindPreset(jobs.OrderBy(j => j.CreatedAt).LastOrDefault()?.Preset);
                    AddRecorded(newSha, localTarget, preset, confirm: false);
                }
                catch (InvalidOperationException e)
                {
                    Log.Warning("Metadata", $"未能为新文件重新排入转码：{e.Message}");
                }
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
                if (trash != null && newKey != null && archived != null && archiveRecord != null)
                {
                    // Delete the new copy, then put the old archive back where it was.
                    try
                    {
                        using var client = StorageFactory(archiveRecord);
                        await client.DeleteAsync(newKey, CancellationToken.None);
                        await client.MoveAsync(trash, archived.Key, CancellationToken.None);
                    }
                    catch (Exception e)
                    {
                        Log.Warning("Metadata", $"未能恢复旧归档（{trash} → {archived.Key}）：{e.Message}");
                    }
                }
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
            if (analysis.VideoPackets is { } packets)
            {
                try
                {
                    PacketSizeStore.Default.Save(sha256, packets);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warning("Metadata", $"未能保存帧大小：{e.Message}");
                }
            }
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
        if (AddBlockedReason is { } blocked)
        {
            Log.Warning("Transcode", $"Not added, {blocked} {path}");
            return null;
        }
        var sha256 = await files.EnsureRecordedAsync(path);
        if (sha256 == null)
        {
            Log.Warning("Transcode", $"Not added, not a readable video: {path}");
            return null;
        }
        if (Archives.ShaOf(path) == null)
            Library.LocalPaths.Seen(sha256, path);
        try
        {
            var id = await Task.Run(() => Finished(sha256) ?? AddRecorded(sha256, path, preset, confirm));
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

    private readonly object _addGate = new();

    /// <summary>Raised (old sha, new sha) after a content replace moved the file's records to the new sha.</summary>
    public event Action<string, string>? FileRekeyed;

    private void NotifyRekeyed(string oldSha, string newSha)
    {
        try
        {
            FileRekeyed?.Invoke(oldSha, newSha);
        }
        catch (Exception e)
        {
            Log.Warning("Transcode", $"A file-replaced listener failed: {e.Message}");
        }
    }

    /// <summary>An encode of the file (sha) is queued or running and will be set as its transcode.</summary>
    internal Func<string, bool> EncodeWanted { get; set; } = _ => false;

    /// <summary>The job of a file that is done and for which nothing new was asked: giving the file again changes nothing.</summary>
    private string? Finished(string sha256)
    {
        if (Latest(sha256) is not { State: JobState.Completed } job || Store.CurrentOutput(sha256) == null || EncodeWanted(sha256))
            return null;
        Log.Info("Transcode", $"Already transcoded: {job.FileName}");
        return job.Id;
    }

    /// <summary>The file's active job, else its newest one.</summary>
    private TranscodeJobRecord? Latest(string sha256) =>
        Store.FindActive(sha256) ?? Store.List().FirstOrDefault(j => j.Sha256 == sha256);

    /// <summary>The name a file came with: the archive may hold it under another one (未分类 uses its id).</summary>
    public string FileNameOf(string path)
    {
        if (Archives.ShaOf(path) is not { } sha256)
            return Path.GetFileName(path);
        var known = Latest(sha256)?.FileName;
        if (string.IsNullOrEmpty(known) || known == sha256)
            known = Path.GetFileName(Library.LocalPaths.Find(sha256));
        return string.IsNullOrEmpty(known) ? Path.GetFileName(path) : known;
    }

    /// <summary>
    /// Adds a recorded file. One already in the list is not added twice: an active job stays as it is, an ended one
    /// is used again (a completed one with a new plan).
    /// </summary>
    public string AddRecorded(string sha256, string? path, TranscodePreset preset, bool confirm)
    {
        if (AddBlockedReason is { } blocked)
            throw new InvalidOperationException(blocked);
        path ??= Library.LocalPaths.Find(sha256);
        // The archived copy is not the user's file: without one of those the archive is read anyway.
        var own = path != null && Archives.ShaOf(path) != null ? null : path;
        if (Store.FindActive(sha256) is { } existing)
        {
            Log.Info("Transcode", $"Already in the transcode list: {existing.FileName}");
            if (confirm && existing.Stage(JobStage.Confirm).State != StageState.Done)
                Confirm(existing.Id);
            return existing.Id;
        }
        string id, name;
        lock (_addGate)
        {
            // Check and insert together: two callers for one file (import window, MCP) must not both add a job.
            if (Store.FindActive(sha256) is { } raced)
                return raced.Id;
            if (Latest(sha256) is { } ended)
            {
                (id, name) = (ended.Id, ended.FileName);
                if (ended.State == JobState.Completed)
                {
                    Store.Reopen(id, preset.Name, CreatePlan(sha256, preset));
                    if (Archives.Find(sha256) == null)
                        Store.ResetStages(id, JobStage.Archive);
                }
                else if (ended.Preset != preset.Name)
                    Store.SetPlan(id, preset.Name, CreatePlan(sha256, preset));
                if (own != null && (ended.SourcePath == null || !File.Exists(ended.SourcePath)))
                    Store.SetSource(id, own, name);
                // As after adding: it waits for 开始.
                Store.SetState(id, JobState.Pending);
                Store.ResetStages(id, JobStage.Confirm, JobStage.Transcode, JobStage.Process);
                Log.Info("Transcode", $"Back in the transcode list: {name}");
            }
            else
            {
                var plan = CreatePlan(sha256, preset);
                id = Guid.CreateVersion7().ToString();
                name = path != null ? FileNameOf(path) : sha256;
                Store.Add(id, sha256, name, own, preset.Name, plan, JobState.Pending);
                Log.Info("Transcode", $"Added {name} with preset {preset.Name}");
            }
        }
        // Nothing is archived or uploaded until 开始: edits (repair, cut, settings, covers) stay on this computer.
        if (confirm)
            Confirm(id);
        return id;
    }

    public string CreatePlan(string sha256, TranscodePreset preset)
    {
        var source = _media.LoadSource(sha256) ?? throw new InvalidOperationException("没有视频信息");
        return JsonSerializer.Serialize(TranscodePlanner.Plan(source, preset, settings.Value.Audio), ProtocolJson.Options);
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

    /// <summary>Confirmed (开始): only then may the file leave this computer (archive, bucket).</summary>
    private bool IsConfirmed(string id) => Store.Get(id)?.Stage(JobStage.Confirm).State == StageState.Done;

    /// <summary>Raised with the file's hash when a video was made for it in 未分类.</summary>
    public event Action<string>? AddedToUnsorted;

    internal void NotifyUnsorted(string sha256) => AddedToUnsorted?.Invoke(sha256);

    /// <summary>
    /// What is in 未分类 or in no library stays on this computer: the upload of this stage waits until the file is filed
    /// (<see cref="StartFiled"/>). True when it has to wait.
    /// </summary>
    private bool StaysLocal(string id, JobStage stage)
    {
        if (Store.Get(id) is not { } job || job.State == JobState.Completed || _libraries.IsFiled(job.Sha256))
            return false;
        // It must be somewhere to be filed from.
        if (_libraries.EnsureUnsorted(job.Sha256, job.FileName))
            NotifyUnsorted(job.Sha256);
        bool running;
        lock (_runsGate)
            running = _runs.TryGetValue((id, stage), out var run) && run.Wanted;
        // An upload that is under way ends.
        if (!running && job.Stage(stage).State is not (StageState.NotStarted or StageState.Done))
            Store.ResetStages(id, stage);
        return true;
    }

    /// <summary>The job is started and has nothing left to do but uploads that wait for the file to be in a library.</summary>
    /// <param name="filed"><see cref="LibraryStore.FiledFiles"/></param>
    public bool WaitsForLibrary(TranscodeJobRecord job, IReadOnlySet<string> filed) =>
        !filed.Contains(job.Sha256) && job.State is JobState.Archiving or JobState.Queued
        && job.Stage(JobStage.Confirm).State == StageState.Done
        && !job.Stages.Any(s => s.State is StageState.Running or StageState.Paused)
        && (!GpuOnly() || job.Stage(JobStage.Transcode).State == StageState.Done);

    /// <summary>After the libraries changed: what waited for its file to be in a library goes on.</summary>
    public void StartFiled()
    {
        var filed = _libraries.FiledFiles();
        foreach (var job in Store.List())
        {
            try
            {
                if (filed.Contains(job.Sha256))
                    StartWaiting(job);
                else if (job.State == JobState.Failed
                         && job.Stages.FirstOrDefault(s => s is { State: StageState.Failed, Error: StreamingTarget.Missing }) is { } missing)
                {
                    // 未分类 has no location to miss: it waits like the others.
                    Store.ResetStages(job.Id, missing.Stage);
                    Store.Reopen(job.Id);
                    Advance(job.Id);
                }
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                Log.Warning("Transcode", $"Could not go on with {job.FileName}: {e.Message}");
            }
        }
    }

    /// <summary>Starts the uploads of a started job that have not begun.</summary>
    internal void StartWaiting(TranscodeJobRecord job)
    {
        if (job.IsFinished || job.State == JobState.Running || job.Stage(JobStage.Confirm).State != StageState.Done)
            return;
        var archive = job.Stage(JobStage.Archive).State == StageState.NotStarted;
        var bucket = !GpuOnly() && job.Stage(JobStage.Bucket).State == StageState.NotStarted;
        if (archive)
            StartArchive(job.Id, report: false);
        if (bucket)
            StartBucket(job.Id, report: false);
        if (archive || bucket)
            Advance(job.Id);
    }

    /// <summary>Starts the archive copy if the job is confirmed, an archive storage is set and the stage is not already running or done.</summary>
    private void StartArchive(string id, bool report)
    {
        if (!IsConfirmed(id))
            return;
        if (storages.Archive is not { } archive)
        {
            if (report)
                Store.SetStage(id, new StageRecord(JobStage.Archive, StageState.Failed, Error: "未设置归档存储（设置 › 存储）"));
            return;
        }
        if (archive.IsObject && StaysLocal(id, JobStage.Archive))
            return;
        RunStage(id, JobStage.Archive, (job, finished) =>
        {
            var key = Archives.Find(job.Sha256)?.Key ?? Archives.InitialKey(archive, job.Sha256, job.FileName);
            return new ArchiveTask(Store, new FileStore(database), job, StorageFactory(archive), archive, key, FindLocal(job), finished);
        });
    }

    /// <summary>
    /// Distribution stage. An object-storage archive is read by the workers directly, so the stage is Done once the archive
    /// is (Advance calls this again then). A local archive is uploaded to the file's streaming storage as source/&lt;sha&gt;.
    /// </summary>
    private void StartBucket(string id, bool report)
    {
        if (!IsConfirmed(id) || GpuOnly())
            return;
        if (storages.Archive is { IsObject: true })
        {
            if (Store.Get(id) is { } current && current.State != JobState.Completed &&
                current.Stage(JobStage.Archive).State == StageState.Done && current.Stage(JobStage.Bucket).State != StageState.Done)
            {
                Store.SetSourceStorage(id, null);
                Store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Done, 100, Total: current.SourceSize));
            }
            return;
        }
        if (Store.Get(id) is not { } staged || StaysLocal(id, JobStage.Bucket))
            return;
        if (StreamingTarget.Resolve(storages, _libraries, staged.Sha256) is not { } streaming)
        {
            if (report)
                Store.SetStage(id, new StageRecord(JobStage.Bucket, StageState.Failed, Error: StreamingTarget.Missing));
            return;
        }
        RunStage(id, JobStage.Bucket, (job, finished) =>
            new UploadSourceTask(Store, job, StorageFactory(streaming), streaming.Id, Archives.LocalPath(job.Sha256), FindLocal(job), finished));
    }

    /// <summary>
    /// Sets the stage Running and runs its task as soon as an earlier (paused or canceled) task of the same stage has
    /// stopped, so two never write the same .part file. Nothing happens if one is already going.
    /// </summary>
    private void RunStage(string id, JobStage stage, Func<TranscodeJobRecord, Action, StageTask> create)
    {
        var key = (id, stage);
        if (Store.Get(id) is not { } job || (job.State == JobState.Completed && stage != JobStage.Archive))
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
                {
                    await previous.Stopped.Task;
                    // Its end may have reset the stage that now belongs to this run.
                    if (run.Wanted)
                        Store.EndStage(id, stage, StageState.NotStarted, StageState.Running);
                }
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
            if (Store.Get(id) is { } job && job.Stage(JobStage.Archive).State == StageState.Done)
                ArchiveCompleted?.Invoke(job.Sha256);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Log.Warning("Transcode", $"Could not update job {id}: {e.Message}");
        }
    }

    /// <summary>
    /// Settles the state of a job no worker has (the dispatcher only claims Queued). Pending: not confirmed, or Transcode /
    /// Process paused. Archiving: confirmed, waiting for the bucket (or for the file to be in a library). Queued: confirmed and in the bucket. Failed: confirmed
    /// but the bucket upload failed. With <see cref="GpuOnly"/> a confirmed job stays Archiving until its output is uploaded. Archive does not hold anything back. Also deletes the app's working copy once the
    /// archive and the bucket both have the file.
    /// </summary>
    public void Advance(string id)
    {
        if (Store.Get(id) is { State: JobState.Completed } completed)
        {
            if (completed.Stage(JobStage.Archive).State == StageState.Done)
                DeleteWorkingCopy(completed);
            return;
        }
        // An object-storage archive doubles as the source: the bucket stage completes with the archive.
        if (storages.Archive is { IsObject: true } && Store.Get(id) is { State: JobState.Pending or JobState.Archiving or JobState.Queued } before &&
            before.Stage(JobStage.Archive).State == StageState.Done && before.Stage(JobStage.Bucket).State == StageState.NotStarted &&
            before.Stage(JobStage.Confirm).State == StageState.Done)
            StartBucket(id, report: false);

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
            else if (GpuOnly())
                Store.MoveTo(id, JobState.Archiving);
            else if (bucket.State == StageState.Done)
                Store.MoveTo(id, JobState.Queued);
            else if (bucket.State == StageState.Failed)
                Store.MoveTo(id, JobState.Failed, bucket.Error ?? "上传分发桶失败");
            else
                Store.MoveTo(id, JobState.Archiving);
        }

        // Encoding on this computer still needs it.
        if (!GpuOnly() && job.Stage(JobStage.Archive).State == StageState.Done && job.Stage(JobStage.Bucket).State == StageState.Done)
            DeleteWorkingCopy(job);
    }

    /// <summary>The app's own copy (in the working directory) goes once the archive and the source storage have the file; the user's own files never.</summary>
    private void DeleteWorkingCopy(TranscodeJobRecord job)
    {
        if (Archives.Find(job.Sha256) == null)
            return;
        var work = Storage.EffectiveWorkingDirectory;
        if (FindLocal(job) is { } local && Archive.IsInside(local, work))
        {
            Archive.TryDelete(local);
            Log.Info("Archive", $"Deleted working copy {local}");
        }
    }

    /// <summary>
    /// Starts what confirmed unfinished jobs are waiting for: the archive copy (when an archive root is set) and the
    /// bucket upload, and restarts stages left Running by a previous session. Unconfirmed jobs are not archived or
    /// uploaded: a stage left Running from before goes back to not started. Called at startup and after storage settings
    /// change. Never retries Failed or Paused stages, but see <see cref="RestartArchives"/>.
    /// </summary>
    public void StartPendingWork()
    {
        ApplyTransferSettings();
        RestartArchives();
        if (GpuOnly())
            LeaveBucket();
        foreach (var job in Store.List().Where(j => !j.IsFinished && j.State != JobState.Running))
        {
            if (job.Stage(JobStage.Confirm).State != StageState.Done)
            {
                foreach (var stage in new[] { JobStage.Archive, JobStage.Bucket })
                    if (job.Stage(stage).State == StageState.Running)
                        Store.EndStage(job.Id, stage, StageState.Running, StageState.NotStarted);
                Advance(job.Id);
                continue;
            }
            if (job.Stage(JobStage.Archive).State is StageState.NotStarted or StageState.Running)
                StartArchive(job.Id, report: false);
            if (job.Stage(JobStage.Bucket).State is StageState.NotStarted or StageState.Running)
                StartBucket(job.Id, report: false);
            Advance(job.Id);
        }
    }

    /// <summary>The archive storage the copies were started for; "" = none started yet in this session.</summary>
    private string? _archiveId = "";

    /// <summary>
    /// Only finished copies are tied to a storage. At startup and when another storage became the archive, every copy that
    /// is waiting, running or failed starts over with the current one. Jobs that are completed meanwhile are included.
    /// </summary>
    private void RestartArchives()
    {
        var current = storages.Archive?.Id;
        if (Interlocked.Exchange(ref _archiveId, current) == current)
            return;
        foreach (var job in Store.List())
        {
            if (job.State == JobState.Canceled || job.Stage(JobStage.Confirm).State != StageState.Done)
                continue;
            var state = job.Stage(JobStage.Archive).State;
            if (state is not (StageState.Running or StageState.Failed))
                continue;
            if (Store.EndStage(job.Id, JobStage.Archive, state, StageState.NotStarted))
                StopRun(job.Id, JobStage.Archive);
            StartArchive(job.Id, report: false);
        }
    }

    /// <summary>GPU only: uploads of sources for a worker stop and jobs that failed only on that go on.</summary>
    private void LeaveBucket()
    {
        foreach (var job in Store.List())
        {
            if (job.Stage(JobStage.Confirm).State != StageState.Done)
                continue;
            var bucket = job.Stage(JobStage.Bucket).State;
            if (job.State == JobState.Failed && bucket == StageState.Failed)
            {
                Store.ResetStages(job.Id, JobStage.Bucket);
                Store.Reopen(job.Id);
            }
            else if (!job.IsFinished && bucket == StageState.Running
                     && Store.EndStage(job.Id, JobStage.Bucket, StageState.Running, StageState.NotStarted))
                StopRun(job.Id, JobStage.Bucket);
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
                if (Store.PauseWorkerJob(job.Id) != null)
                    QueuePartialPurge(job);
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
                Retried?.Invoke(job.Id);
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
        if (GpuOnly())
            Confirmed?.Invoke();  // encodes it again
    }

    /// <summary>
    /// 开始: the settings and edits are final. Instant: Confirm is Done and the job is queued for workers as soon as the
    /// source is in the bucket. Archiving and the upload start now (never before); archiving is not waited for. On a paused job (Transcode /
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
        Confirmed?.Invoke();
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
        QueuePartialPurge(job);
        StopRun(id, JobStage.Archive);
        StopRun(id, JobStage.Bucket);
        if (bucketUsed)
        {
            Store.ResetStages(id, JobStage.Bucket);
            _ = DeleteSourceAsync(job.Sha256, job.SourceStorageId);
        }
    }

    private bool HasOutput(string sha256)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM File WHERE Sha256 = $sha AND OutputId IS NOT NULL";
        command.Parameters.AddWithValue("$sha", sha256);
        return command.ExecuteScalar() != null;
    }

    /// <summary>Stops whatever runs for the file and takes all its jobs off the list.</summary>
    internal async Task DeleteJobsAsync(string sha256)
    {
        await StopWorkAsync(sha256);
        var jobs = Store.List().Where(j => j.Sha256 == sha256).ToList();
        foreach (var job in jobs)
        {
            Cancel(job.Id);
            Store.Delete(job.Id);
        }
    }

    /// <summary>Deletes source/&lt;sha256&gt; from the storage that holds it, unless another job still needs it. Never throws.
    /// With <see cref="GpuOnly"/> sources are neither uploaded nor deleted from here.</summary>
    public async Task DeleteSourceAsync(string sha256, string? storageId)
    {
        try
        {
            if (GpuOnly() || storageId == null || Store.FindActive(sha256) != null || storages.Get(storageId) is not { } record)
                return;
            using var client = StorageFactory(record);
            await client.DeleteAsync(StorageKeys.Source(sha256), CancellationToken.None);
            Log.Info("Transcode", $"Deleted source/{sha256[..12]}… from {record.Name}");
        }
        catch (Exception e)
        {
            Log.Warning("Transcode", $"Could not delete source/{sha256} from its storage: {e.Message}");
        }
    }

    /// <summary>Compatibility for callers that only know the hash: uses the storage recorded on the file's latest job that has one.</summary>
    public Task DeleteSourceAsync(string sha256) =>
        DeleteSourceAsync(sha256, Store.List().LastOrDefault(j => j.Sha256 == sha256 && j.SourceStorageId != null)?.SourceStorageId);
}
