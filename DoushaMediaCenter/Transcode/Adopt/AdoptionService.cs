using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Tasks;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <param name="ProbePlan">The plan the whole-file encode was made with (segment length, audio and subtitle renditions come from the job's plan).</param>
public sealed record AdoptRequest(string Sha256, string SourcePath, string FileName, TranscodePlan ProbePlan, VideoRung Rung, QualityKey Key);

/// <summary>
/// Sets a kept whole-file local encode as the output of a file: packages it locally (Worker layout), queues a Pending
/// transcode job at the same CRF for a Worker's CPU, and once the user starts it uploads the package to the
/// media's streaming storage so the file plays before the Worker's result arrives.
/// </summary>
public sealed partial class AdoptionService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);

    private readonly ResourceDatabase _database;
    private readonly LibraryStore _library;
    private readonly StorageStore _storages;
    private readonly TaskCenter _tasks;
    private readonly QualityStore _quality;
    private readonly string _root;
    private readonly object _gate = new();
    // Files whose AdoptCore is running: a second call for the same sha must not race it into a duplicate job.
    private readonly HashSet<string> _adopting = [];
    // Live packaging / upload tasks by sha (and uploads by setting id), so Check never queues an upload twice and a content
    // replace can cancel them.
    private readonly object _workGate = new();
    private readonly Dictionary<string, List<TrackedTask>> _work = [];
    private readonly Dictionary<string, AdoptUploadTask> _uploads = [];
    private Timer? _timer;
    private bool _running;
    private bool _again;

    public AdoptionService(ResourceDatabase database, TranscodeService transcode, LibraryStore library, StorageStore storages,
        PurgeStore purge, TaskCenter tasks, QualityStore? quality = null, string? root = null)
    {
        _database = database;
        Transcode = transcode;
        Transcode.Retried += PackageAgain;
        _library = library;
        _storages = storages;
        Purge = purge;
        _tasks = tasks;
        _quality = quality ?? QualityStore.Default;
        Transcode.EncodeWanted = sha => _quality.Pending.WantedOf(sha) != null;
        _root = root ?? Path.Combine(AppContext.BaseDirectory, "cache", "adopted");
        Store = new AdoptionStore(database);
        Store.Changed += () => Changed?.Invoke();
        Encode = EncodeInTaskAsync;
    }

    public AdoptionStore Store { get; }

    /// <summary>Raised when any adopted encode changed (forwards <see cref="AdoptionStore.Changed"/>).</summary>
    public event Action? Changed;

    internal TranscodeService Transcode { get; }

    internal PurgeStore Purge { get; }

    /// <summary>Sets the kept whole-file encode as the file's transcode result (the import window's 设置).</summary>
    public Task AdoptAsync(AdoptRequest request) => Task.Run(() => AdoptCore(request));

    private void AdoptCore(AdoptRequest request)
    {
        var sha = request.Sha256;
        lock (_adopting)
        {
            if (!_adopting.Add(sha))
                throw new InvalidOperationException("上一次设置还在处理中");
        }
        try
        {
            AdoptLocked(request);
        }
        finally
        {
            lock (_adopting)
                _adopting.Remove(sha);
        }
    }

    private void AdoptLocked(AdoptRequest request)
    {
        var sha = request.Sha256;
        if (Transcode.AddBlockedReason is { } blocked)
            throw new InvalidOperationException(blocked);
        if (!_quality.HasEncode(request.Key))
            throw new InvalidOperationException("没有保留整片编码结果，请重新转码整片");
        var existing = Store.Get(sha);
        if (existing?.State is AdoptionState.Packaging or AdoptionState.Uploading)
            throw new InvalidOperationException("上一次设置还在处理中");

        if (Transcode.Archives.ShaOf(request.SourcePath) == null)
            Library.LocalPaths.Seen(sha, request.SourcePath);
        var jobId = Transcode.AddRecorded(sha, request.SourcePath, Transcode.Settings.Value.FindPreset(null), confirm: false);
        // The Worker encodes the source again on its CPU at the CRF of this encode; the other rungs of the codec move with it.
        if (PlanCrf.Read(Transcode.Store.Get(jobId)!.Plan) is { } plan)
            Transcode.SetVideoCrfs(jobId, PlanCrf.Shift(plan.Video, plan.Video.ToDictionary(v => v.Id, v => v.Crf),
                request.Rung.Id, request.Key.Crf, sameCodec: true), request.Rung.Fps,
                new Dictionary<string, int> { [request.Rung.Id] = request.Rung.MaxKbps });
        var job = Transcode.Store.Get(jobId)!;

        if (existing != null)
            DeleteDirectory(existing.PackagePath);
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var record = new AdoptionRecord(sha, id, jobId, request.Key.Quality, request.Rung,
            request.ProbePlan.SegmentSeconds, request.Key.Crf, request.Key.Encoder, _quality.EncodePathOf(request.Key),
            Path.Combine(_root, sha, id), AdoptionState.Packaging, null, null, now, now);
        Store.Put(record);

        if (_library.EnsureUnsorted(sha, job.FileName))
            Transcode.NotifyUnsorted(sha);
        StartPackaging(record);
        RequestCheck();
        Log.Info("Adopt", $"设置本机转码 {job.FileName}：CRF {QualityProbe.CrfText(record.Crf)} {record.Encoder}");
    }

    /// <summary>Deletes the other kept whole-file encodes of every file that has a setting; files without one keep theirs.</summary>
    public int DropOtherEncodes(IEnumerable<string> sha256s)
    {
        var total = 0;
        foreach (var sha in sha256s)
        {
            try
            {
                if (Store.Get(sha) is { } record)
                    total += _quality.DeleteEncodesExcept(sha, record.EncodePath);
            }
            catch (Exception e) when (e is SqliteException or IOException)
            {
                Log.Warning("Adopt", $"Could not drop other encodes of {sha}: {e.Message}");
            }
        }
        if (total > 0)
            Log.Info("Adopt", $"已删除 {total} 个未设置的整片编码");
        return total;
    }

    /// <summary>
    /// The setting was uploaded: the file's kept whole-file encodes are not needed any more, the set one included. Their
    /// measurements stay.
    /// </summary>
    internal void DropEncodes(AdoptionRecord uploaded)
    {
        if (Store.Get(uploaded.Sha256) is not { State: AdoptionState.Uploaded } record || record.Id != uploaded.Id)
            return;  // set anew meanwhile
        var total = _quality.DeleteEncodes(uploaded.Sha256);
        if (total > 0)
            Log.Info("Adopt", $"已上传，删除本地 {total} 个整片编码");
    }

    /// <summary>Whether the file is listed in the import window, where its encodes are still being compared.</summary>
    internal Func<string, bool> BeingTried { get; set; } = _ => false;

    /// <summary>Deletes the kept whole-file encodes of a file that were only tried: it has no open job and no setting that needs one.</summary>
    internal void DropUnused(string sha256)
    {
        try
        {
            if (BeingTried(sha256) || Transcode.Store.FindActive(sha256) != null
                || Store.Get(sha256) is { State: not (AdoptionState.Uploaded or AdoptionState.Superseded) })
                return;
            var total = _quality.DeleteEncodes(sha256);
            if (total > 0)
                Log.Info("Adopt", $"已删除 {total} 个没有采用的整片编码");
        }
        catch (Exception e) when (e is SqliteException or IOException)
        {
            Log.Warning("Adopt", $"Could not drop unused encodes of {sha256}: {e.Message}");
        }
    }

    /// <summary>The encode is the file's transcode and uploaded already, so it need not be made again.</summary>
    public bool IsUploaded(QualityKey key) =>
        Store.Get(key.Sha256) is { State: AdoptionState.Uploaded } record && record.EncodePath == _quality.EncodePathOf(key);

    /// <summary>Resumes after a restart: packaging starts over, uploads go back to Ready.</summary>
    public void Start() => _ = Task.Run(() =>
    {
        try
        {
            // Nothing runs yet: stages the last session left Running have not begun.
            if (Transcode.GpuOnly())
            {
                foreach (var job in Transcode.Store.List().Where(j => !j.IsFinished && j.State != JobState.Running))
                foreach (var stage in new[] { JobStage.Transcode, JobStage.Process })
                    Transcode.Store.EndStage(job.Id, stage, StageState.Running, StageState.NotStarted);
            }
            foreach (var record in Store.ResetInterrupted())
                StartPackaging(record);
            RequestCheck();
        }
        catch (Exception e)
        {
            Log.Warning("Adopt", $"Resuming adopted encodes failed: {e.Message}");
        }
    });

    /// <summary>Asks for a check of all settings; calls within 2 seconds merge into one.</summary>
    public void RequestCheck()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = new Timer(_ => Fire(), null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (_running)
            {
                _again = true;
                return;
            }
            _running = true;
        }
        try
        {
            CheckNow();
        }
        catch (Exception e)
        {
            Log.Warning("Adopt", $"Checking adopted encodes failed: {e.Message}");
        }
        finally
        {
            Finished();
        }
    }

    private void Finished()
    {
        bool again;
        lock (_gate)
        {
            _running = false;
            again = _again;
            _again = false;
        }
        if (again)
            RequestCheck();
    }

    /// <summary>Raised at the start of each check, which also runs after the libraries changed.</summary>
    internal event Action? Checking;

    /// <summary>One pass: upload the ready packages of started jobs, tidy finished ones.</summary>
    internal void CheckNow()
    {
        Checking?.Invoke();
        foreach (var r in Store.List())
        {
            try
            {
                Check(r);
            }
            catch (Exception e) when (e is SqliteException or IOException or InvalidOperationException)
            {
                Log.Warning("Adopt", $"Checking {r.Sha256} failed: {e.Message}");
            }
        }
        CheckEncodes();
    }

    /// <summary>Replaceable in tests.</summary>
    internal Func<bool> SystemStopping { get; set; } = () => PendingEncodes.SystemStopping;

    /// <summary>The shutdown that interrupted the packaging may be called off; without a restart nothing else would take it up.</summary>
    internal async void PackageAgainUnlessStopped(AdoptionRecord record)
    {
        try
        {
            do
                await Task.Delay(ShutdownGrace);
            while (SystemStopping());
            if (Store.Get(record.Sha256) is { State: AdoptionState.Packaging } current && current.Id == record.Id)
                StartPackaging(current);
        }
        catch (Exception e)
        {
            Log.Warning("Adopt", $"Packaging {record.Sha256} again failed: {e.Message}");
        }
    }

    internal TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(30);

    private void Check(AdoptionRecord r)
    {
        var sha = r.Sha256;

        if (r.State is not (AdoptionState.Uploaded or AdoptionState.Superseded) && r.JobId != null && Transcode.Store.Get(r.JobId) == null)
        {
            Forget(r);
            return;
        }

        if (r.State == AdoptionState.Ready)
        {
            var superseded = (r.JobId != null && Transcode.Store.Get(r.JobId) is { State: JobState.Completed })
                             // Any Worker output (whenever it completed) beats the interim package.
                             // (when only the GPU encodes, the new job replaces it)
                             || (!Transcode.GpuOnly() && Transcode.Store.CurrentOutput(sha) is { } o && !o.Id.StartsWith("adopt-", StringComparison.Ordinal));
            if (superseded)
            {
                if (Store.SetState(sha, r.Id, AdoptionState.Ready, AdoptionState.Superseded))
                    DeleteDirectory(r.PackagePath);
                return;
            }
            // The upload waits for the user's 开始, like the archive, and for the file to be in a library.
            if (r.JobId == null || Transcode.Store.Get(r.JobId) is not { } job || job.Stage(JobStage.Confirm).State != StageState.Done
                || !_library.IsFiled(sha))
                return;
            if (TargetOf(sha) is not { } storage)
            {
                Failed(r, StreamingTarget.Missing);
                return;
            }
            // The task moves Ready -> Uploading itself when it starts, so a canceled queued task leaves nothing to revert.
            var name = job.FileName;
            // Its archive copy may have waited too; a completed job would not start it any more.
            Transcode.StartWaiting(job);
            lock (_workGate)
            {
                if (_uploads.TryGetValue(r.Id, out var queued) && queued.ScheduledState is TaskState.Queued or TaskState.Running)
                    return;
                var task = new AdoptUploadTask(this, r, storage, name);
                _uploads[r.Id] = task;
                Track(sha, task);
                _tasks.Enqueue(task);
            }
            return;
        }

        if (r.State is AdoptionState.Uploaded or AdoptionState.Superseded && Directory.Exists(r.PackagePath))
            DeleteDirectory(r.PackagePath);
    }

    /// <summary>
    /// The job is gone: its setting, the local package, the kept whole-file encodes and the video it put into 未分类 go too.
    /// </summary>
    private void Forget(AdoptionRecord r)
    {
        List<TrackedTask> running;
        lock (_workGate)
            running = _work.GetValueOrDefault(r.Sha256)?.Where(t => t.ScheduledState is TaskState.Queued or TaskState.Running).ToList() ?? [];
        if (running.Count > 0)
        {
            // They still use the package: look again once they have stopped.
            foreach (var task in running)
                task.Cancel();
            RequestCheck();
            return;
        }
        if (!Store.Delete(r.Sha256, r.Id))
            return;
        DeleteDirectory(r.PackagePath);
        _quality.DeleteEncodes(r.Sha256);
        _library.DropUnsorted(r.Sha256);
    }

    /// <summary>VMAF of the kept encode from its whole-file measurement; null when it could not be measured.</summary>
    internal OutputVmaf? MeasuredVmaf(AdoptionRecord record) =>
        _quality.Load(new QualityKey(record.Sha256, record.Quality, record.Crf, record.Encoder)) is { Scope: ProbeScope.Full, VmafRange: { } v }
            ? new OutputVmaf(record.Rung.Id, v.Min, v.Mean, v.Max) : null;

    /// <summary>Where the media's output goes: its own streaming storage, else its library's (as the dispatch server does).</summary>
    internal StorageRecord? TargetOf(string sha256) => StreamingTarget.Resolve(_storages, _library, sha256);

    internal void StartPackaging(AdoptionRecord record)
    {
        var sha = record.Sha256;
        var job = record.JobId != null ? Transcode.Store.Get(record.JobId) : null;
        TranscodePlan? plan;
        try
        {
            plan = PlanCrf.Read(job?.Plan ?? Transcode.CreatePlan(sha, Transcode.Settings.Value.FindPreset(null)));
        }
        catch (InvalidOperationException)
        {
            plan = null;
        }
        if (plan == null)
        {
            Store.SetState(sha, record.Id, AdoptionState.Packaging, AdoptionState.Failed, "无法读取编码计划");
            Failed(record, "无法读取编码计划");
            return;
        }
        var source = Transcode.LocateSource(sha);
        if (source == null)
        {
            Store.SetState(sha, record.Id, AdoptionState.Packaging, AdoptionState.Failed, "找不到源文件");
            Failed(record, "找不到源文件");
            return;
        }
        var input = new PackageInput(sha, record.JobId ?? "", source, record.EncodePath, record.Rung, record.SegmentSeconds,
            plan.Audio, plan.Subtitles, record.PackagePath);
        var task = new AdoptPackageTask(this, record, input, job?.FileName ?? sha);
        lock (_workGate)
        {
            Track(sha, task);
            _tasks.Enqueue(task);
        }
    }

    /// <summary>The live (queued or running) upload task of a setting, if any.</summary>
    internal AdoptUploadTask? UploadTaskOf(string id)
    {
        lock (_workGate)
            return _uploads.TryGetValue(id, out var t) && t.ScheduledState is TaskState.Queued or TaskState.Running ? t : null;
    }

    /// <summary>Remembers a live task of the file (caller holds the work gate); finished ones are dropped.</summary>
    private void Track(string sha, TrackedTask task)
    {
        if (!_work.TryGetValue(sha, out var list))
            _work[sha] = list = [];
        list.RemoveAll(t => t.ScheduledState is not (TaskState.Queued or TaskState.Running));
        list.Add(task);
        foreach (var id in _uploads.Where(u => u.Value.ScheduledState is not (TaskState.Queued or TaskState.Running)).Select(u => u.Key).ToList())
            _uploads.Remove(id);
    }

    /// <summary>
    /// The file's content was replaced (its sha changed): the running or queued packaging / upload of the old content is
    /// canceled and the migrated setting is marked Failed so the user sets it again.
    /// </summary>
    public void OnFileReplaced(string oldSha, string newSha)
    {
        List<TrackedTask> running;
        lock (_workGate)
        {
            running = _work.GetValueOrDefault(oldSha)?.ToList() ?? [];
            _work.Remove(oldSha);
        }
        foreach (var task in running)
            task.Cancel();
        try
        {
            if (Store.Get(newSha) is { State: not (AdoptionState.Uploaded or AdoptionState.Superseded) } record)
            {
                Store.SetState(newSha, record.Id, null, AdoptionState.Failed, "文件已替换，请重新设置");
                DeleteDirectory(record.PackagePath);
            }
        }
        catch (Exception e) when (e is SqliteException or IOException)
        {
            Log.Warning("Adopt", $"Could not fail the setting of a replaced file: {e.Message}");
        }
    }

    internal static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Adopt", $"Could not delete {path}: {e.Message}");
        }
    }
}
