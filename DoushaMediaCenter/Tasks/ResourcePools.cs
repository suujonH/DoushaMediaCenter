namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Names and capacities of the resource pools tasks hold while running. Capacities here are fixed in code;
/// <see cref="Transfer"/> is user-configurable (PipelineSettings.Transfer.MaxConcurrentUploads) via <see cref="SlotScheduler.SetCapacity"/>.
/// </summary>
public static class ResourcePools
{
    /// <summary>Every ffprobe process.</summary>
    public const string Ffprobe = "Ffprobe";

    /// <summary>Transcoding/encoding; hardware encoders allow few sessions.</summary>
    public const string Encoder = "Encoder";

    /// <summary>Uploads and downloads.</summary>
    public const string Transfer = "Transfer";

    /// <summary>确认 VMAF: each holds its downloads on disk, so one at a time.</summary>
    public const string Vmaf = "Vmaf";

    private const string DiskPrefix = "Disk:";
    private const string NetworkPrefix = "Network:";

    public const int DefaultTransfers = 3;

    /// <summary>Whole-file reads on the volume holding <paramref name="path"/>: one at a time per volume.</summary>
    public static string Disk(string path) =>
        DiskPrefix + (Path.GetPathRoot(Path.GetFullPath(path)) ?? "").TrimEnd('\\', '/').ToUpperInvariant();

    /// <summary>Requests to one site (e.g. a scraper source).</summary>
    public static string Network(string host) => NetworkPrefix + host.ToLowerInvariant();

    internal static int DefaultCapacity(string pool) => pool switch
    {
        Ffprobe => 4,
        Encoder => 1,
        Transfer => DefaultTransfers,
        Vmaf => 1,
        _ when pool.StartsWith(DiskPrefix, StringComparison.Ordinal) => 1,
        _ when pool.StartsWith(NetworkPrefix, StringComparison.Ordinal) => 2,
        _ => 1,
    };

    /// <summary>Name shown in wait reasons, e.g. "磁盘 E:".</summary>
    internal static string DisplayName(string pool) => pool switch
    {
        Ffprobe => "ffprobe",
        Encoder => "编码",
        Transfer => "传输",
        Vmaf => "VMAF",
        _ when pool.StartsWith(DiskPrefix, StringComparison.Ordinal) => "磁盘 " + pool[DiskPrefix.Length..],
        _ when pool.StartsWith(NetworkPrefix, StringComparison.Ordinal) => "网络 " + pool[NetworkPrefix.Length..],
        _ => pool,
    };
}
