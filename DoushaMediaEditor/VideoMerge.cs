using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DoushaMediaEditor;

/// <param name="Signature">What has to be equal for the packets of two files to go into one track.</param>
public sealed record MergeTrack(int Index, string Type, string Codec, string Signature, string? Language, string? Title, bool IsDefault, bool IsForced,
    string TimeBase);

/// <summary>A file to be merged: its tracks without covers, attachments and data.</summary>
/// <param name="FrameRate">Frames per second, 0 when unknown.</param>
public sealed record MergeSource(string Path, double Duration, int Width, int Height, int Rotation, string PixelFormat, double FrameRate,
    IReadOnlyList<MergeTrack> Tracks, IReadOnlyList<(int Index, string Name)> Attachments)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public MergeTrack? Video => Tracks.FirstOrDefault(t => t.Type == "video");
    public IEnumerable<MergeTrack> Of(string type) => Tracks.Where(t => t.Type == type);
}

/// <summary>
/// Puts videos one after another without encoding: the packets are copied, and every source file becomes a chapter named
/// after it. Only for files whose picture and audio have the same format.
/// </summary>
public static class VideoMerge
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<MergeSource> ReadAsync(string path, CancellationToken ct)
    {
        var text = new StringBuilder();
        await MediaTracks.RunAsync("ffprobe", ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], l => text.AppendLine(l), ct);
        using var doc = JsonDocument.Parse(text.ToString());
        var tracks = new List<MergeTrack>();
        var attachments = new List<(int, string)>();
        int width = 0, height = 0, rotation = 0;
        var pixels = "";
        var frameRate = 0.0;
        foreach (var s in MediaTracks.Items(doc.RootElement, "streams"))
        {
            var index = (int)MediaTracks.Number(s, "index");
            var type = MediaTracks.Str(s, "codec_type") ?? "";
            var codec = MediaTracks.Str(s, "codec_name") ?? "";
            var tags = s.TryGetProperty("tags", out var t) ? t : default;
            var flags = s.TryGetProperty("disposition", out var d) ? d : default;
            if (type == "attachment")
                attachments.Add((index, MediaTracks.Str(tags, "filename") ?? ""));
            if (type is not ("video" or "audio" or "subtitle") || MediaTracks.Number(flags, "attached_pic") == 1)
                continue;
            var signature = codec;
            if (type == "audio")
                signature = $"{codec} {MediaTracks.Str(s, "profile")} {MediaTracks.Str(s, "sample_rate")} {MediaTracks.Number(s, "channels").ToString(Inv)}";
            else if (type == "video" && width == 0)
            {
                width = (int)MediaTracks.Number(s, "width");
                height = (int)MediaTracks.Number(s, "height");
                pixels = MediaTracks.Str(s, "pix_fmt") ?? "";
                frameRate = Rate(MediaTracks.Str(s, "avg_frame_rate")) is > 0 and var average ? average : Rate(MediaTracks.Str(s, "r_frame_rate"));
                foreach (var side in MediaTracks.Items(s, "side_data_list"))
                    rotation = side.TryGetProperty("rotation", out var r) && r.TryGetInt32(out var angle) ? angle : rotation;
            }
            tracks.Add(new MergeTrack(index, type, codec, signature, MediaTracks.Str(tags, "language"), MediaTracks.Str(tags, "title"),
                MediaTracks.Number(flags, "default") == 1, MediaTracks.Number(flags, "forced") == 1, MediaTracks.Str(s, "time_base") ?? ""));
        }
        var format = doc.RootElement.TryGetProperty("format", out var f) ? f : default;
        if (!double.TryParse(MediaTracks.Str(format, "duration"), NumberStyles.Float, Inv, out var duration) || duration <= 0)
            throw new InvalidOperationException("读不到时长");
        if (width == 0)
            throw new InvalidOperationException("没有视频画面");
        return new MergeSource(path, duration, width, height, rotation, pixels, frameRate, tracks, attachments);

        static double Rate(string? text) =>
            text?.Split('/') is [var a, var b] && double.TryParse(a, NumberStyles.Float, Inv, out var num) && double.TryParse(b, NumberStyles.Float, Inv, out var den) && den > 0
                ? num / den : 0;
    }

    /// <summary>Why these files cannot be merged without encoding; null when they can.</summary>
    public static string? Problem(IReadOnlyList<MergeSource> sources)
    {
        if (sources.Count < 2)
            return "至少需要两个视频";
        var first = sources[0];
        if (sources.FirstOrDefault(s => (s.Width, s.Height) != (first.Width, first.Height)) is { } size)
            return $"分辨率不同，暂时不能输出：{first.Name} 是 {first.Width}×{first.Height}，{size.Name} 是 {size.Width}×{size.Height}";
        if (sources.FirstOrDefault(s => s.Rotation != first.Rotation) is { } turned)
            return $"画面方向不同，暂时不能输出：{turned.Name}";
        if (sources.FirstOrDefault(s => s.Video!.Codec != first.Video!.Codec || s.PixelFormat != first.PixelFormat) is { } codec)
            return $"视频编码不同，不转码无法合并：{first.Name} 是 {Describe(first)}，{codec.Name} 是 {Describe(codec)}";
        if (sources.FirstOrDefault(s => !s.Of("audio").Select(a => a.Signature).SequenceEqual(first.Of("audio").Select(a => a.Signature))) is { } audio)
            return $"音轨的数量或格式不同，不转码无法合并：{audio.Name}";
        // The concat demuxer pairs the tracks by their position in the file.
        if (sources.Any(s => !Kept(sources).Select(k => k.Index).SequenceEqual(Kept(sources, s).Select(k => k.Index))))
            return "轨道顺序不同，不转码无法合并";
        return null;

        static string Describe(MergeSource s) => $"{s.Video!.Codec.ToUpperInvariant()} {s.PixelFormat}";
    }

    /// <summary>Something of the files that will not be in the result; null when nothing is missing.</summary>
    public static string? Notice(IReadOnlyList<MergeSource> sources) =>
        sources.Any(s => s.Of("subtitle").Any()) && !SubtitlesFit(sources) ? "各文件的字幕轨不一致，输出不含字幕" : null;

    /// <summary>MP4 when all files are, else Matroska.</summary>
    public static string ExtensionFor(IReadOnlyList<MergeSource> sources) =>
        sources.All(s => Path.GetExtension(s.Path).ToLowerInvariant() is ".mp4" or ".m4v") ? ".mp4" : ".mkv";

    private static bool SubtitlesFit(IReadOnlyList<MergeSource> sources)
    {
        var wanted = sources[0].Of("subtitle").Select(t => t.Signature).ToList();
        return sources.All(s => s.Of("subtitle").Select(t => t.Signature).SequenceEqual(wanted))
               && (ExtensionFor(sources) == ".mp4" || !wanted.Contains("mov_text"));
    }

    private static List<MergeTrack> Kept(IReadOnlyList<MergeSource> sources, MergeSource? of = null)
    {
        var s = of ?? sources[0];
        return [s.Video!, .. s.Of("audio"), .. SubtitlesFit(sources) ? s.Of("subtitle") : []];
    }

    /// <summary>Writes next to <paramref name="output"/> and moves it there once it has been checked; the sources are only read.</summary>
    public static async Task MergeAsync(IReadOnlyList<MergeSource> sources, string output, string workDirectory, Action<double>? onProgress, CancellationToken ct)
    {
        if (Problem(sources) is { } problem)
            throw new InvalidOperationException(problem);
        if (sources.Any(s => EditorOutput.SamePath(s.Path, output)))
            throw new InvalidOperationException("不能覆盖要合并的文件");
        var mp4 = Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        var temp = Path.Combine(workDirectory, "merge", Guid.NewGuid().ToString("N"));
        var part = $"{output}.{Guid.NewGuid().ToString("N")[..8]}.part";
        Directory.CreateDirectory(temp);
        try
        {
            var kept = Kept(sources);
            var inBand = kept[0].Codec == "hevc" && await ParametersDifferAsync(sources, ct);
            // The concat demuxer reads the times of every file in the first one's time base.
            var copies = inBand || sources.Any(s => !Kept(sources, s).Select(t => t.TimeBase).SequenceEqual(kept.Select(t => t.TimeBase)));
            var copyFrom = copies ? 0.5 : 0;
            var files = copies ? await CopiesAsync(sources, inBand, mp4, temp, p => onProgress?.Invoke(copyFrom * p), ct)
                : sources.Select(s => s.Path).ToList();

            // The same lengths place the files and their chapters.
            var starts = new List<double>();
            var total = 0.0;
            var list = new StringBuilder("ffconcat version 1.0\n");
            var chapters = new List<ChapterEntry>();
            foreach (var s in sources)
            {
                starts.Add(total);
                list.Append(Inv, $"file 'file:{Path.GetFullPath(files[chapters.Count]).Replace("'", @"'\''")}'\nduration {s.Duration:0.######}\n");
                chapters.Add(new ChapterEntry(chapters.Count, "1/1000", Ms(total), Ms(total + s.Duration), total, Path.GetFileNameWithoutExtension(s.Path)));
                total += s.Duration;
            }
            var listFile = Path.Combine(temp, "list.txt");
            var chapterFile = Path.Combine(temp, "chapters.txt");
            await File.WriteAllTextAsync(listFile, list.ToString(), new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(chapterFile, MediaTracks.ChapterText(chapters), new UTF8Encoding(false), ct);

            List<string> args = ["-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-nostats",
                "-f", "concat", "-safe", "0", "-i", listFile, "-f", "ffmetadata", "-i", chapterFile];
            // Fonts for ASS subtitles.
            var fonts = mp4 ? [] : sources.SelectMany(s => s.Attachments.Where(a => a.Name.Length > 0).Select(a => (Source: s, a.Index, a.Name)))
                .DistinctBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var fontFiles = fonts.Select(f => f.Source).Distinct().ToList();
            foreach (var s in fontFiles)
                args.AddRange(["-i", s.Path]);
            for (var i = 0; i < kept.Count; i++)
                args.AddRange(["-map", $"0:{(copies ? i : kept[i].Index).ToString(Inv)}"]);
            foreach (var f in fonts)
                args.AddRange(["-map", $"{(fontFiles.IndexOf(f.Source) + 2).ToString(Inv)}:{f.Index.ToString(Inv)}"]);
            args.AddRange(["-c", "copy", "-map_metadata", "1", "-map_metadata:s", "-1", "-map_chapters", "1"]);
            for (var i = 0; i < kept.Count; i++)
            {
                var n = i.ToString(Inv);
                if (kept[i].Language is { } language)
                    args.AddRange([$"-metadata:s:{n}", "language=" + language]);
                if (kept[i].Title is { } title)
                    args.AddRange([$"-metadata:s:{n}", "title=" + title]);
                var flags = string.Join('+', new[] { kept[i].IsDefault ? "default" : null, kept[i].IsForced ? "forced" : null }.OfType<string>());
                args.AddRange([$"-disposition:{n}", flags.Length > 0 ? flags : "0"]);
            }
            for (var i = 0; i < fonts.Count; i++)
                args.AddRange([$"-metadata:s:{(kept.Count + i).ToString(Inv)}", "filename=" + fonts[i].Name]);
            if (mp4 && kept[0].Codec == "hevc")
                args.AddRange(["-tag:v", inBand ? "hev1" : "hvc1"]);
            args.AddRange([.. mp4 ? new[] { "-movflags", "+faststart", "-f", "mp4" } : ["-default_mode", "passthrough", "-f", "matroska"], part]);
            await MediaTracks.RunAsync("ffmpeg", args, line =>
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us >= 0)
                    onProgress?.Invoke(copyFrom + (0.98 - copyFrom) * Math.Min(1, us / 1e6 / total));
            }, ct);

            await CheckAsync(sources, part, starts, total, kept.Count, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(part, output, overwrite: true);
            onProgress?.Invoke(1);
        }
        finally
        {
            try { File.Delete(part); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warning("Edit", $"删除 {part} 失败：{e.Message}"); }
            try { Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The concat demuxer keeps only the first file's HEVC parameter sets (for H.264 it writes each file's into the stream).</summary>
    private static async Task<bool> ParametersDifferAsync(IReadOnlyList<MergeSource> sources, CancellationToken ct)
    {
        var sets = new HashSet<string>();
        foreach (var s in sources)
        {
            var hash = "";
            await MediaTracks.RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-i", s.Path, "-map", $"0:{s.Video!.Index.ToString(Inv)}", "-c", "copy",
                "-frames:v", "1", "-bsf:v", "hevc_mp4toannexb,filter_units=pass_types=32-34", "-f", "md5", "-"], l => hash += l, ct);
            sets.Add(hash);
        }
        return sets.Count > 1;
    }

    /// <summary>
    /// Copies of the files that hold only the kept tracks, all with the same time bases; <paramref name="inBand"/>: with their
    /// parameter sets in front of every key frame.
    /// </summary>
    private static async Task<List<string>> CopiesAsync(IReadOnlyList<MergeSource> sources, bool inBand, bool mp4, string directory,
        Action<double> onProgress, CancellationToken ct)
    {
        List<string> options = ["-c", "copy", "-map_chapters", "-1"];
        if (inBand)
            options.AddRange(["-bsf:v", "hevc_mp4toannexb"]);
        // Matroska always counts milliseconds, MP4 audio the samples.
        if (mp4)
            options.AddRange(["-video_track_timescale", CommonTimescale(sources.Select(s => s.Video!.TimeBase)).ToString(Inv)]);
        var files = new List<string>();
        var total = sources.Sum(s => s.Duration);
        var done = 0.0;
        foreach (var s in sources)
        {
            var file = Path.Combine(directory, files.Count.ToString(Inv) + (mp4 ? ".mp4" : ".mkv"));
            await MediaTracks.RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-i", s.Path,
                .. Kept(sources, s).SelectMany(t => new[] { "-map", $"0:{t.Index.ToString(Inv)}" }), .. options, file],
                line =>
                {
                    if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us >= 0)
                        onProgress(Math.Min(1, (done + us / 1e6) / total));
                }, ct);
            files.Add(file);
            done += s.Duration;
        }
        return files;
    }

    /// <summary>Ticks per second in which the times of all "1/n" time bases are whole; 90000 when there is no reasonable one.</summary>
    internal static int CommonTimescale(IEnumerable<string> timeBases)
    {
        long common = 1;
        foreach (var text in timeBases.Distinct())
        {
            if (!text.StartsWith("1/", StringComparison.Ordinal) || !int.TryParse(text.AsSpan(2), NumberStyles.None, Inv, out var scale) || scale <= 0)
                return 90000;
            common *= scale / (long)System.Numerics.BigInteger.GreatestCommonDivisor(common, scale);
            if (common > 100_000_000)
                return 90000;
        }
        return (int)common;
    }

    private static long Ms(double seconds) => (long)Math.Round(seconds * 1000);

    /// <summary>Length, tracks and chapters are as planned, and the picture decodes across every join.</summary>
    private static async Task CheckAsync(IReadOnlyList<MergeSource> sources, string file, List<double> starts, double total, int tracks, CancellationToken ct)
    {
        var merged = await ReadAsync(file, ct);
        var chapters = (await MediaTracks.ReadAsync(file, ct)).Chapters.Count;
        if (merged.Tracks.Count != tracks || chapters != sources.Count || Math.Abs(merged.Duration - total) > 1 + 0.1 * sources.Count)
            throw new InvalidOperationException("合并后的文件与原文件不一致");
        foreach (var start in starts.Skip(1))
        {
            // Not the null muxer: it also complains about frames with equal times, as at a join or after a change of frame rate.
            var errors = await MediaTracks.RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-ss", Math.Max(0, start - 0.5).ToString("0.###", Inv), "-i", file,
                "-map", "0:v:0", "-t", "1.5", "-fps_mode", "passthrough", "-f", "md5", "-"], null, ct);
            if (errors.Length > 0)
                throw new InvalidOperationException($"这些视频的编码参数不兼容，不转码无法合并：{errors}");
        }
    }
}
