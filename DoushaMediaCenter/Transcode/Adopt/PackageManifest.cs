namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>The manifest of a locally packaged output; serialized with ProtocolJson it has the same keys as the Worker's.</summary>
public sealed record PackageManifest
{
    public required string JobId { get; init; }
    public required string SourceSha256 { get; init; }
    public long DurationMs { get; init; }
    public IReadOnlyList<PackageVideo> Video { get; init; } = [];
    public IReadOnlyList<PackageAudio> Audio { get; init; } = [];
    public IReadOnlyList<PackageSubtitle> Subtitles { get; init; } = [];
    public string? BitrateKey { get; init; }
    public IReadOnlyList<PackageFile> Files { get; init; } = [];

    /// <summary>The manifest as uploaded under prefix: every key gets the prefix, Files is the uploaded list.</summary>
    public PackageManifest WithPrefix(string prefix, IReadOnlyList<PackageFile> files) => this with
    {
        Video = Video.Select(v => v with { Key = prefix + v.Key, PlaylistKey = prefix + v.PlaylistKey }).ToList(),
        Audio = Audio.Select(a => a with { Key = prefix + a.Key, PlaylistKey = prefix + a.PlaylistKey }).ToList(),
        Subtitles = Subtitles.Select(s => s with { Key = prefix + s.Key }).ToList(),
        BitrateKey = BitrateKey == null ? null : prefix + BitrateKey,
        Files = files,
    };
}

public sealed record PackageVideo
{
    public required string Id { get; init; }
    public required string Codec { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public long BitRate { get; init; }
    public long PeakBitRate { get; init; }
    public required string Key { get; init; }
    public required string PlaylistKey { get; init; }
    public required string Codecs { get; init; }
    public long Size { get; init; }
}

public sealed record PackageAudio
{
    public int TrackIndex { get; init; }
    public required string Codec { get; init; }
    public int Channels { get; init; }
    public long BitRate { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public required string Key { get; init; }
    public required string PlaylistKey { get; init; }
    public required string Codecs { get; init; }
    public double? Loudness { get; init; }
    public long Size { get; init; }
}

public sealed record PackageSubtitle
{
    public int TrackIndex { get; init; }
    public required string Format { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    public required string Key { get; init; }
    public long Size { get; init; }
}

public sealed record PackageFile(string Key, long Size, string Sha256);
