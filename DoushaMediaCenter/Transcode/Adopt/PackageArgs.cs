using System.Globalization;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>ffmpeg command lines of a local package: lossless video wrap, audio, subtitles. Pure.</summary>
internal static class PackageArgs
{
    public const int AudioSampleRate = 48000;

    /// <summary>Samples of priming ffmpeg's AAC encoder puts before the sound.</summary>
    const int AacPrimingSamples = 1024;

    static string N(int v) => v.ToString(CultureInfo.InvariantCulture);

    static readonly string[] Head = ["-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats", "-progress", "pipe:1"];

    /// <summary>
    /// HLS muxer options: fMP4 segments kept as separate files (temp_file: a segment appears under its name only when complete).
    /// The playlist ffmpeg writes is ignored; the merger writes the byte-range one.
    /// </summary>
    public static IReadOnlyList<string> Hls(int segmentSeconds, int startNumber, string dir, string avoidNegativeTs)
    {
        // ffmpeg puts the init file next to the playlist only when it sees '/' separators.
        dir = dir.Replace('\\', '/').TrimEnd('/');
        return HlsArgs(segmentSeconds, startNumber, dir, avoidNegativeTs);
    }

    static IReadOnlyList<string> HlsArgs(int segmentSeconds, int startNumber, string dir, string avoidNegativeTs) =>
    [
        "-f", "hls", "-hls_time", N(segmentSeconds), "-hls_list_size", "0", "-hls_playlist_type", "vod",
        "-hls_segment_type", "fmp4", "-hls_flags", "independent_segments+temp_file", "-start_number", N(startNumber),
        "-avoid_negative_ts", avoidNegativeTs,
        "-hls_fmp4_init_filename", "init.mp4",
        "-hls_segment_filename", dir + "/%05d.m4s",
        dir + "/index.m3u8",
    ];

    /// <summary>
    /// The kept whole-file encode wrapped as fMP4 HLS segments without re-encoding. The encode already has a keyframe at
    /// every segment boundary, so the copy cuts where the Worker would.
    /// </summary>
    public static IReadOnlyList<string> VideoCopy(string encode, string codec, int segmentSeconds, string dir) =>
    [
        .. Head, "-i", encode, "-map", "0:v:0", "-c:v", "copy", "-tag:v", codec == "h264" ? "avc1" : "hvc1",
        "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        .. Hls(segmentSeconds, 0, dir, "disabled"),
    ];

    /// <summary>The size a rung comes out at, filling a missing side from the source's aspect.</summary>
    public static (int Width, int Height) OutputSize(VideoRung rung, int sourceWidth, int sourceHeight)
    {
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
        var aspect = sourceWidth > 0 && sourceHeight > 0 ? (double)sourceWidth / sourceHeight : 16.0 / 9;
        return (rung.Width, rung.Height) switch
        {
            ( > 0, > 0) => (rung.Width, rung.Height),
            ( > 0, _) => (rung.Width, Even(rung.Width / aspect)),
            (_, > 0) => (Even(rung.Height * aspect), rung.Height),
            _ => (Math.Max(2, sourceWidth), Math.Max(2, sourceHeight)),
        };
    }

    /// <summary>
    /// First pass: output 0 copies the track (its final stats give the source's real bit rate); with measure, output 1 runs
    /// the loudness measurement.
    /// </summary>
    /// <param name="reframed">The source is a file made with <see cref="AudioReframe"/>.</param>
    public static IReadOnlyList<string> AudioAnalyze(string source, AudioRendition audio, bool measure, bool reframed = false)
    {
        var map = $"0:a:{N(audio.TrackIndex)}";
        var args = new List<string> { "-hide_banner", "-nostdin", "-nostats" };
        if (reframed) args.AddRange(ReframedInput);
        args.AddRange(["-i", source]);
        if (measure) args.AddRange(["-filter_complex", $"[{map}]{Loudness.MeasureFilter}[ln]"]);
        args.AddRange(["-map", map, "-c:a", "copy", "-f", "null", "-"]);
        if (measure) args.AddRange(["-map", "[ln]", "-f", "null", "-"]);
        return args;
    }

    /// <summary>Keeps the sound's start time inside the transport stream, which cannot hold times before zero.</summary>
    const int ReframeOffset = 10;

    static readonly string[] ReframedInput = ["-drop_changed", "1", "-copyts", "-itsoffset", N(-ReframeOffset)];

    /// <summary>
    /// The AAC track copied into a transport stream, where every frame states its own format. A damaged frame can make the
    /// decoder believe in another channel layout: from MP4/MKV, which state the format only once, it never recovers and
    /// ffmpeg gives up; from this file it is right again at the next frame, and only the damaged ones are left out.
    /// </summary>
    public static IReadOnlyList<string> AudioReframe(string source, int trackIndex, string output) =>
    [
        .. Head, "-i", source, "-map", $"0:a:{N(trackIndex)}", "-c", "copy", "-map_metadata", "-1", "-map_chapters", "-1",
        "-output_ts_offset", N(ReframeOffset), "-muxdelay", "0", "-muxpreload", "0", "-f", "mpegts", output,
    ];

    /// <summary>Second pass (or plain encode without a measure): the track as fMP4 HLS segments in dir.</summary>
    public static IReadOnlyList<string> Audio(string source, AudioRendition audio, int kbps, int channels, LoudnessMeasure? measure,
        int segmentSeconds, string dir, bool reframed = false)
    {
        var filters = new List<string>();
        if (measure is not null) filters.Add(Loudness.ApplyFilter(audio.LoudnessTarget, audio.TruePeak, measure));
        filters.Add($"aresample={N(AudioSampleRate)}:async=1:first_pts=0");
        var aac = audio.Codec is not ("opus" or "flac");
        if (aac)
        {
            // AAC puts one frame of priming before the sound; the rendition is moved to start at zero (make_zero) and the same
            // number of samples is cut from the front, which keeps the sound in step with the picture.
            filters.Add($"atrim=start_sample={N(AacPrimingSamples)},asetpts=N/SR/TB");
        }

        var args = new List<string>(Head);
        if (reframed) args.AddRange(ReframedInput);
        args.AddRange(
        [
            "-i", source, "-map", $"0:a:{N(audio.TrackIndex)}", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-af", string.Join(',', filters),
        ]);
        args.AddRange(audio.Codec switch
        {
            "opus" => ["-c:a", "libopus", "-b:a", $"{N(kbps)}k"],
            "flac" => ["-c:a", "flac"],
            _ => ["-c:a", "aac", "-b:a", $"{N(kbps)}k"],
        });
        args.AddRange(["-ac", N(channels), "-ar", N(AudioSampleRate)]);
        args.AddRange(Hls(segmentSeconds, 0, dir, "make_zero"));
        return args;
    }

    /// <summary>A subtitle track: text to WebVTT, PGS copied as .sup.</summary>
    public static IReadOnlyList<string> Subtitle(string source, int trackIndex, bool pgs, string output) =>
    [
        "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", source,
        "-map", $"0:s:{N(trackIndex)}", "-map_metadata", "-1", "-map_chapters", "-1",
        .. pgs ? (string[])["-c:s", "copy", "-f", "sup"] : ["-c:s", "webvtt", "-f", "webvtt"],
        output,
    ];

    public static bool IsPgs(string? codec) => codec == "hdmv_pgs_subtitle";

    public static bool IsBitmap(string? codec) => codec is "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle" or "xsub";
}
