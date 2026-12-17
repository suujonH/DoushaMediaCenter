using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <param name="Encode">The kept whole-file encode (video only is used).</param>
/// <param name="Directory">Working directory: seg/ (temporary), out/ (the package) and package.json.</param>
public sealed record PackageInput(string Sha256, string JobId, string Source, string Encode, VideoRung Rung, int SegmentSeconds,
    IReadOnlyList<AudioRendition> Audio, IReadOnlyList<SubtitleRendition> Subtitles, string Directory);

/// <summary>
/// Packages a kept whole-file encode plus the source's audio and subtitles into the Worker's output layout, without
/// encoding video again. Layout: out/video/&lt;id&gt;.mp4|.m3u8, out/audio/&lt;n&gt;.mp4|.m3u8, out/subs, out/bitrate.json.
/// </summary>
public static class AdoptPackager
{
    public const string PackageFile = "package.json";

    public static string OutDir(string directory) => Path.Combine(directory, "out");

    public static PackageManifest? Load(string directory)
    {
        try
        {
            var path = Path.Combine(directory, PackageFile);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), ProtocolJson.Options)
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    public static async Task<PackageManifest> RunAsync(PackageInput input, Action<double, string> onProgress, CancellationToken ct)
    {
        if (Directory.Exists(input.Directory))
            Directory.Delete(input.Directory, recursive: true);
        var segRoot = Path.Combine(input.Directory, "seg");
        var outDir = OutDir(input.Directory);
        Directory.CreateDirectory(segRoot);
        Directory.CreateDirectory(outDir);
        if (!File.Exists(input.Encode))
            throw new InvalidOperationException("整片编码文件不存在");
        if (!File.Exists(input.Source))
            throw new InvalidOperationException("找不到源文件");

        var probe = await PackageProbe.RunAsync(input.Source, ct);
        var video = probe.Video ?? throw new InvalidOperationException("源文件没有视频流");
        var duration = Math.Max(0.001, probe.DurationSeconds);
        var seg = Math.Max(1, input.SegmentSeconds);
        var rung = input.Rung;
        if (rung.Codec is not ("h264" or "h265"))
            throw new NotSupportedException($"不支持的视频编码 {rung.Codec}");
        if (rung.Id.IndexOfAny(['/', '\\', '.']) >= 0)
            throw new ArgumentException($"非法的阶梯 id {rung.Id}");

        // ---- video: lossless wrap of the kept encode ----
        onProgress(0, "封装视频");
        var videoDir = Path.Combine(segRoot, "video", rung.Id);
        Directory.CreateDirectory(videoDir);
        await RunFfmpegAsync(PackageArgs.VideoCopy(input.Encode, rung.Codec, seg, videoDir), duration,
            p => onProgress(0.10 * p, "封装视频"), ct);
        onProgress(0.10, "封装视频");

        // ---- audio: per track, loudness measured first, then loudnorm ----
        var audioStreams = probe.Audio;
        var audioDirs = new List<(AudioRendition Plan, PackageStream Source, int Kbps, int Channels, double? Loudness, string Dir)>();
        for (var i = 0; i < input.Audio.Count; i++)
        {
            var a = input.Audio[i];
            if (a.TrackIndex < 0 || a.TrackIndex >= audioStreams.Count)
                throw new InvalidOperationException($"源文件没有音轨 {a.TrackIndex}");
            var dir = Path.Combine(segRoot, "audio", a.TrackIndex.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            var src = audioStreams[a.TrackIndex];
            var sourceBitRate = src.BitRate;
            var channels = src.Channels > 0 ? Math.Min(Math.Max(1, a.Channels), src.Channels) : Math.Max(1, a.Channels);
            var baseP = 0.10 + 0.70 * i / input.Audio.Count;
            var step = 0.70 / input.Audio.Count;
            var text = $"音频 {i + 1}/{input.Audio.Count}";
            onProgress(baseP, text);

            async Task<(int Kbps, LoudnessMeasure? Measure)> EncodeAsync(string file, AudioRendition track, bool reframed)
            {
                // First pass: loudness measure, and the real bit rate when the container does not state it.
                LoudnessMeasure? loudness = null;
                if (a.Normalize || sourceBitRate is null)
                {
                    var (exit, stderr) = await QualityProbe.RunToolAsync("ffmpeg.exe",
                        PackageArgs.AudioAnalyze(file, track, a.Normalize, reframed), null, _ => { }, ct);
                    if (exit != 0)
                        throw new InvalidOperationException($"音轨 {a.TrackIndex} 分析失败：{QualityProbe.Tail(stderr)}");
                    if (sourceBitRate is null && Loudness.ParseCopiedBytes(stderr) is { } bytes)
                        sourceBitRate = (long)(bytes * 8 / duration);
                    if (a.Normalize)
                    {
                        loudness = Loudness.Parse(stderr);
                        if (loudness is null)
                            Log.Warning("Adopt", $"音轨 {a.TrackIndex} 无法测量响度（静音？），不做归一化");
                    }
                }

                var rate = Loudness.CapKbps(a.Kbps, sourceBitRate);
                onProgress(baseP + step / 3, text);
                await RunFfmpegAsync(PackageArgs.Audio(file, track, rate, channels, loudness, seg, dir, reframed), duration,
                    p => onProgress(baseP + step / 3 + p * step * 2 / 3, text), ct);
                return (rate, loudness);
            }

            int kbps;
            LoudnessMeasure? measure;
            try
            {
                (kbps, measure) = await EncodeAsync(input.Source, a, reframed: false);
            }
            catch (InvalidOperationException e) when (src.CodecName == "aac")
            {
                Log.Warning("Adopt", $"音轨 {a.TrackIndex} 有损坏的数据，跳过损坏处重试：{e.Message}");
                var reframed = Path.Combine(segRoot, $"audio{a.TrackIndex}.ts");
                await RunFfmpegAsync(PackageArgs.AudioReframe(input.Source, a.TrackIndex, reframed), duration, _ => { }, ct);
                Directory.Delete(dir, recursive: true);
                Directory.CreateDirectory(dir);
                (kbps, measure) = await EncodeAsync(reframed, a with { TrackIndex = 0 }, reframed: true);
            }

            audioDirs.Add((a, src, kbps, channels, measure is null ? null : a.LoudnessTarget, dir));
        }

        // ---- subtitles ----
        onProgress(0.80, "字幕");
        var subtitleStreams = probe.Subtitles;
        var subtitles = new List<(int TrackIndex, string Format, PackageStream Source, string File)>();
        foreach (var s in input.Subtitles)
        {
            if (s.TrackIndex < 0 || s.TrackIndex >= subtitleStreams.Count)
                throw new InvalidOperationException($"源文件没有字幕 {s.TrackIndex}");
            var src = subtitleStreams[s.TrackIndex];
            var pgs = PackageArgs.IsPgs(src.CodecName);
            if (!pgs && PackageArgs.IsBitmap(src.CodecName))
            {
                Log.Warning("Adopt", $"字幕 {s.TrackIndex} 是 {src.CodecName} 图形字幕，无法转换，已跳过");
                continue;
            }

            var file = Path.Combine(outDir, "subs", s.TrackIndex.ToString(CultureInfo.InvariantCulture) + (pgs ? ".sup" : ".vtt"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            await RunFfmpegAsync(PackageArgs.Subtitle(input.Source, s.TrackIndex, pgs, tmp), duration, _ => { }, ct);
            File.Move(tmp, file, true);
            subtitles.Add((s.TrackIndex, pgs ? "pgs" : "webvtt", src, file));
        }

        // ---- merge ----
        onProgress(0.85, "合并");
        var m = SegmentMerger.Merge(videoDir, Path.Combine(outDir, "video", rung.Id + ".mp4"), Path.Combine(outDir, "video", rung.Id + ".m3u8"));
        var (w, h) = PackageArgs.OutputSize(rung, video.Width, video.Height);
        var codecs = CodecStrings.Video(rung.Codec, m.Init, h);

        var audioMerged = new List<(AudioRendition Plan, PackageStream Source, int Kbps, int Channels, double? Loudness, MergedOutput Merged)>();
        foreach (var a in audioDirs)
        {
            var name = a.Plan.TrackIndex.ToString(CultureInfo.InvariantCulture);
            var merged = SegmentMerger.Merge(a.Dir, Path.Combine(outDir, "audio", name + ".mp4"), Path.Combine(outDir, "audio", name + ".m3u8"));
            audioMerged.Add((a.Plan, a.Source, a.Kbps, a.Channels, a.Loudness, merged));
        }

        var bitrateFile = Path.Combine(outDir, "bitrate.json");
        File.WriteAllText(bitrateFile, JsonSerializer.Serialize(BitrateMap.Build(
            [(rung.Id, m)], audioMerged.Select(a => (a.Plan.TrackIndex, a.Merged)).ToList()), ProtocolJson.Options));
        onProgress(0.98, "合并");

        string Key(string file) => Path.GetRelativePath(outDir, file).Replace('\\', '/');
        var manifest = new PackageManifest
        {
            JobId = input.JobId,
            SourceSha256 = input.Sha256,
            DurationMs = (long)Math.Round(probe.DurationSeconds * 1000),
            Video =
            [
                new PackageVideo
                {
                    Id = rung.Id,
                    Codec = rung.Codec,
                    Width = w,
                    Height = h,
                    FrameRate = Math.Round(rung.Fps ?? video.FrameRate, 3),
                    BitRate = m.BitRate,
                    PeakBitRate = m.PeakBitRate,
                    Key = Key(m.File),
                    PlaylistKey = Key(m.Playlist),
                    Codecs = codecs,
                    Size = m.Size,
                },
            ],
            Audio = audioMerged.Select(a => new PackageAudio
            {
                TrackIndex = a.Plan.TrackIndex,
                Codec = a.Plan.Codec,
                Channels = a.Channels,
                BitRate = a.Kbps * 1000L,
                Language = a.Source.Language,
                Title = a.Source.Title,
                IsDefault = a.Source.IsDefault,
                Key = Key(a.Merged.File),
                PlaylistKey = Key(a.Merged.Playlist),
                Codecs = CodecStrings.Audio(a.Plan.Codec),
                Loudness = a.Loudness,
                Size = a.Merged.Size,
            }).ToList(),
            Subtitles = subtitles.Select(s => new PackageSubtitle
            {
                TrackIndex = s.TrackIndex,
                Format = s.Format,
                Language = s.Source.Language,
                Title = s.Source.Title,
                IsDefault = s.Source.IsDefault,
                IsForced = s.Source.IsForced,
                Key = Key(s.File),
                Size = new FileInfo(s.File).Length,
            }).ToList(),
            BitrateKey = Key(bitrateFile),
            Files = [],
        };

        // package.json sits outside out/, so it is never uploaded.
        File.WriteAllText(Path.Combine(input.Directory, PackageFile), JsonSerializer.Serialize(manifest, ProtocolJson.Options));
        try { Directory.Delete(segRoot, recursive: true); }
        catch (IOException) { }
        onProgress(1, "完成");
        return manifest;
    }

    private static async Task RunFfmpegAsync(IReadOnlyList<string> args, double duration, Action<double> onShare, CancellationToken ct)
    {
        var (exit, error) = await QualityProbe.RunToolAsync("ffmpeg.exe", args, null, line =>
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                onShare(Math.Clamp(us / 1e6 / duration, 0, 1));
        }, ct);
        if (exit != 0)
            throw new InvalidOperationException($"ffmpeg 失败：{QualityProbe.Tail(error)}");
    }
}
