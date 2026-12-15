using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Library;

/// <param name="StreamIndex">Index in the file, for ffprobe/ffmpeg stream selection; not stored.</param>
public sealed record VideoStreamInfo(
    int StreamIndex, string? Codec, string? Profile, string? PixelFormat, int? Width, int? Height, int? FrameRateNum,
    int? FrameRateDen, long? BitRate, int? Rotation, string? Language, IReadOnlyDictionary<string, string>? Tags, bool? IsVariableFrameRate = null,
    string? FieldOrder = null, string? ColorTransfer = null, bool? IsInterlaced = null)
{
    /// <summary>The stream declares interlaced coding (field order other than progressive/unknown).</summary>
    public bool MayBeInterlaced => FieldOrder is "tt" or "bb" or "tb" or "bt";

    /// <summary>PQ (HDR10, Dolby Vision base) or HLG transfer.</summary>
    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";
}

/// <param name="TrackIndex">0-based among the file's audio streams (ffmpeg's a:N).</param>
public sealed record AudioStreamInfo(
    int StreamIndex, int TrackIndex, string? Codec, string? Profile, int? SampleRate, int? Channels,
    string? ChannelLayout, long? BitRate, bool IsDefault, string? Language, IReadOnlyDictionary<string, string>? Tags, long? Duration = null,
    bool IsForced = false);

/// <param name="TrackIndex">0-based among the file's subtitle streams (ffmpeg's s:N).</param>
/// <param name="Format">Subtitle format name (SRT, ASS, PGS…).</param>
/// <param name="Fonts">File names of the fonts attached to the file; set on styled (ASS/SSA) tracks only.</param>
public sealed record SubtitleStreamInfo(
    int StreamIndex, int TrackIndex, string? Format, bool IsDefault, bool IsForced, bool IsHearingImpaired,
    string? Language, IReadOnlyList<string>? Fonts, IReadOnlyDictionary<string, string>? Tags);

/// <param name="Start">Start time in ms; a chapter ends where the next starts.</param>
public sealed record ChapterInfo(int ChapterIndex, long Start, IReadOnlyDictionary<string, string>? Tags);

/// <summary>A picture stored as a stream (e.g. cover art); extracted to its own file, not recorded as a stream.</summary>
public sealed record CoverInfo(int StreamIndex, int CoverIndex, string? Codec, int? Width, int? Height, string? Title);

/// <summary>
/// An image file, in tool-neutral terms. <paramref name="Format"/> is the image format name (JPEG, PNG…);
/// <paramref name="Orientation"/> is the EXIF value 1–8; FrameCount is above 1 for animations.
/// </summary>
public sealed record ImageFileInfo(
    int StreamIndex, string? Format, int? Width, int? Height, int? BitDepth, bool? HasAlpha, int? FrameCount = null,
    int? Orientation = null, string? ColorSpace = null, IReadOnlyDictionary<string, string>? Tags = null);

/// <summary>Bit rate and time span (ms) of one stream, measured from its packets.</summary>
public sealed record StreamMeasure(long BitRate, long Duration);

/// <summary>Result of reading all packets: measures per stream index, and frame timing of the video stream.</summary>
public sealed record PacketAnalysis(IReadOnlyDictionary<int, StreamMeasure> Streams, bool? IsVariableFrameRate,
    PacketSizes? VideoPackets = null);

/// <param name="Video">The main video stream: the first one that is not a picture; null for audio-only files.</param>
/// <param name="DataStreams">Codecs of non-media data streams (timecode, telemetry…); recorded, not processed.</param>
/// <param name="Image">Set instead of Video when the file is an image.</param>
/// <param name="Container">ffprobe's demuxer name, e.g. "matroska,webm".</param>
/// <param name="Duration">Container duration in seconds, if known.</param>
public sealed record MediaProbeResult(
    VideoStreamInfo? Video, IReadOnlyList<AudioStreamInfo> Audio, IReadOnlyList<CoverInfo> Covers,
    string? Container, double? Duration, ImageFileInfo? Image = null,
    IReadOnlyList<SubtitleStreamInfo>? Subtitles = null, IReadOnlyList<string>? DataStreams = null,
    IReadOnlyList<ChapterInfo>? Chapters = null);

/// <summary>Reads stream information with ffprobe (next to the executable, else on PATH).</summary>
public static class Ffprobe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Returns null if ffprobe cannot read the file as media.</summary>
    public static async Task<MediaProbeResult?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_streams", "-show_format", "-show_chapters", path },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            // A non-zero exit means the input is not readable media (e.g. "Invalid data found").
            if (process.ExitCode != 0)
            {
                Logging.Log.Debug("Probe", $"ffprobe {path}: {(await error).Trim()}");
                return null;
            }
            // Files with nothing to record (e.g. an ffmetadata text file, which ffprobe reads as chapters only)
            // are not media.
            var result = Parse(await output);
            return result.Video == null && result.Audio.Count == 0 && result.Image == null && result.Covers.Count == 0 &&
                   (result.Subtitles?.Count ?? 0) == 0
                ? null
                : result;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"ffprobe took longer than {Timeout.TotalSeconds:0} s");
        }
    }

    /// <summary>Number of frames (packets) of one stream; reads the whole file, meant for images.</summary>
    public static async Task<int> CountFramesAsync(string path, int streamIndex, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList =
            {
                "-v", "error", "-select_streams", streamIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", path,
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0 || !int.TryParse(output.Trim().TrimEnd(','), out var count))
            throw new InvalidOperationException($"ffprobe could not count frames: {(await error).Trim()}");
        return count;
    }

    private static string Locate() => LocateTool("ffprobe.exe");

    /// <summary>A tool next to the executable (copied from lib/), else on PATH.</summary>
    internal static string LocateTool(string exe)
    {
        var local = Path.Combine(AppContext.BaseDirectory, exe);
        if (File.Exists(local))
            return local;
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir.Trim(), exe))
            .FirstOrDefault(File.Exists);
        return onPath ?? throw new FileNotFoundException($"{exe} not found: put it in lib/ or on PATH");
    }

    private static MediaProbeResult Parse(string json)
    {
        var video = new List<(VideoStreamInfo Info, bool IsDefault)>();
        IReadOnlyList<AudioStreamInfo> audio = new List<AudioStreamInfo>();
        var covers = new List<CoverInfo>();
        var subtitles = new List<SubtitleStreamInfo>();
        var fonts = new List<string>();
        var data = new List<string>();
        using var doc = JsonDocument.Parse(json);
        var format = doc.RootElement.TryGetProperty("format", out var f) ? f : default;
        var duration = Str(format, "duration") is { } d ? ParseSeconds(d) : null;
        var streams = doc.RootElement.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToList()
            : [];

        foreach (var s in streams)
        {
            var index = Int(s, "index") ?? 0;
            var tags = s.TryGetProperty("tags", out var t) ? t : default;
            // Kept as written, "und" included: null means the stream has no language tag at all.
            var language = Str(tags, "language");
            var title = Str(tags, "title");
            var streamTags = Tags(tags);
            // Bit rates are measured from packets (AnalyzePacketsAsync), not taken from what the file declares.
            long? bitRate = null;
            var isDefault = Flag(s, "default");
            switch (Str(s, "codec_type"))
            {
                case "video" when Flag(s, "attached_pic") || Flag(s, "still_image"):
                    // Matroska names cover attachments by file name; ID3 pictures carry their type as a comment.
                    covers.Add(new CoverInfo(index, covers.Count, Str(s, "codec_name"), Int(s, "width"), Int(s, "height"),
                        title ?? Str(tags, "filename") ?? Str(tags, "comment")));
                    break;
                case "video":
                    var (num, den) = Rate(Str(s, "avg_frame_rate")) ?? Rate(Str(s, "r_frame_rate")) ?? (null, null);
                    video.Add((new VideoStreamInfo(index, Str(s, "codec_name"), Str(s, "profile"), Str(s, "pix_fmt"),
                        Int(s, "width"), Int(s, "height"), num, den, bitRate, Rotation(s, tags), language, streamTags,
                        FieldOrder: Str(s, "field_order"), ColorTransfer: Str(s, "color_transfer")), isDefault));
                    break;
                case "subtitle":
                    subtitles.Add(new SubtitleStreamInfo(index, subtitles.Count, SubtitleFormat(Str(s, "codec_name")), isDefault,
                        Flag(s, "forced"), Flag(s, "hearing_impaired"), language, null, streamTags));
                    break;
                case "attachment" when IsFont(Str(tags, "mimetype"), Str(tags, "filename")):
                    fonts.Add(Str(tags, "filename")!);
                    break;
                case "data":
                    data.Add(Str(s, "codec_name") ?? Str(s, "codec_tag_string") ?? "unknown");
                    break;
                case "audio":
                    ((List<AudioStreamInfo>)audio).Add(new AudioStreamInfo(index, audio.Count, Str(s, "codec_name"), Str(s, "profile"),
                        Int(s, "sample_rate"), Int(s, "channels"), Str(s, "channel_layout"), bitRate, isDefault, language, streamTags,
                        IsForced: Flag(s, "forced")));
                    break;
            }
        }
        // One video stream per file is recorded: the first that is not a picture (ffmpeg's V:0). The default flag
        // is not used: Matroska and MP4 often set it on every track.
        var main = video.FirstOrDefault().Info;
        var subs = subtitles.Select(st => st.Format is "ASS" or "SSA" && fonts.Count > 0 ? st with { Fonts = fonts } : st).ToList();
        var container = Str(format, "format_name");
        var chapters = doc.RootElement.TryGetProperty("chapters", out var cl) && cl.ValueKind == JsonValueKind.Array
            ? cl.EnumerateArray()
                .Select(ch => ParseSeconds(Str(ch, "start_time") ?? "") is { } s ? (Start: (long)Math.Round(s * 1000), Element: ch) : default)
                .Where(ch => ch.Element.ValueKind == JsonValueKind.Object)
                .OrderBy(ch => ch.Start)
                .Select((ch, i) => new ChapterInfo(i, ch.Start, Tags(ch.Element.TryGetProperty("tags", out var tg) ? tg : default)))
                .ToList()
            : [];
        // File-level tags (title, artist, album…) belong to the file's main row: the video, the image, or each
        // track of an audio-only file. Stream tags win over file tags with the same key.
        var fileTags = Tags(format.ValueKind == JsonValueKind.Object && format.TryGetProperty("tags", out var ft) ? ft : default);
        // Image demuxers: image2 (by extension), *_pipe (by content, e.g. png_pipe), gif.
        var isImageFormat = container is "image2" or "gif" || container?.EndsWith("_pipe", StringComparison.Ordinal) == true;
        if (isImageFormat && main != null && video.Count == 1 && audio.Count == 0)
        {
            var image = new ImageFileInfo(main.StreamIndex, ImageFormat(main.Codec), main.Width, main.Height,
                BitDepth(main.PixelFormat), HasAlpha(main.PixelFormat), Orientation: Orientation(main.Rotation),
                Tags: Merge(fileTags, main.Tags));
            return new MediaProbeResult(null, [], covers, container, duration, image, subs, data, chapters);
        }
        if (main != null)
            main = main with { Tags = Merge(fileTags, main.Tags) };
        else
            audio = audio.Select(a => a with { Tags = Merge(fileTags, a.Tags) }).ToList();
        return new MediaProbeResult(main, audio, covers, container, duration, null, subs, data, chapters);
    }

    /// <summary>Format name independent of ffmpeg's codec naming.</summary>
    private static string? SubtitleFormat(string? codec) => codec switch
    {
        null => null,
        "subrip" => "SRT",
        "ass" => "ASS",
        "ssa" => "SSA",
        "webvtt" => "WebVTT",
        "mov_text" => "TX3G",
        "hdmv_pgs_subtitle" => "PGS",
        "dvd_subtitle" => "VobSub",
        "dvb_subtitle" => "DVB",
        "dvb_teletext" => "Teletext",
        "eia_608" => "CEA-608",
        "microdvd" => "MicroDVD",
        "text" => "Text",
        _ => codec.ToUpperInvariant(),
    };

    private static bool IsFont(string? mime, string? fileName) =>
        fileName != null && (mime is { } m && (m.Contains("font") || m.Contains("truetype") || m.Contains("opentype")) ||
                             Path.GetExtension(fileName).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2");

    /// <summary>Technical or muxer-written entries that are not descriptive tags.</summary>
    private static readonly HashSet<string> NotTags =
    [
        "language", "rotate", "bps", "duration", "number_of_frames", "number_of_bytes", "handler_name", "vendor_id",
        "encoder", "major_brand", "minor_version", "compatible_brands", "filename", "mimetype",
    ];

    /// <summary>Descriptive tags with lower-case keys; null when there are none.</summary>
    private static Dictionary<string, string>? Tags(JsonElement tags)
    {
        if (tags.ValueKind != JsonValueKind.Object)
            return null;
        var result = new Dictionary<string, string>();
        foreach (var tag in tags.EnumerateObject())
        {
            var key = tag.Name.ToLowerInvariant();
            if (NotTags.Contains(key) || key.StartsWith("_statistics", StringComparison.Ordinal) ||
                tag.Value.ValueKind != JsonValueKind.String || tag.Value.GetString() is not { Length: > 0 } value)
                continue;
            result.TryAdd(key, value);
        }
        return result.Count > 0 ? result : null;
    }

    private static IReadOnlyDictionary<string, string>? Merge(
        IReadOnlyDictionary<string, string>? file, IReadOnlyDictionary<string, string>? stream)
    {
        if (file == null || stream == null)
            return stream ?? file;
        var merged = new Dictionary<string, string>(file);
        foreach (var (key, value) in stream)
            merged[key] = value;
        return merged;
    }

    /// <summary>
    /// Reads every packet of the given streams in one pass over the file: each stream's average bit rate (total
    /// size × 8 / its time span), and for <paramref name="videoIndex"/> whether frame timing varies. Slow on large
    /// files; <paramref name="onProgress"/> gets 0..1 when <paramref name="duration"/> is known. The video stream's
    /// packet sizes are collected on the way (into <paramref name="videoPackets"/> when given, so callers can watch live).
    /// </summary>
    public static async Task<PacketAnalysis> AnalyzePacketsAsync(string path, IReadOnlyCollection<int> streams,
        int? videoIndex, double? duration, Action<double?> onProgress, CancellationToken cancellationToken,
        PacketSizeCollector? videoPackets = null)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList =
            {
                "-v", "error", "-show_entries", "packet=stream_index,pts,pts_time,dts_time,duration_time,size,flags",
                "-of", "compact=p=0", path,
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        var stats = streams.ToDictionary(s => s, _ => new PacketStats());
        var ticks = new List<long>();
        var collector = videoIndex != null ? videoPackets ?? new PacketSizeCollector() : null;
        double? origin = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                var f = ParsePacketLine(line);
                if (f.StreamIndex is not { } stream || !stats.TryGetValue(stream, out var stat))
                    continue;
                stat.Bytes += f.Size ?? 0;
                if (stream == videoIndex)
                    collector?.Add(f.PtsTime, f.DtsTime, f.DurationTime, f.Size, f.IsKey);
                if (stream == videoIndex && f.Pts is { } v)
                    ticks.Add(v);
                if (f.PtsTime is not { } p)
                    continue;
                stat.First = stat.First is { } first ? Math.Min(first, p) : p;
                stat.End = Math.Max(stat.End ?? p, p + (f.DurationTime ?? 0));
                origin ??= p;
                if (duration is > 0)
                    onProgress(Math.Clamp((p - origin.Value) / duration.Value, 0, 1));
            }
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed: {(await error).Trim()}");

        var measures = new Dictionary<int, StreamMeasure>();
        foreach (var (stream, stat) in stats)
        {
            // Packet timestamps give the stream's own span; fall back to the container duration.
            var span = stat.First is { } a && stat.End is { } b && b > a ? b - a : duration ?? 0;
            if (stat.Bytes == 0 || span <= 0)
                throw new InvalidOperationException($"Stream {stream}: no packets or duration to measure the bit rate from");
            measures[stream] = new StreamMeasure((long)Math.Round(stat.Bytes * 8 / span), (long)Math.Round(span * 1000));
        }
        return new PacketAnalysis(measures, videoIndex != null ? IsVariable(ticks) : null, collector?.Build());
    }

    /// <summary>One line of ffprobe's compact packet output.</summary>
    internal readonly record struct PacketFields(int? StreamIndex, long? Size, long? Pts, double? PtsTime, double? DtsTime,
        double? DurationTime, bool IsKey);

    internal static PacketFields ParsePacketLine(string line)
    {
        int? index = null;
        long? size = null, tick = null;
        double? pts = null, dts = null, length = null;
        var key = false;
        foreach (var field in line.Split('|'))
        {
            var eq = field.IndexOf('=');
            if (eq < 0)
                continue;
            var value = field[(eq + 1)..];
            switch (field[..eq])
            {
                case "stream_index" when int.TryParse(value, out var i): index = i; break;
                case "size" when long.TryParse(value, out var n): size = n; break;
                case "pts" when long.TryParse(value, out var t): tick = t; break;
                case "pts_time": pts = ParseSeconds(value); break;
                case "dts_time": dts = ParseSeconds(value); break;
                case "duration_time": length = ParseSeconds(value); break;
                case "flags": key = value.Length > 0 && value[0] == 'K'; break;
            }
        }
        return new PacketFields(index, size, tick, pts, dts, length, key);
    }

    /// <summary>
    /// Reads the packet sizes of one video stream (a full pass over the file); null when it has no packets.
    /// <paramref name="onProgress"/> gets 0..1 when <paramref name="duration"/> is known; <paramref name="collector"/>
    /// can be watched while it runs.
    /// </summary>
    public static async Task<PacketSizes?> ReadVideoPacketsAsync(string path, int streamIndex, double? duration,
        Action<double?> onProgress, CancellationToken cancellationToken, PacketSizeCollector? collector = null)
    {
        var start = new ProcessStartInfo(Locate())
        {
            ArgumentList =
            {
                "-v", "error", "-select_streams", streamIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-show_entries", "packet=pts_time,dts_time,duration_time,size,flags", "-of", "compact=p=0", path,
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe did not start");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        collector ??= new PacketSizeCollector();
        double? origin = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                var f = ParsePacketLine(line);
                collector.Add(f.PtsTime, f.DtsTime, f.DurationTime, f.Size, f.IsKey);
                if ((f.PtsTime ?? f.DtsTime) is not { } t)
                    continue;
                origin ??= t;
                if (duration is > 0)
                    onProgress(Math.Clamp((t - origin.Value) / duration.Value, 0, 1));
            }
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed: {(await error).Trim()}");
        return collector.Build();
    }

    private sealed class PacketStats
    {
        public long Bytes;
        public double? First, End;
    }

    /// <summary>
    /// True if frame intervals differ. Timestamps are sorted into presentation order (B-frames are stored out of
    /// order); intervals may differ by one tick of the time base, which is rounding (e.g. 23.976 fps in a 1 ms
    /// time base alternates 41/42 ms). Anything more, a single dropped frame included, counts as variable.
    /// </summary>
    /// <summary>
    /// Frame by frame: variable when an interval is not a whole multiple (±1 tick) of the usual one. Whole multiples
    /// are dropped frames (common in broadcast recordings) and only count when they exceed 1% of the frames.
    /// </summary>
    private static bool IsVariable(List<long> ticks)
    {
        if (ticks.Count < 3)
            return false;
        ticks.Sort();
        var intervals = new Dictionary<long, int>();
        for (var i = 1; i < ticks.Count; i++)
        {
            var interval = ticks[i] - ticks[i - 1];
            intervals[interval] = intervals.GetValueOrDefault(interval) + 1;
        }
        var usual = intervals.MaxBy(p => p.Value).Key;
        if (usual <= 0)
            return true;
        var gaps = 0;
        foreach (var (interval, count) in intervals)
        {
            var multiple = (long)Math.Round((double)interval / usual);
            if (multiple < 1 || Math.Abs(interval - multiple * usual) > multiple)
                return true;
            if (multiple > 1)
                gaps += count;
        }
        return gaps > (ticks.Count - 1) / 100;
    }

    private static double? ParseSeconds(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    /// <summary>"24000/1001" → (24000, 1001); "0/0" (unknown) → null.</summary>
    private static (int?, int?)? Rate(string? text)
    {
        var parts = text?.Split('/');
        if (parts is not [var n, var d] || !int.TryParse(n, out var num) || !int.TryParse(d, out var den) || num <= 0 || den <= 0)
            return null;
        return (num, den);
    }

    /// <summary>Clockwise degrees; ffprobe reports the display-matrix rotation counter-clockwise.</summary>
    /// <summary>Format name independent of ffmpeg's codec naming.</summary>
    private static string? ImageFormat(string? codec) => codec switch
    {
        null => null,
        "mjpeg" or "jpegls" => "JPEG",
        "png" or "apng" => "PNG",
        "webp" => "WebP",
        "gif" => "GIF",
        "bmp" => "BMP",
        "tiff" => "TIFF",
        "av1" => "AVIF",
        "hevc" => "HEIF",
        "jpegxl" => "JPEG XL",
        _ => codec.ToUpperInvariant(),
    };

    /// <summary>Bits per channel, from ffmpeg's pixel format name.</summary>
    private static int? BitDepth(string? pixelFormat) => pixelFormat switch
    {
        null => null,
        "monob" or "monow" => 1,
        _ when pixelFormat.Contains("16") || pixelFormat.Contains("48") || pixelFormat.Contains("64") => 16,
        _ when pixelFormat.Contains("12") => 12,
        _ when pixelFormat.Contains("10") => 10,
        _ => 8,
    };

    private static bool? HasAlpha(string? pixelFormat) => pixelFormat switch
    {
        null => null,
        _ => pixelFormat.StartsWith("ya", StringComparison.Ordinal) || pixelFormat.StartsWith("yuva", StringComparison.Ordinal) ||
             pixelFormat.StartsWith("gbrap", StringComparison.Ordinal) ||
             pixelFormat.Contains("rgba") || pixelFormat.Contains("bgra") || pixelFormat.Contains("argb") || pixelFormat.Contains("abgr"),
    };

    /// <summary>EXIF orientation for a clockwise rotation; null when there is none (EXIF absent or 1).</summary>
    private static int? Orientation(int? rotation) => rotation switch
    {
        90 => 6,
        180 => 3,
        270 => 8,
        _ => null,
    };

    private static int? Rotation(JsonElement stream, JsonElement tags)
    {
        if (stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var degrees))
                    return (int)(((-Math.Round(degrees)) % 360 + 360) % 360);
            }
        }
        return Int(tags, "rotate");
    }

    private static bool Flag(JsonElement stream, string name) =>
        stream.TryGetProperty("disposition", out var d) && Int(d, name) == 1;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static long? Long(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
            return null;
        // ffprobe writes some numbers (bit_rate, sample_rate) as strings.
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return n;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : null;
    }

    private static int? Int(JsonElement e, string name) => Long(e, name) is { } v ? (int)v : null;
}
