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

    public IReadOnlyList<Playback.MetadataEntry> Describe(string sha256, string? fileName = null, bool preview = false) =>
        _media.Describe(sha256, fileName, preview);

    /// <summary>Stores a metadata edit (null = back to the probed value). Applied when shown and when published.</summary>
    public void SetMetadata(string sha256, string key, string? value)
    {
        new MediaEditStore(database).Set(sha256, MediaField.Parse(key), value);
        Log.Info("Metadata", $"{key} of {sha256[..12]}… = {value ?? "(原值)"}");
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
