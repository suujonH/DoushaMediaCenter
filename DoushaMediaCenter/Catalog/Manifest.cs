namespace DoushaMediaCenter.Catalog;

// Manifest as uploaded by the worker (ARCHITECTURE §4); only what is read here.
public sealed record Manifest(string? JobId, string SourceSha256, long DurationMs, List<ManifestVideo>? Video,
    List<ManifestAudio>? Audio, List<ManifestSubtitle>? Subtitles, string? BitrateKey);

public sealed record ManifestVideo(string Id, string Codec, int Width, int Height, double FrameRate, long BitRate,
    long PeakBitRate, string Key, string PlaylistKey, string? Codecs);

public sealed record ManifestAudio(int TrackIndex, string Codec, int Channels, long BitRate, string? Language, string? Title,
    bool IsDefault, string Key, string PlaylistKey, string? Codecs);

public sealed record ManifestSubtitle(int TrackIndex, string Format, string? Language, string? Title, bool IsDefault,
    bool IsForced, string Key);
