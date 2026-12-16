using System.Collections.Concurrent;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>Counts the packet sizes of a recorded file that has none yet (the bit rate window asks for it).</summary>
public sealed class PacketSizesTask : TrackedTask
{
    private static readonly ConcurrentDictionary<string, PacketSizesTask> Running = new();

    private readonly string _path;
    private readonly long _size;

    private PacketSizesTask(string sha256, string path, string fileName) : base(TaskKind.Analyze, "统计帧大小 · " + fileName)
    {
        Sha256 = sha256;
        MediaName = fileName;
        _path = path;
        _size = File.Exists(path) ? new FileInfo(path).Length : 1;
        Pools = [ResourcePools.Disk(path), ResourcePools.Ffprobe];
    }

    /// <summary>The running task for this hash, else a new one enqueued in <paramref name="tasks"/>.</summary>
    public static PacketSizesTask Start(TaskCenter tasks, string sha256, string path, string fileName)
    {
        if (Running.TryGetValue(sha256, out var existing) && existing.IsActive)
            return existing;
        var task = new PacketSizesTask(sha256, path, fileName);
        Running[sha256] = task;
        tasks.Enqueue(task);
        _ = task.Completion.ContinueWith(_ => Running.TryRemove(new KeyValuePair<string, PacketSizesTask>(sha256, task)), TaskScheduler.Default);
        return task;
    }

    /// <summary>The count still running for this hash, if any.</summary>
    public static PacketSizesTask? Find(string sha256) =>
        Running.TryGetValue(sha256, out var task) && task.IsActive ? task : null;

    public string Sha256 { get; }

    public override string? MediaName { get; }
    public override string? MediaSha256 => Sha256;
    public override string StageName => "统计帧大小";

    /// <summary>Set when the task completed.</summary>
    public PacketSizes? Result { get; private set; }

    public PacketSizeCollector Live { get; } = new();

    /// <summary>Reads the whole file, so it also holds the disk.</summary>
    public override IReadOnlyList<string> Pools { get; }

    public override double Weight => _size;

    protected internal override async Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken)
    {
        progress.Report(null, "读取流信息…");
        var probe = await Ffprobe.ProbeAsync(_path, cancellationToken);
        if (probe?.Video == null)
            throw new InvalidOperationException("没有视频流");
        progress.Report(0, "读取数据包…");
        var packets = await Ffprobe.ReadVideoPacketsAsync(_path, probe.Video.StreamIndex, probe.Duration,
            p => progress.Report(p, p is { } v ? $"{v:P0}" : null), cancellationToken, Live)
            ?? throw new InvalidOperationException("没有视频数据包");
        PacketSizeStore.Default.Save(Sha256, packets);
        Result = packets;
        progress.Report(1, $"{packets.Samples.Length} 帧");
    }
}
