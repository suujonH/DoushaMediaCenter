using DoushaMediaCenter.Data;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Library;

/// <summary>
/// "获取元数据" for one local file. Children: hash (skipped when File already has a row with the same size and last-write time) and probe at
/// once; the probe then adds a bit-rate measurement per stream lacking one, and a save step that waits for all of
/// them. Children share their results through this group. The main video stream's packet sizes are collected by the
/// packet analysis and written to cache/packets together with the media info.
/// </summary>
public sealed class MetadataGroup : TaskGroup
{
    /// <param name="cachedSha256">The hash of a recorded file with the same size and last-write time; null to hash.</param>
    public MetadataGroup(string path, string? cachedSha256, Stores stores)
        : base(TaskKind.Metadata, System.IO.Path.GetFileName(path))
    {
        FilePath = path;
        Sha256 = cachedSha256;
        Store = stores;
        Hash = cachedSha256 == null ? Add(new HashFileTask(this)) : null;
        Add(new ProbeMediaTask(this));
    }

    public sealed record Stores(FileStore Files, MediaInfoStore MediaInfo, PacketSizeStore Packets);

    public override string? MediaName => Title;
    public override string? MediaSha256 => Sha256;

    public string FilePath { get; }
    public Stores Store { get; }

    /// <summary>Null until the hash task completes, unless taken from the cache.</summary>
    public string? Sha256 { get; set; }

    /// <summary>The hash task, or null when the cached hash is used.</summary>
    public HashFileTask? Hash { get; }

    /// <summary>Set by the probe; bit-rate tasks fill in missing bit rates before saving.</summary>
    public MediaProbeResult? Probe { get; set; }

    /// <summary>Set by the video stream analysis.</summary>
    public bool? IsVariableFrameRate { get; set; }

    /// <summary>Set by <see cref="AnalyzePacketsTask"/> from an idet sample when the stream declares interlacing.</summary>
    public bool? IsInterlaced { get; set; }

    /// <summary>Measured bit rates by stream index, filled by the bit-rate tasks (thread-pool threads).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<int, StreamMeasure> Measures { get; } = new();

    /// <summary>Video packets collected live by the packet analysis; the import window reads snapshots while it runs.</summary>
    public PacketSizeCollector LivePackets { get; } = new();

    /// <summary>Set by <see cref="AnalyzePacketsTask"/>: the main video stream's packets; saved with the media info.</summary>
    public PacketSizes? VideoPackets { get; set; }
}
