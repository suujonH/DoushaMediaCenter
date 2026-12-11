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

    public TranscodeStore Store { get; } = new(database);

    public JsonSettings<PipelineSettings> Settings => settings;

    /// <summary>A readable copy of the job's source: the original file, another local copy, else the NAS archive.</summary>
    public string? LocateSource(TranscodeJobRecord job)
    {
        var root = settings.Value.Storage.ArchiveRoot?.Trim();
        var archived = string.IsNullOrEmpty(root) ? null : Archive.FullPath(root, job.Sha256, job.FileName);
        return new[] { job.SourcePath, Library.LocalPaths.Find(job.Sha256), archived }
            .FirstOrDefault(p => p != null && File.Exists(p));
    }

    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName, DescribeMode mode,
        IReadOnlyDictionary<string, string?> pending) =>
        _media.Describe(sha256, fileName, mode, pending.ToDictionary(p => MediaField.Parse(p.Key), p => p.Value));

    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName = null, bool preview = false) =>
        _media.Describe(sha256, fileName, preview);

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
    public async Task<string> SaveMetadataAsync(string sha256, IReadOnlyDictionary<string, string?> changes, CancellationToken cancellationToken = default)
    {
        var fileStore = new FileStore(database);
        var old = fileStore.Get(sha256) ?? throw new InvalidOperationException("数据库中没有这个文件的记录");
        var jobs = Store.List().Where(j => j.Sha256 == sha256).ToList();
        if (jobs.Any(j => j.State is JobState.Archiving or JobState.Running))
            throw new InvalidOperationException("文件正在确认编码或转码，请先取消或等待结束");

        // The local copy must be the very content that was recorded; otherwise only the archive is used.
        var local = jobs.Select(j => j.SourcePath).Append(Library.LocalPaths.Find(sha256))
            .FirstOrDefault(p => p != null && File.Exists(p) && new FileInfo(p).Length == old.Size);
        var root = settings.Value.Storage.ArchiveRoot?.Trim();
        var archived = string.IsNullOrEmpty(root)
            ? null
            : jobs.Select(j => j.FileName).Append(local is null ? null : Path.GetFileName(local))
                .Where(n => !string.IsNullOrEmpty(n)).Select(n => Archive.FullPath(root, sha256, n!)).Distinct()
                .FirstOrDefault(File.Exists);
        var source = local ?? archived
            ?? throw new InvalidOperationException("本地文件和 NAS 归档副本都不存在，无法写入元数据");

        var plan = await MetadataRewriter.PlanAsync(source, changes, cancellationToken);
        if (plan.Applied.Count == 0)
        {
            Log.Info("Metadata", $"{sha256[..12]}…: 没有需要写入文件的修改");
            return sha256;
        }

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
            Log.Info("Metadata", $"正在写入元数据：{displayName}");
            await MetadataRewriter.RemuxAsync(source, temp, plan, cancellationToken);
            var newSha = await Archive.HashAsync(temp, (_, _, _) => { }, cancellationToken);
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
                await Archive.CopyVerifiedAsync(temp, newArchive, newSha, (_, _, _) => { }, cancellationToken);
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
            Log.Info("Metadata", $"已写入元数据：{newFileName}（SHA-256 {sha256[..12]}… → {newSha[..12]}…）");

            await ReprobeAsync(newSha, localTarget ?? newArchive ?? source, cancellationToken);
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
    private async Task ReprobeAsync(string sha256, string path, CancellationToken cancellationToken)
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
        var confirmNow = confirm ?? settings.Value.ConfirmOnAdd;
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

    private readonly Dictionary<string, ConfirmGroup> _confirming = [];

    /// <summary>
    /// 确认编码: archive to the NAS and upload to the distribution bucket (a task group in the task center), then
    /// queue for workers. Also used to retry: the archive step is skipped when the NAS copy exists, and the upload
    /// reads the NAS copy when the local file is gone.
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
        ConfirmGroup group;
        try
        {
            if (!settings.Value.Storage.Distribution.IsConfigured)
                throw new InvalidOperationException("未设置 S3 分发桶（设置 › 存储）");
            if (string.IsNullOrWhiteSpace(settings.Value.Storage.ArchiveRoot))
                throw new InvalidOperationException("未设置 NAS 归档目录（设置 › 存储）");
            group = new ConfirmGroup(job, settings.Value, Store);
        }
        catch (InvalidOperationException e)
        {
            Store.SetState(id, JobState.Failed, e.Message);
            return;
        }

        Store.SetState(id, JobState.Archiving);
        lock (_confirming)
            _confirming[id] = group;
        tasks.Enqueue(group);
        _ = group.Completion.ContinueWith(t =>
        {
            lock (_confirming)
                _confirming.Remove(id);
            if (t.Result == TaskState.Completed)
                return;
            // Only a job still archiving is changed: a cancel from the list has already set its state.
            var current = Store.Get(id);
            if (current is { State: JobState.Archiving })
                Store.SetState(id, t.Result == TaskState.Failed ? JobState.Failed : JobState.Canceled,
                    t.Result == TaskState.Failed ? group.Error ?? "确认编码失败" : null);
            else if (current is { State: JobState.Canceled })
                _ = DeleteSourceAsync(current.Sha256);  // the upload may have finished before the cancel
        }, TaskScheduler.Default);
    }

    /// <summary>Retries a failed or canceled job (or confirms a pending one).</summary>
    public void Retry(string id) => Confirm(id);

    /// <summary>Stops a job wherever it is; a worker running it is told by a 409 on its next report.</summary>
    public void Cancel(string id)
    {
        if (Store.Get(id) is not { IsFinished: false } job)
            return;
        ConfirmGroup? group;
        lock (_confirming)
            _confirming.TryGetValue(id, out group);
        Store.SetState(id, JobState.Canceled);
        group?.Cancel();
        if (job.State is JobState.Queued or JobState.Running)
            _ = DeleteSourceAsync(job.Sha256);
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
            if (Store.FindActive(sha256) is { State: JobState.Archiving or JobState.Queued or JobState.Running })
                return;
            using var s3 = new S3Storage(settings.Value.Storage.Distribution);
            await s3.DeleteAsync(S3Storage.SourceKey(sha256), CancellationToken.None);
            Log.Info("Transcode", $"Deleted source/{sha256[..12]}… from the distribution bucket");
        }
        catch (Exception e)
        {
            Log.Warning("Transcode", $"Could not delete source/{sha256} from the distribution bucket: {e.Message}");
        }
    }
}
