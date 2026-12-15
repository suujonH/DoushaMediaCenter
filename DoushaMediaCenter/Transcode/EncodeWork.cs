using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Transcode;

/// <summary>What an earlier session left cannot be taken up: the encode has to start over.</summary>
internal sealed class CannotContinueException(string message) : InvalidOperationException(message);

/// <summary>
/// The folder of a whole-file encode that can go on after a crash or restart. Every ffmpeg run writes <c>runN.mp4</c>, a
/// fragmented MP4 that is readable up to its last whole fragment (keyframe to keyframe), and <c>pNNNNN.mp4</c> segments for
/// comparing. <c>progress.txt</c> lists the closed segments with their frames and scores. Continuing drops what lies behind the
/// last closed segment; <see cref="JoinAsync"/> puts the runs together without encoding again.
/// </summary>
internal sealed class EncodeWork : IDisposable
{
    private const string LogFile = "progress.txt";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _signature;
    /// <summary>The first frame of every run.</summary>
    private readonly List<int> _runs = [];
    private StreamWriter? _log;

    private EncodeWork(string directory, string signature)
    {
        Folder = directory;
        _signature = signature;
    }

    public string Folder { get; }

    public List<ProbeFrame> Frames { get; } = [];

    /// <summary>The closed segments: first frame and frame count.</summary>
    public List<(int Start, int Count)> Parts { get; } = [];

    /// <summary>Segments whose comparison is done.</summary>
    public int Compared { get; private set; }

    /// <summary>Number of segments of the finished encode; null while it is not finished.</summary>
    public int? Total { get; private set; }

    /// <summary>The file of the last run begun.</summary>
    public string RunFile => RunName(_runs.Count - 1);

    public static string PartFile(int index) => $"p{index.ToString("00000", Inv)}.mp4";

    private static string RunName(int index) => $"run{index.ToString(Inv)}.mp4";

    private string PathOf(string name) => Path.Combine(Folder, name);

    /// <summary>Takes up what an earlier session with the same <paramref name="signature"/> (one line) left, else starts empty.</summary>
    public static EncodeWork Open(string directory, string signature)
    {
        Directory.CreateDirectory(directory);
        var work = new EncodeWork(directory, signature);
        try
        {
            if (work.Load() && work.Trim())
            {
                work.Rewrite();
                return work;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or FormatException
                                       or OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            // Unreadable: start empty.
        }
        work = new EncodeWork(directory, signature);
        foreach (var file in Directory.EnumerateFiles(directory).ToList())
            File.Delete(file);
        work.Rewrite();
        return work;
    }

    public void BeginRun()
    {
        _runs.Add(Frames.Count);
        Write($"R {Frames.Count.ToString(Inv)}");
    }

    public void AddPart(IReadOnlyList<ProbeFrame> frames)
    {
        Parts.Add((Frames.Count, frames.Count));
        Frames.AddRange(frames);
        Write(PartLine(frames));
    }

    /// <summary>The scores of the segments from <see cref="Compared"/> up to <paramref name="end"/>.</summary>
    public void SetScores(int end, IReadOnlyList<float> scores)
    {
        var start = Parts[Compared].Start;
        for (var i = 0; i < scores.Count; i++)
            Frames[start + i] = Frames[start + i] with { Vmaf = scores[i] };
        Compared = end;
        Write(ScoreLine(end, scores));
    }

    /// <summary>The encoder ended well, after this many segments.</summary>
    public void End(int parts)
    {
        Total = parts;
        Write($"E {parts.ToString(Inv)}");
    }

    public void Dispose() => _log?.Dispose();

    /// <summary>Puts the frames of all runs into one fragmented MP4 and returns its name (the run's own file when there is just one).</summary>
    public async Task<string> JoinAsync(CancellationToken ct)
    {
        if (_runs.Count == 1)
            return RunName(0);
        const string joined = "joined.mp4";
        byte[]? setup = null;
        long origin = 0;
        var sequence = 1;
        await using var output = new FileStream(PathOf(joined), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        for (var i = 0; i < _runs.Count; i++)
        {
            var left = (i + 1 < _runs.Count ? _runs[i + 1] : Frames.Count) - _runs[i];
            var first = await FirstDecodeTimeAsync(PathOf(RunName(i)), ct);
            await using var input = File.OpenRead(PathOf(RunName(i)));
            long? shift = null;
            foreach (var box in Boxes(input))
            {
                if (box.Type is "ftyp" or "moov")
                {
                    var head = Read(input, box);
                    if (box.Type == "moov")
                    {
                        var own = Fmp4.SampleDescription(head);
                        if (setup != null && !setup.AsSpan().SequenceEqual(own))
                            throw new CannotContinueException("续转部分的编码参数与之前不同，无法合并");
                        setup = own;
                    }
                    if (i == 0)
                        output.Write(head);
                }
                else if (box.Type == "moof" && left > 0)
                {
                    var moof = Read(input, box);
                    if (shift == null)
                    {
                        // The first run's edit list maps its media time to the timeline, for all that follows too.
                        var offset = first - Fmp4.FirstDecodeTime(moof);
                        if (i == 0)
                            origin = offset;
                        shift = offset - origin;
                    }
                    left -= Fmp4.MoveFragment(moof, shift.Value, sequence++);
                    output.Write(moof);
                }
                else if (box.Type == "mdat" && shift != null)
                {
                    await CopyAsync(input, box, output, ct);
                    if (left <= 0)
                        break;
                }
            }
            if (left != 0)
                throw new CannotContinueException("整片编码的帧数与记录不符，无法合并");
        }
        return joined;
    }

    // ---- the log ----

    private static string PartLine(IReadOnlyList<ProbeFrame> frames)
    {
        var text = new StringBuilder("S");
        foreach (var f in frames)
            text.Append(Inv, $" {f.Time:R}:{f.Size}");
        return text.ToString();
    }

    private static string ScoreLine(int end, IReadOnlyList<float> scores)
    {
        var text = new StringBuilder("V ").Append(end.ToString(Inv));
        foreach (var s in scores)
            text.Append(Inv, $" {s:R}");
        return text.ToString();
    }

    private void Write(string line)
    {
        _log ??= new StreamWriter(new FileStream(PathOf(LogFile), FileMode.Append, FileAccess.Write, FileShare.Read)) { NewLine = "\n" };
        _log.WriteLine(line);
        _log.Flush();
    }

    private bool Load()
    {
        if (!File.Exists(PathOf(LogFile)))
            return false;
        var text = File.ReadAllText(PathOf(LogFile));
        // A line cut off by the crash does not count.
        var lines = text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0] != _signature)
            return false;
        foreach (var line in lines.Skip(1))
        {
            var words = line.Split(' ');
            switch (words[0])
            {
                case "R":
                    _runs.Add(int.Parse(words[1], Inv));
                    break;
                case "S":
                    Parts.Add((Frames.Count, words.Length - 1));
                    foreach (var word in words.Skip(1))
                    {
                        var at = word.IndexOf(':');
                        Frames.Add(new ProbeFrame(double.Parse(word[..at], Inv), int.Parse(word[(at + 1)..], Inv), float.NaN));
                    }
                    break;
                case "V":
                    var start = Parts[Compared].Start;
                    for (var i = 2; i < words.Length; i++)
                        Frames[start + i - 2] = Frames[start + i - 2] with { Vmaf = float.Parse(words[i], Inv) };
                    Compared = int.Parse(words[1], Inv);
                    break;
                case "E":
                    Total = int.Parse(words[1], Inv);
                    break;
            }
        }
        return _runs.Count > 0;
    }

    /// <summary>Drops the segments the last run's file does not hold completely. False when nothing is left.</summary>
    private bool Trim()
    {
        if (Total != null)
            return true;
        while (_runs.Count > 0)
        {
            var start = _runs[^1];
            var ends = FragmentEnds(PathOf(RunName(_runs.Count - 1)));
            while (Frames.Count > start && !ends.Contains(Frames.Count - start))
            {
                Frames.RemoveRange(Parts[^1].Start, Parts[^1].Count);
                Parts.RemoveAt(Parts.Count - 1);
            }
            if (Frames.Count > start)
                break;
            _runs.RemoveAt(_runs.Count - 1);
        }
        if (Frames.Count < 2)
            return false;
        Compared = Math.Min(Compared, Parts.Count);
        foreach (var file in Directory.EnumerateFiles(Folder, "p*.mp4").ToList())
        {
            if (string.CompareOrdinal(Path.GetFileName(file), PartFile(Parts.Count)) >= 0)
                File.Delete(file);
        }
        return true;
    }

    private void Rewrite()
    {
        var text = new StringBuilder(_signature).Append('\n');
        var run = 0;
        foreach (var (start, count) in Parts)
        {
            if (run < _runs.Count && _runs[run] == start)
                text.Append("R ").Append(_runs[run++].ToString(Inv)).Append('\n');
            text.Append(PartLine(Frames.GetRange(start, count))).Append('\n');
        }
        // A finished encode may have no segment read yet.
        for (; run < _runs.Count; run++)
            text.Append("R ").Append(_runs[run].ToString(Inv)).Append('\n');
        if (Compared > 0)
        {
            var scored = Parts[Compared - 1].Start + Parts[Compared - 1].Count;
            text.Append(ScoreLine(Compared, Frames.Take(scored).Select(f => f.Vmaf).ToList())).Append('\n');
        }
        if (Total is { } total)
            text.Append("E ").Append(total.ToString(Inv)).Append('\n');
        File.WriteAllText(PathOf(LogFile + ".tmp"), text.ToString());
        File.Move(PathOf(LogFile + ".tmp"), PathOf(LogFile), overwrite: true);
    }

    // ---- the runs ----

    private readonly record struct FileBox(string Type, long Start, long Size);

    /// <summary>The whole boxes of the file; ends quietly where it was cut off.</summary>
    private static IEnumerable<FileBox> Boxes(FileStream file)
    {
        var head = new byte[16];
        for (long at = 0; at + 8 <= file.Length;)
        {
            file.Position = at;
            var got = file.ReadAtLeast(head, 16, throwOnEndOfStream: false);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (size == 1 && got == 16)
                size = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8));
            if (size < 8 || size > file.Length - at)
                yield break;
            yield return new FileBox(Encoding.ASCII.GetString(head, 4, 4), at, size);
            at += size;
        }
    }

    private static byte[] Read(FileStream file, FileBox box)
    {
        var data = new byte[checked((int)box.Size)];
        file.Position = box.Start;
        file.ReadExactly(data);
        return data;
    }

    private static async Task CopyAsync(FileStream file, FileBox box, Stream output, CancellationToken ct)
    {
        var buffer = new byte[1 << 18];
        file.Position = box.Start;
        for (var left = box.Size; left > 0;)
        {
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct);
            if (read == 0)
                throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            left -= read;
        }
    }

    /// <summary>The frame counts the file holds after each of its whole fragments.</summary>
    private static HashSet<int> FragmentEnds(string path)
    {
        var ends = new HashSet<int>();
        if (!File.Exists(path))
            return ends;
        using var file = File.OpenRead(path);
        int total = 0, pending = 0;
        foreach (var box in Boxes(file))
        {
            if (box.Type == "moof")
                pending = Fmp4.MoveFragment(Read(file, box), 0, 0);
            else if (box.Type == "mdat")
            {
                total += pending;
                pending = 0;
                ends.Add(total);
            }
        }
        return ends;
    }

    private static async Task<long> FirstDecodeTimeAsync(string path, CancellationToken ct)
    {
        long? time = null;
        var (_, error) = await QualityProbe.RunToolAsync("ffprobe.exe", ["-v", "error", "-select_streams", "v:0", "-read_intervals", "%+#1",
            "-show_entries", "packet=dts", "-of", "csv=p=0", path], null, line =>
        {
            if (long.TryParse(line.Split(',')[0], NumberStyles.AllowLeadingSign, Inv, out var value))
                time ??= value;
        }, ct);
        return time ?? throw new CannotContinueException($"无法读取之前的整片编码：{QualityProbe.Tail(error)}");
    }
}
