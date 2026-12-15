using System.Collections.Concurrent;
using System.Text.Json;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Transcode;

/// <summary>
/// 确认 VMAF of one finished output (the Worker does not measure it): takes the source (a local copy, else the downloaded
/// archive), downloads the output's video files one by one and measures each on the GPU. Downloads are deleted afterwards.
/// </summary>
public sealed class VmafConfirmTask : TrackedTask
{
    private static readonly ConcurrentDictionary<string, VmafConfirmTask> Running = new();

    private readonly TranscodeService _service;
    private readonly TranscodeJobRecord _job;

    private VmafConfirmTask(TranscodeService service, TranscodeJobRecord job, string outputId)
        : base(TaskKind.Analyze, "确认 VMAF · " + job.FileName)
    {
        _service = service;
        _job = job;
        OutputId = outputId;
    }

    public string OutputId { get; }

    public override IReadOnlyList<string> Pools { get; } = [ResourcePools.Vmaf];

    public override double Weight => Math.Max(1, _job.Duration ?? 1);

    public static bool IsRunning(string outputId) => Running.ContainsKey(outputId);

    /// <summary>Starts measuring the file's current output; the running task if there is one, null when there is nothing to measure.</summary>
    public static VmafConfirmTask? Start(TaskCenter tasks, TranscodeService service, string jobId)
    {
        if (service.Store.Get(jobId) is not { } job || service.Store.CurrentOutput(job.Sha256) is not { } output)
            return null;
        var task = new VmafConfirmTask(service, job, output.Id);
        var current = Running.GetOrAdd(output.Id, task);
        if (current != task)
            return current;
        tasks.Enqueue(task);
        _ = task.Completion.ContinueWith(_ =>
        {
            Running.TryRemove(new KeyValuePair<string, VmafConfirmTask>(output.Id, task));
            service.Store.NotifyExternalChange();
        }, TaskScheduler.Default);
        service.Store.NotifyExternalChange();
        return task;
    }

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        // The output can have been replaced while this task was queued.
        if (_service.Store.ListOutputs().FirstOrDefault(o => o.Sha256 == _job.Sha256) is not { } output
            || _service.Store.CurrentOutput(_job.Sha256)?.Id != OutputId)
            throw new InvalidOperationException("转码结果已被替换");
        if (PlanCrf.Read(_job.Plan) is not { } plan)
            throw new InvalidOperationException("无法读取编码计划");
        if (JsonSerializer.Deserialize<Manifest>(output.Manifest, ProtocolJson.Options)?.Video is not { Count: > 0 } videos)
            throw new InvalidOperationException("转码结果中没有视频");
        if (output.StorageId == null || _service.Storages.Get(output.StorageId) is not { } storage)
            throw new InvalidOperationException("转码结果的存储已删除");

        var workRoot = _service.Settings.Value.Storage.EffectiveWorkingDirectory;
        var work = Path.Combine(workRoot, "vmaf", Guid.NewGuid().ToString("N"));
        string? fetched = null;
        try
        {
            Directory.CreateDirectory(work);
            var source = _service.LocateSource(_job);
            if (source == null)
            {
                // An earlier download in the working directory is reused, and then also left alone.
                var before = Directory.Exists(Path.Combine(workRoot, "archive"))
                    ? Directory.GetFiles(Path.Combine(workRoot, "archive"), _job.Sha256 + ".*") : [];
                progress.Report(0, "下载归档文件");
                source = await _service.Archives.FetchAsync(_job.Sha256,
                    new Reporter(p => progress.Report(0.2 * p, "下载归档文件")), cancellationToken);
                if (!before.Contains(source, StringComparer.OrdinalIgnoreCase))
                    fetched = source;
            }

            var results = new List<OutputVmaf>();
            using var client = _service.StorageFactory(storage);
            for (var i = 0; i < videos.Count; i++)
            {
                var video = videos[i];
                var from = 0.2 + 0.8 * i / videos.Count;
                var share = 0.8 / videos.Count;
                var label = videos.Count > 1 ? $" {i + 1}/{videos.Count}" : "";
                var encoded = client.LocalPathOf(video.Key);
                var downloaded = encoded == null;
                if (encoded == null)
                {
                    encoded = Path.Combine(work, $"{i}.mp4");
                    progress.Report(from, "下载流文件" + label);
                    await client.GetFileAsync(video.Key, encoded,
                        (done, total) => progress.Report(from + share * 0.3 * (total > 0 ? (double)done / total : 0), "下载流文件" + label),
                        cancellationToken);
                }
                var frames = await EditService.RunOnGpuAsync(
                    () => QualityProbe.MeasureFileAsync(source, encoded, plan, video.Codec, work,
                        secs => progress.Report(
                            from + share * (0.3 + 0.7 * (_job.Duration is > 0 and var d ? Math.Clamp(secs / d, 0, 1) : 0)), "VMAF" + label),
                        cancellationToken),
                    () => progress.Report(from + share * 0.3, "等待其他 GPU 任务"), cancellationToken);
                if (QualityRecord.RangeOf(frames) is not { } range)
                    throw new InvalidOperationException("VMAF 没有结果");
                results.Add(new OutputVmaf(video.Id, range.Min, range.Mean, range.Max));
                if (downloaded)
                    Archive.TryDelete(encoded);
            }
            if (!_service.Store.SaveVmaf(OutputId, results))
                throw new InvalidOperationException("转码结果已被替换");
            var text = OutputVmaf.Describe(results);
            Log.Info("Quality", $"{_job.FileName}：{text}");
            progress.Report(1, text);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (fetched != null)
                Archive.TryDelete(fetched);
        }
    }

    /// <summary>Reports on the calling thread (<see cref="Progress{T}"/> would post and could arrive late).</summary>
    private sealed class Reporter(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
