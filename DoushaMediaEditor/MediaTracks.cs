using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DoushaMedia.Shared;

namespace DoushaMediaEditor;

public sealed record CoverTrack(int StreamIndex, string Codec, int Width, int Height, string? FileName, string? MimeType);

/// <param name="Start">In units of <paramref name="TimeBase"/> ("1/1000").</param>
public sealed record ChapterEntry(int Index, string TimeBase, long Start, long End, double StartSeconds, string? Title);

public sealed record AudioTrack(int StreamIndex, string Codec, int Channels, string? Layout, string? Language, string? Title, bool IsDefault);

/// <summary>
/// The covers, chapters and audio tracks of a video file, and dropping some of them from the file itself: everything else is
/// copied as it is (no encoding) into a file next to the original, compared with it stream by stream, and only then put in its place.
/// </summary>
public sealed class MediaTracks
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private sealed record Stream(int Index, string Type, string Tag);

    private IReadOnlyList<Stream> _streams = [];

    public string Format { get; private init; } = "";
    public double Duration { get; private init; }
    public IReadOnlyList<CoverTrack> Covers { get; private init; } = [];
    public IReadOnlyList<ChapterEntry> Chapters { get; private init; } = [];
    public IReadOnlyList<AudioTrack> Audio { get; private init; } = [];

    private bool IsMatroska => Format.Contains("matroska", StringComparison.Ordinal);

    public static async Task<MediaTracks> ReadAsync(string path, CancellationToken ct)
    {
        var text = new StringBuilder();
        await RunAsync("ffprobe", ["-v", "error", "-show_streams", "-show_chapters", "-show_format", "-of", "json", path], l => text.AppendLine(l), ct);
        using var doc = JsonDocument.Parse(text.ToString());
        var root = doc.RootElement;
        var streams = new List<Stream>();
        var covers = new List<CoverTrack>();
        var audio = new List<AudioTrack>();
        foreach (var s in Items(root, "streams"))
        {
            var index = (int)Number(s, "index");
            var type = Str(s, "codec_type") ?? "";
            var codec = Str(s, "codec_name") ?? "";
            var tags = s.TryGetProperty("tags", out var t) ? t : default;
            var flags = s.TryGetProperty("disposition", out var d) ? d : default;
            streams.Add(new Stream(index, type, Str(s, "codec_tag_string") ?? ""));
            if (type == "video" && Number(flags, "attached_pic") == 1)
                covers.Add(new CoverTrack(index, codec, (int)Number(s, "width"), (int)Number(s, "height"), Str(tags, "filename"), Str(tags, "mimetype")));
            else if (type == "audio")
                audio.Add(new AudioTrack(index, codec, (int)Number(s, "channels"), Str(s, "channel_layout"), Str(tags, "language"),
                    Str(tags, "title"), Number(flags, "default") == 1));
        }
        var chapters = Items(root, "chapters").Select((c, i) => new ChapterEntry(i, Str(c, "time_base") ?? "1/1000", Number(c, "start"), Number(c, "end"),
            double.TryParse(Str(c, "start_time"), NumberStyles.Float, Inv, out var at) ? at : 0,
            c.TryGetProperty("tags", out var ct2) ? Str(ct2, "title") : null)).ToList();
        var format = root.TryGetProperty("format", out var f) ? f : default;
        return new MediaTracks
        {
            _streams = streams, Covers = covers, Audio = audio, Chapters = chapters, Format = Str(format, "format_name") ?? "",
            Duration = double.TryParse(Str(format, "duration"), NumberStyles.Float, Inv, out var length) ? length : 0,
        };
    }

    /// <summary>
    /// Rewrites <paramref name="path"/> with only the given covers and audio tracks (stream indexes) and chapters (indexes).
    /// Until the new file has been checked the original is untouched, and any failure or cancellation leaves it that way.
    /// </summary>
    /// <param name="beforeReplace">Called right before the original is replaced, to let go of it.</param>
    public async Task SaveAsync(string path, IReadOnlySet<int> covers, IReadOnlySet<int> chapters, IReadOnlySet<int> audio, string workDirectory,
        Action<double>? onProgress, Action? beforeReplace, CancellationToken ct)
    {
        var muxer = Muxer(path);
        var before = new FileInfo(path);
        var (size, written) = (before.Length, before.LastWriteTimeUtc);
        var temp = Path.Combine(workDirectory, "tracks", Guid.NewGuid().ToString("N"));
        var part = $"{path}.{Guid.NewGuid().ToString("N")[..8]}.part";
        Directory.CreateDirectory(temp);
        try
        {
            var keptCovers = Covers.Where(c => covers.Contains(c.StreamIndex)).ToList();
            var keptChapters = Chapters.Where(c => chapters.Contains(c.Index)).ToList();
            var keptAudio = Audio.Count(a => audio.Contains(a.StreamIndex));
            var dropped = Covers.Select(c => c.StreamIndex).Except(covers).Concat(Audio.Select(a => a.StreamIndex).Except(audio)).ToHashSet();

            // Matroska covers are attachments; copied as streams they would become ordinary video tracks.
            var attached = IsMatroska ? keptCovers : [];
            for (var i = 0; i < attached.Count; i++)
                await RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-y", "-i", path, "-map", $"0:{attached[i].StreamIndex.ToString(Inv)}", "-c", "copy",
                    "-frames:v", "1", "-update", "1", "-f", "image2", Path.Combine(temp, $"cover{i}")], null, ct);

            var plain = _streams.Where(s => !dropped.Contains(s.Index) && !IsChapterText(s) && s.Type != "attachment"
                                            && attached.All(c => c.StreamIndex != s.Index)).ToList();
            var attachments = _streams.Where(s => s.Type == "attachment").ToList();
            List<string> args = ["-v", "error", "-xerror", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-i", path];
            var chapterInput = keptChapters.Count == Chapters.Count ? "0" : "-1";
            if (keptChapters.Count > 0 && keptChapters.Count < Chapters.Count)
            {
                var list = Path.Combine(temp, "chapters.txt");
                await File.WriteAllTextAsync(list, ChapterText(keptChapters), new UTF8Encoding(false), ct);
                args.AddRange(["-f", "ffmetadata", "-i", list]);
                chapterInput = "1";
            }
            foreach (var s in plain.Concat(attachments))
                args.AddRange(["-map", $"0:{s.Index.ToString(Inv)}"]);
            args.AddRange(["-c", "copy", "-copy_unknown", "-map_metadata", "0", "-map_chapters", chapterInput]);
            if (IsMatroska)
                args.AddRange(["-default_mode", "passthrough"]);
            for (var i = 0; i < attached.Count; i++)
            {
                var key = $"-metadata:s:t:{(attachments.Count + i).ToString(Inv)}";
                args.AddRange(["-attach", Path.Combine(temp, $"cover{i}"), key, "filename=" + (attached[i].FileName ?? "cover" + Extension(attached[i].Codec)),
                    key, "mimetype=" + (attached[i].MimeType ?? Mime(attached[i].Codec))]);
            }
            args.AddRange([.. muxer, part]);
            // The same packets hashed on the way, to compare the new file with.
            var expected = Path.Combine(temp, "in.txt");
            args.AddRange(HashArgs(plain, expected));
            await RunAsync("ffmpeg", args, Progress(onProgress, 0, 0.75), ct);

            var after = await ReadAsync(part, ct);
            if (after.Covers.Count != keptCovers.Count || after.Audio.Count != keptAudio || after.Chapters.Count != keptChapters.Count
                || after._streams.Count(s => s.Type == "attachment") != attachments.Count)
                throw new InvalidOperationException("新文件的轨道与选择的不一致");
            var copied = after._streams.Where(s => !after.IsChapterText(s) && s.Type != "attachment"
                                                   && (!IsMatroska || after.Covers.All(c => c.StreamIndex != s.Index))).ToList();
            var actual = Path.Combine(temp, "out.txt");
            await RunAsync("ffmpeg", ["-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-nostats", "-i", part, .. HashArgs(copied, actual)],
                Progress(onProgress, 0.75, 0.25), ct);
            if (!Hashes(expected).SequenceEqual(Hashes(actual)))
                throw new InvalidOperationException("新文件的内容校验不一致");
            before.Refresh();
            if (!before.Exists || before.Length != size || before.LastWriteTimeUtc != written)
                throw new InvalidOperationException("文件在保存期间被其他程序修改");
            ct.ThrowIfCancellationRequested();

            beforeReplace?.Invoke();
            await ReplaceAsync(part, path);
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

    /// <summary>The player may hold the original for a moment after it was stopped.</summary>
    private static async Task ReplaceAsync(string part, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Replace(part, path, null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception e) when (attempt < 10 && File.Exists(part) && File.Exists(path) && e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(300);
            }
        }
    }

    /// <summary>MP4 keeps chapters as a text track; the muxer writes its own from the chapter list.</summary>
    private bool IsChapterText(Stream s) => Chapters.Count > 0 && s is { Type: "data", Tag: "text" };

    private string[] Muxer(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (IsMatroska)
            return ["-f", ext == ".webm" ? "webm" : "matroska"];
        if (Format.Contains("mp4", StringComparison.Ordinal))
            return ["-f", ext == ".mov" ? "mov" : "mp4"];
        return Format switch
        {
            "mpegts" => ext is ".m2ts" or ".mts" ? ["-f", "mpegts", "-mpegts_m2ts_mode", "1"] : ["-f", "mpegts"],
            "avi" => ["-f", "avi"],
            _ => throw new InvalidOperationException($"不支持保存这种格式：{Format}"),
        };
    }

    private static List<string> HashArgs(IEnumerable<Stream> streams, string target) =>
        [.. streams.SelectMany(s => new[] { "-map", $"0:{s.Index.ToString(Inv)}" }), "-c", "copy", "-copy_unknown", "-f", "streamhash", "-hash", "md5", target];

    /// <summary>Without the stream numbers: a muxer may order its tracks differently.</summary>
    private static IEnumerable<string> Hashes(string file) =>
        File.ReadAllLines(file).Where(l => l.Contains("MD5=", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(',') + 1)..]).Order(StringComparer.Ordinal);

    internal static string ChapterText(IEnumerable<ChapterEntry> chapters)
    {
        var text = new StringBuilder(";FFMETADATA1\n");
        foreach (var c in chapters)
        {
            text.Append(Inv, $"[CHAPTER]\nTIMEBASE={c.TimeBase}\nSTART={c.Start}\nEND={c.End}\n");
            if (c.Title is not { } title)
                continue;
            text.Append("title=");
            foreach (var ch in title.Replace("\r", ""))
            {
                if (ch is '=' or ';' or '#' or '\\' or '\n')
                    text.Append('\\');
                text.Append(ch);
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    private static string Extension(string codec) => codec == "mjpeg" ? ".jpg" : "." + codec;

    private static string Mime(string codec) => codec == "mjpeg" ? "image/jpeg" : "image/" + codec;

    private Action<string>? Progress(Action<double>? report, double from, double share) => report == null || Duration <= 0 ? null : line =>
    {
        if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us) && us >= 0)
            report(from + share * Math.Min(1, us / 1e6 / Duration));
    };

    /// <summary>Returns the last lines of what it wrote to stderr.</summary>
    internal static async Task<string> RunAsync(string tool, IEnumerable<string> args, Action<string>? onLine, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args)
            start.ArgumentList.Add(a);
        Process process;
        try
        {
            process = ChildProcess.Start(start) ?? throw new InvalidOperationException($"{tool} 未能启动");
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException($"找不到 {tool}");
        }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                    onLine?.Invoke(line);
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                // Its output file can only be deleted once it is gone.
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            var lines = (await error).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var last = string.Join(" ", lines.TakeLast(3));
            if (process.ExitCode != 0)
                throw new InvalidOperationException(last.Length > 0 ? last : $"{tool} 失败（{process.ExitCode}）");
            return last;
        }
    }

    internal static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    internal static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return null;
        // Matroska tag names keep the case they were written in.
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    internal static long Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
}
