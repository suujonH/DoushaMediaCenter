using System.Diagnostics;

using System.Text;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Library;

/// <summary>What a lossless metadata rewrite does: ffmpeg options for the changes, the output container and the edits it covers.</summary>
/// <param name="Arguments">ffmpeg output options (metadata and dispositions).</param>
/// <param name="Applied">The edits written into the file; their MediaEdit rows are obsolete afterwards.</param>
/// <param name="Format">ffmpeg muxer name of the output.</param>
public sealed record RewritePlan(IReadOnlyList<string> Arguments, IReadOnlyList<MediaField> Applied, string Extension, string Format)
{
    /// <summary>FFMETADATA text with every chapter (new titles applied), or null to copy the chapters as they are.</summary>
    public string? Chapters { get; init; }

    /// <summary>Source duration in seconds, for remux progress.</summary>
    public double? Duration { get; init; }
}

/// <summary>Remuxes a media file with changed tags, languages and track flags, without re-encoding.</summary>
public static class MetadataRewriter
{
    /// <summary>The extension the rewritten file gets: transport streams become Matroska, other containers stay.</summary>
    public static string TargetExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Equals(".ts", StringComparison.OrdinalIgnoreCase) ? ".mkv" : extension;
    }

    public static async Task<RewritePlan> PlanAsync(string source, IReadOnlyDictionary<string, string?> changes, CancellationToken cancellationToken)
    {
        var probe = await Ffprobe.ProbeAsync(source, cancellationToken) ?? throw new InvalidOperationException("无法读取文件的流信息");
        var streams = await ReadStreamsAsync(source, cancellationToken);

        // ffmpeg specifier of a probed stream: type letter and ordinal among streams of that type (stays valid when data streams are left out).
        string? Specifier(int streamIndex)
        {
            var stream = streams.FirstOrDefault(s => s.Index == streamIndex);
            if (stream == null)
                return null;
            var letter = stream.Type switch { "video" => 'v', "audio" => 'a', "subtitle" => 's', _ => '\0' };
            return letter == '\0' ? null : $"{letter}:{streams.Count(s => s.Type == stream.Type && s.Index < streamIndex)}";
        }

        var arguments = new List<string>();
        var applied = new List<MediaField>();
        var tags = new List<(string Specifier, string Key, string Value, MediaField Field)>();
        var flags = new Dictionary<int, (string Specifier, HashSet<string> Current, List<MediaField> Fields)>();
        var chapterTitles = new Dictionary<int, (string Title, MediaField Field)>();
        foreach (var (key, value) in changes)
        {
            if (value == null)
                continue;
            MediaField field;
            try
            {
                field = MediaField.Parse(key);
            }
            catch (Exception e) when (e is FormatException or IndexOutOfRangeException)
            {
                throw new InvalidOperationException($"无法识别的元数据字段：{key}");
            }
            if (field.Stream == "chapter" && field.Field == "title")
            {
                chapterTitles[field.TrackIndex] = (value, field);
                continue;
            }
            if (field.Stream == "file")
            {
                arguments.AddRange(["-metadata", $"{field.Field}={value}"]);
                applied.Add(field);
                continue;
            }
            var streamIndex = field.Stream switch
            {
                "video" when field.TrackIndex == 0 => probe.Video?.StreamIndex,
                "audio" => probe.Audio.FirstOrDefault(a => a.TrackIndex == field.TrackIndex)?.StreamIndex,
                "subtitle" => probe.Subtitles?.FirstOrDefault(s => s.TrackIndex == field.TrackIndex)?.StreamIndex,
                _ => null,
            };
            if (field.Field is "language" or "title")
            {
                var specifier = streamIndex is { } i ? Specifier(i) : null;
                if (specifier == null)
                    throw new InvalidOperationException($"文件中没有 {field.Stream} 轨道 {field.TrackIndex}");
                tags.Add((specifier, field.Field, value, field));
            }
            else if (field.Field is "default" or "forced" || field.Field == "hearingimpaired" && field.Stream == "subtitle")
            {
                if (streamIndex is not { } index || Specifier(index) is not { } specifier)
                    throw new InvalidOperationException($"文件中没有 {field.Stream} 轨道 {field.TrackIndex}");
                if (!flags.TryGetValue(index, out var entry))
                    flags[index] = entry = (specifier, streams.First(s => s.Index == index).Dispositions.ToHashSet(), []);
                var name = field.Field == "hearingimpaired" ? "hearing_impaired" : field.Field;
                if (value == "1")
                    entry.Current.Add(name);
                else
                    entry.Current.Remove(name);
                entry.Fields.Add(field);
            }
            // Anything else (codec, resolution, keep…) is an output setting for transcoding, not written here.
        }

        foreach (var (specifier, key, value, field) in tags)
        {
            arguments.AddRange([$"-metadata:s:{specifier}", $"{key}={value}"]);
            applied.Add(field);
        }
        foreach (var (specifier, current, fields) in flags.Values)
        {
            arguments.AddRange([$"-disposition:{specifier}", current.Count == 0 ? "0" : string.Join('+', current.Order())]);
            applied.AddRange(fields);
        }

        string? chapterText = null;
        if (chapterTitles.Count > 0)
        {
            var chapters = await ReadChaptersAsync(source, cancellationToken);
            if (chapterTitles.Keys.Any(i => i < 0 || i >= chapters.Count))
                throw new InvalidOperationException("文件中的章节与记录不一致，请重新分析后再改");
            chapterText = ChapterMetadata(chapters, chapterTitles.ToDictionary(p => p.Key, p => p.Value.Title));
            applied.AddRange(chapterTitles.Values.Select(v => v.Field));
        }

        var extension = TargetExtension(Path.GetFileName(source));
        return new RewritePlan(arguments, applied, extension, FormatFor(extension, probe.Container))
            { Chapters = chapterText, Duration = probe.Duration };
    }

    /// <summary>A chapter as the source has it: times in ms and its tags.</summary>
    public sealed record SourceChapter(long Start, long End, IReadOnlyDictionary<string, string> Tags);

    /// <summary>FFMETADATA for all chapters: same times and tags, with the given titles (empty = no title).</summary>
    public static string ChapterMetadata(IReadOnlyList<SourceChapter> chapters, IReadOnlyDictionary<int, string> titles)
    {
        static string Escape(string s) => string.Concat(s.Select(c => c is '=' or ';' or '#' or '\\' or '\n' ? $"\\{c}" : c.ToString()));
        var text = new StringBuilder(";FFMETADATA1\n");
        for (var i = 0; i < chapters.Count; i++)
        {
            var tags = new Dictionary<string, string>(chapters[i].Tags, StringComparer.OrdinalIgnoreCase);
            if (titles.TryGetValue(i, out var title))
            {
                if (string.IsNullOrWhiteSpace(title))
                    tags.Remove("title");
                else
                    tags["title"] = title.Trim();
            }
            text.Append($"[CHAPTER]\nTIMEBASE=1/1000\nSTART={chapters[i].Start}\nEND={chapters[i].End}\n");
            foreach (var (key, value) in tags)
                text.Append($"{Escape(key)}={Escape(value)}\n");
        }
        return text.ToString();
    }

    private static async Task<List<SourceChapter>> ReadChaptersAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffprobe.exe"))
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_chapters", path },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe 未能启动");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe 无法读取章节：{(await error).Trim()}");
        using var document = JsonDocument.Parse(await output);
        var list = new List<SourceChapter>();
        if (!document.RootElement.TryGetProperty("chapters", out var chapters))
            return list;
        static long Ms(JsonElement chapter, string name) =>
            chapter.TryGetProperty(name, out var v) && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var s) ? (long)Math.Round(s * 1000) : 0;
        foreach (var chapter in chapters.EnumerateArray())
        {
            var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (chapter.TryGetProperty("tags", out var t))
                foreach (var p in t.EnumerateObject())
                    tags[p.Name] = p.Value.GetString() ?? "";
            list.Add(new SourceChapter(Ms(chapter, "start_time"), Ms(chapter, "end_time"), tags));
        }
        return list;
    }

    private static string FormatFor(string extension, string? container) => extension.ToLowerInvariant() switch
    {
        ".mkv" or ".mka" => "matroska",
        ".webm" => "webm",
        ".mp4" or ".m4v" or ".m4a" => "mp4",
        ".mov" => "mov",
        ".avi" => "avi",
        ".ts" => "mpegts",
        _ => container?.Split(',')[0] ?? throw new InvalidOperationException($"不支持封装为 {extension}"),
    };

    /// <summary>Writes <paramref name="output"/> (not in place) as a stream copy of <paramref name="source"/> with the plan applied.</summary>
    public static async Task RemuxAsync(string source, string output, RewritePlan plan, CancellationToken cancellationToken,
        Action<double>? progress = null)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffmpeg.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Changed chapter titles come from an FFMETADATA file given as a second input (chapters only).
        string? chapterFile = null;
        if (plan.Chapters != null)
        {
            chapterFile = output + ".chapters.txt";
            await File.WriteAllTextAsync(chapterFile, plan.Chapters, new UTF8Encoding(false), cancellationToken);
        }
        // Data streams (timecodes, broadcast signalling) cannot go into most containers; the probe records them only.
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-nostats", "-progress", "pipe:1", "-y", "-ignore_unknown", "-i", source })
            start.ArgumentList.Add(argument);
        if (chapterFile != null)
            foreach (var argument in new[] { "-f", "ffmetadata", "-i", chapterFile })
                start.ArgumentList.Add(argument);
        foreach (var argument in new[] { "-map", "0", "-map", "-0:d", "-map_metadata", "0", "-c", "copy", "-map_chapters", chapterFile != null ? "1" : "0" })
            start.ArgumentList.Add(argument);
        foreach (var argument in plan.Arguments)
            start.ArgumentList.Add(argument);
        // Standard tags only (readable by Windows), and no encoder or creation time of ffmpeg's own.
        start.ArgumentList.Add("-fflags");
        start.ArgumentList.Add("+bitexact");
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add(plan.Format);
        start.ArgumentList.Add(output);

        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffmpeg 未能启动");
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        var progressLines = ReadProgressAsync(process.StandardOutput, plan.Duration, progress);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            TryDelete(output);
            throw;
        }
        finally
        {
            if (chapterFile != null)
                TryDelete(chapterFile);
        }
        await progressLines;
        if (process.ExitCode != 0 || !File.Exists(output))
        {
            TryDelete(output);
            throw new InvalidOperationException($"ffmpeg 重新封装失败：{(await error).Trim()}");
        }
    }

    /// <summary>Reads ffmpeg's -progress lines: out_time_us against the duration gives the share done.</summary>
    private static async Task ReadProgressAsync(StreamReader reader, double? duration, Action<double>? progress)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (progress != null && duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan("out_time_us=".Length), out var us))
                progress(Math.Clamp(us / 1e6 / duration.Value, 0, 1));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record RawStream(int Index, string Type, IReadOnlyList<string> Dispositions);

    private static async Task<List<RawStream>> ReadStreamsAsync(string path, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Ffprobe.LocateTool("ffprobe.exe"))
        {
            ArgumentList = { "-v", "error", "-print_format", "json", "-show_streams", path },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = ChildProcess.Start(start) ?? throw new InvalidOperationException("ffprobe 未能启动");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe 无法读取文件：{(await error).Trim()}");
        using var document = JsonDocument.Parse(await output);
        var list = new List<RawStream>();
        if (document.RootElement.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var set = new List<string>();
                if (stream.TryGetProperty("disposition", out var disposition))
                    set.AddRange(disposition.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() != 0).Select(p => p.Name));
                list.Add(new RawStream(stream.GetProperty("index").GetInt32(),
                    stream.TryGetProperty("codec_type", out var type) ? type.GetString() ?? "" : "", set));
            }
        }
        return list;
    }
}
