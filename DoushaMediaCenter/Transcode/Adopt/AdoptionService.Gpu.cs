using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>GPU only (<see cref="TranscodeService.GpuOnly"/>): started jobs are encoded here, uploaded and then completed.</summary>
public sealed partial class AdoptionService
{
    /// <summary>Jobs whose whole-file encode is queued, running or being set; the token stops the encode.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _encodes = [];

    /// <summary>
    /// Runs (or follows) the whole-file encode, reporting 0..1 once it runs. Null when it is done and kept, else why not.
    /// Replaceable in tests.
    /// </summary>
    internal Func<PendingEncode, Action<double>, CancellationToken, Task<string?>> Encode { get; set; }

    private async Task<string?> EncodeInTaskAsync(PendingEncode encode, Action<double> report, CancellationToken ct)
    {
        var task = QualityProbeTask.Start(_tasks, encode.Key, encode.Source, encode.Name, encode.Plan, encode.Rung, ProbeScope.Full,
            encode.Duration, set: true);
        // A short test of the same key goes first.
        if (task.Scope == ProbeScope.Sample)
        {
            await task.Completion;
            return await EncodeInTaskAsync(encode, report, ct);
        }
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TrackedTask.Progress) && task is { State: TaskState.Running, Progress: { } p })
                report(p);
        }
        task.PropertyChanged += OnChanged;
        await using var stop = ct.Register(task.Cancel);
        var state = await task.Completion;
        task.PropertyChanged -= OnChanged;
        return state switch
        {
            TaskState.Completed => null,
            TaskState.Canceled => "GPU 转码已取消",
            _ => "GPU 转码失败：" + task.Error,
        };
    }

    /// <summary>Starts the encode of started jobs that have none yet, and stops those of jobs that are gone.</summary>
    private void CheckEncodes()
    {
        foreach (var (id, stop) in _encodes)
        {
            if (Transcode.Store.Get(id) is not { IsFinished: false } job || job.Stage(JobStage.Confirm).State != StageState.Done)
                stop.Cancel();
        }
        foreach (var job in Transcode.Store.List().OrderBy(j => j.CreatedAt))
        {
            if (job.State is not (JobState.Pending or JobState.Archiving or JobState.Queued) || !Transcode.GpuOnly()
                || job.Stage(JobStage.Confirm).State != StageState.Done || _encodes.ContainsKey(job.Id))
                continue;
            try
            {
                CheckEncode(job);
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Log.Warning("Adopt", $"Checking the encode of {job.FileName} failed: {e.Message}");
            }
        }
    }

    private void CheckEncode(TranscodeJobRecord job)
    {
        if (Store.Get(job.Sha256) is { State: not AdoptionState.Failed } record && record.JobId == job.Id)
        {
            // Set already (perhaps before 开始); what is left is packaging and uploading.
            if (job.Stage(JobStage.Transcode).State == StageState.NotStarted)
                Transcode.Store.SetStage(job.Id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
            if (record.State == AdoptionState.Uploaded)
                Transcode.CompleteLocal(job.Id);
            else if (record.State != AdoptionState.Superseded)
                return;
            else
                Transcode.FailLocal(job.Id, JobStage.Process, "转码结果已被替换");
            return;
        }
        PendingEncode encode;
        if (_quality.Pending.WantedOf(job.Sha256) is { } wanted)
            encode = wanted;  // chosen in the import window, perhaps running already
        else
        {
            if (PlanCrf.Read(job.Plan) is not { Video.Count: > 0 } plan)
            {
                Transcode.FailLocal(job.Id, JobStage.Transcode, "无法读取编码计划");
                return;
            }
            if (Transcode.LocateSource(job) is not { } source)
            {
                Transcode.FailLocal(job.Id, JobStage.Transcode, "找不到源文件");
                return;
            }
            var rung = plan.Video[PlanCrf.DefaultRung(plan.Video)];
            var key = new QualityKey(job.Sha256, QualityProbe.QualityId(plan, rung), rung.Crf, ProbeEncoder.Gpu);
            encode = new PendingEncode(key, source, job.SourceSize, job.FileName, plan, rung, job.Duration ?? 0, true, DateTimeOffset.UtcNow);
        }
        var stop = new CancellationTokenSource();
        if (_encodes.TryAdd(job.Id, stop))
            _ = EncodeAndSetAsync(job, encode, stop.Token);
    }

    private async Task EncodeAndSetAsync(TranscodeJobRecord job, PendingEncode encode, CancellationToken ct)
    {
        var problem = (string?)null;
        try
        {
            if (!_quality.HasFull(encode.Key) || !_quality.HasEncode(encode.Key))
                problem = await Encode(encode, Reporter(job, encode.Duration), ct);
            if (problem == null && Transcode.Store.Get(job.Id) is { IsFinished: false })
            {
                Transcode.Store.SetStage(job.Id, new StageRecord(JobStage.Transcode, StageState.Done, 100));
                await SetOnceAsync(new AdoptRequest(job.Sha256, encode.Source, job.FileName, encode.Plan, encode.Rung, encode.Key));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or SqliteException)
        {
            problem = e.Message;
        }
        finally
        {
            // Windows is shutting down: the encode goes on after the restart.
            if (problem != null && !SystemStopping())
                Transcode.FailLocal(job.Id, JobStage.Transcode, problem);
            _quality.Pending.Remove(encode.Key);
            _encodes.TryRemove(job.Id, out _);
            RequestCheck();
        }
    }

    /// <summary>Shows the encode as the job's transcode stage, at most once a second.</summary>
    private Action<double> Reporter(TranscodeJobRecord job, double duration)
    {
        Stopwatch? clock = null;
        double first = 0, last = 0;
        return p =>
        {
            if (clock == null)
            {
                // Going on after a restart does not begin at 0.
                (clock, first) = (Stopwatch.StartNew(), p);
                Transcode.Store.SetStage(job.Id, new StageRecord(JobStage.Transcode, StageState.Running, Percent(p), SpeedIsMultiplier: true));
                return;
            }
            var now = clock.Elapsed.TotalSeconds;
            if (now - last < 1)
                return;
            last = now;
            Transcode.Store.UpdateStageProgress(job.Id, JobStage.Transcode, Percent(p), (p - first) * duration / now, null);
        };
        static double Percent(double p) => Math.Round(p * 100, 1);
    }

    /// <summary>Sets the encode unless the file has exactly this one set already. One at a time.</summary>
    public async Task SetOnceAsync(AdoptRequest request)
    {
        await _setting.WaitAsync();
        try
        {
            if (Store.Get(request.Sha256) is { State: not AdoptionState.Failed } record
                && record.EncodePath == _quality.EncodePathOf(request.Key)
                && (Transcode.Store.FindActive(request.Sha256) is not { } active || active.Id == record.JobId))
                return;
            await AdoptAsync(request);
        }
        finally
        {
            _setting.Release();
        }
    }

    private readonly SemaphoreSlim _setting = new(1, 1);

    /// <summary>What the file was last made with: its setting, else its newest whole-file encode, else its newest test.</summary>
    internal static (string Quality, double Crf)? LastChoice(AdoptionRecord? setting, IEnumerable<QualityRecord> records)
    {
        if (setting is { State: not AdoptionState.Failed })
            return (setting.Quality, setting.Crf);
        return records.OrderByDescending(r => r.Scope == ProbeScope.Full).ThenByDescending(r => r.Created).FirstOrDefault() is { } r
            ? (r.Key.Quality, r.Key.Crf) : null;
    }

    /// <summary>Retrying a job that was set before 开始: its kept encode is packaged again. Started jobs go through <see cref="CheckEncode"/>.</summary>
    private void PackageAgain(string jobId)
    {
        if (!Transcode.GpuOnly() || Transcode.Store.Get(jobId) is not { } job || job.Stage(JobStage.Confirm).State == StageState.Done
            || Store.Get(job.Sha256) is not { State: AdoptionState.Failed } record || record.JobId != jobId || !File.Exists(record.EncodePath))
            return;
        if (Store.SetState(record.Sha256, record.Id, AdoptionState.Failed, AdoptionState.Packaging))
            StartPackaging(record with { State = AdoptionState.Packaging, Error = null });
    }

    /// <summary>Packaging or uploading failed for good.</summary>
    internal void Failed(AdoptionRecord record, string error)
    {
        if (Transcode.GpuOnly() && record.JobId is { } job)
            Transcode.FailLocal(job, JobStage.Process, error);
    }

    /// <summary>
    /// Deletes a video altogether: its jobs, setting, local encodes, archive and stream, and its items in every library. What was
    /// measured and the user's own file stay.
    /// </summary>
    public async Task DeleteFileAsync(string sha256)
    {
        var encodes = QualityProbeTask.ActiveOf(sha256);
        foreach (var task in encodes)
            task.Cancel();
        await Task.WhenAny(Task.WhenAll(encodes.Select(t => t.Completion)), Task.Delay(TimeSpan.FromSeconds(10)));
        await Transcode.DeleteJobsAsync(sha256);
        if (Store.Get(sha256) is { } record)
        {
            if (record.State is AdoptionState.Uploaded or AdoptionState.Superseded or AdoptionState.Failed)
            {
                Store.Delete(sha256, record.Id);
                DeleteDirectory(record.PackagePath);
            }
            else
                Check(record);  // stops its tasks and goes once they have ended
        }
        CheckEncodes();
        _library.DeleteContent(sha256);
        _library.DeleteItemsOf(sha256);
        _quality.DeleteEncodesExcept(sha256, null);
        Transcode.Store.NotifyContentChanged();
    }

    /// <summary>Deletes the items, everything under them and the videos no other item uses.</summary>
    public async Task DeleteItemsAsync(IReadOnlyList<string> itemIds)
    {
        foreach (var sha in _library.FilesOnlyIn(itemIds))
            await DeleteFileAsync(sha);
        foreach (var id in itemIds)
            _library.DeleteItem(id);
    }
}
