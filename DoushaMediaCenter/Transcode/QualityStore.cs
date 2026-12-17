using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

public enum ProbeEncoder { Cpu, Gpu }

public enum ProbeScope { Sample, Full }

/// <summary>One record per key.</summary>
public sealed record QualityKey(string Sha256, string Quality, double Crf, ProbeEncoder Encoder);

/// <summary>Presentation time on the SOURCE timeline (seconds), encoded frame size (bytes), VMAF of that frame (NaN = not measured).</summary>
public readonly record struct ProbeFrame(double Time, int Size, float Vmaf);

public sealed class QualityRecord
{
    public required QualityKey Key { get; init; }
    public required ProbeScope Scope { get; init; }
    /// <summary>Seconds, whole source.</summary>
    public required double SourceDuration { get; init; }
    /// <summary>Rung cap in kbps, 0 = none.</summary>
    public required int MaxKbps { get; init; }
    /// <summary>Covered source ranges (Full: one span 0..duration).</summary>
    public required IReadOnlyList<(double Start, double End)> Spans { get; init; }
    /// <summary>Sorted by Time.</summary>
    public required ProbeFrame[] Frames { get; init; }
    public required DateTimeOffset Created { get; init; }

    public double CoveredSeconds => Spans.Sum(s => s.End - s.Start);

    public long Bytes => Frames.Sum(f => (long)f.Size);

    public double Kbps => CoveredSeconds > 0 ? Bytes * 8 / CoveredSeconds / 1000 : 0;

    /// <summary>A short sample can average above the cap (it starts with a full VBV buffer); a whole file cannot.</summary>
    public bool Capped => Scope == ProbeScope.Sample && MaxKbps > 0 && Kbps > MaxKbps;

    public long EstBytes
    {
        get
        {
            if (Scope == ProbeScope.Full)
                return Bytes;
            var kbps = MaxKbps > 0 ? Math.Min(Kbps, MaxKbps) : Kbps;
            return (long)Math.Round(kbps * 125 * SourceDuration);
        }
    }

    /// <summary>Min / mean / max VMAF; min and max are of 1-second window averages so one odd frame does not decide.</summary>
    public (double Min, double Mean, double Max)? VmafRange => RangeOf(Frames);

    public static (double Min, double Mean, double Max)? RangeOf(IReadOnlyList<ProbeFrame> frames)
    {
        var windows = new Dictionary<int, (double Sum, int Count)>();
        foreach (var f in frames)
        {
            if (float.IsNaN(f.Vmaf))
                continue;
            var second = (int)Math.Floor(f.Time);
            windows.TryGetValue(second, out var w);
            windows[second] = (w.Sum + f.Vmaf, w.Count + 1);
        }
        if (windows.Count == 0)
            return null;
        var averages = windows.Values.Select(w => w.Sum / w.Count).ToList();
        return (averages.Min(), windows.Values.Sum(w => w.Sum) / windows.Values.Sum(w => w.Count), averages.Max());
    }

    public double? MeanVmaf
    {
        get
        {
            double sum = 0;
            var count = 0;
            foreach (var f in Frames)
            {
                if (float.IsNaN(f.Vmaf))
                    continue;
                sum += f.Vmaf;
                count++;
            }
            return count > 0 ? sum / count : null;
        }
    }
}

/// <summary>
/// Records of quality measurements: cache/quality/&lt;sha&gt;/&lt;hash of quality, CRF and encoder&gt;.dqp (compact binary);
/// a Full measurement also keeps its encoded video next to the record (.mp4).
/// </summary>
public sealed class QualityStore(string directory)
{
    private const int Magic = 0x31505144;  // "DQP1": Sample records of this version are obsolete (4 spans)
    private const int MagicV2 = 0x32505144;  // "DQP2"
    private const int MaxSpans = 4096;
    private const int FrameBytes = 16;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly object _lock = new();
    private PendingEncodes? _pending;

    public static QualityStore Default { get; } = new(Path.Combine(AppContext.BaseDirectory, "cache", "quality"));

    public QualityRecord? Load(QualityKey key)
    {
        var record = Read(PathOf(key), key.Sha256);
        return record != null && record.Key.Quality == key.Quality && record.Key.Encoder == key.Encoder
               && CrfText(record.Key.Crf) == CrfText(key.Crf) ? record : null;
    }

    public IReadOnlyList<QualityRecord> List(string sha256, string? quality = null)
    {
        var folder = FolderOf(sha256);
        if (!Directory.Exists(folder))
            return [];
        var list = new List<QualityRecord>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.dqp"))
        {
            if (Read(file, sha256) is { } record && (quality == null || record.Key.Quality == quality))
                list.Add(record);
        }
        return list.OrderByDescending(r => r.Created).ToList();
    }

    /// <summary>Saves; a Sample never replaces an existing Full of the same key (returns the stored record).</summary>
    public QualityRecord Save(QualityRecord record)
    {
        lock (_lock)
        {
            if (record.Scope == ProbeScope.Sample && Load(record.Key) is { Scope: ProbeScope.Full } full)
                return full;
            var path = PathOf(record.Key);
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var stream = File.Create(temp))
                    Write(stream, record);
                WhenFree(() =>
                {
                    File.Move(temp, path, overwrite: true);
                    return true;
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning("Quality", $"Could not save quality record {path}: {e.Message}");
                try { File.Delete(temp); }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            }
            return record;
        }
    }

    public string EncodePathOf(QualityKey key) => Path.ChangeExtension(PathOf(key), ".mp4");

    internal const string WorkExtension = ".part";

    /// <summary>The folder of the whole-file encode while it is not finished.</summary>
    internal string WorkPathOf(QualityKey key) => Path.ChangeExtension(PathOf(key), WorkExtension);

    /// <summary>The whole-file encodes that are not finished.</summary>
    public PendingEncodes Pending
    {
        get
        {
            lock (_lock)
                return _pending ??= new PendingEncodes(this, directory);
        }
    }

    public bool HasEncode(QualityKey key) => File.Exists(EncodePathOf(key));

    /// <summary>Whether the record of this key is a Full measurement (reads only the header).</summary>
    public bool HasFull(QualityKey key)
    {
        try
        {
            using var stream = OpenRead(PathOf(key));
            using var r = new BinaryReader(stream, Encoding.UTF8);
            var magic = r.ReadInt32();
            var quality = r.ReadString();
            var crf = r.ReadDouble();
            var encoder = (ProbeEncoder)r.ReadByte();
            var scope = (ProbeScope)r.ReadByte();
            return (magic == Magic || magic == MagicV2) && quality == key.Quality && CrfText(crf) == CrfText(key.Crf)
                   && encoder == key.Encoder && scope == ProbeScope.Full;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException
                                       or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the file's short tests of the same quality that covered other parts of it than <paramref name="latest"/> (made with
    /// other test settings): their numbers cannot be compared. Whole-file measurements stay. Returns the count deleted.
    /// </summary>
    public int DeleteOtherSamples(QualityRecord latest)
    {
        if (latest.Scope != ProbeScope.Sample)
            return 0;
        var deleted = 0;
        lock (_lock)
        {
            foreach (var old in List(latest.Key.Sha256, latest.Key.Quality))
            {
                if (old.Scope != ProbeScope.Sample || SameSpans(old.Spans, latest.Spans))
                    continue;
                try
                {
                    File.Delete(PathOf(old.Key));
                    deleted++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warning("Quality", $"Could not delete an old test: {e.Message}");
                }
            }
        }
        return deleted;

        static bool SameSpans(IReadOnlyList<(double Start, double End)> a, IReadOnlyList<(double Start, double End)> b) =>
            a.Count == b.Count && a.Zip(b).All(p => Math.Abs(p.First.Start - p.Second.Start) < 0.01 && Math.Abs(p.First.End - p.Second.End) < 0.01);
    }

    /// <summary>Deletes the kept encodes of a file except <paramref name="keepPath"/>; the records stay. Returns the count deleted.</summary>
    public int DeleteEncodesExcept(string sha256, string? keepPath) =>
        DeleteEncodes(sha256, keepPath == null ? null : Path.GetFullPath(keepPath), keepPending: false);

    /// <summary>Deletes all kept encodes of a file but one that is about to be set; the records stay. Returns the count deleted.</summary>
    public int DeleteEncodes(string sha256) => DeleteEncodes(sha256, null, keepPending: true);

    private int DeleteEncodes(string sha256, string? keep, bool keepPending)
    {
        var folder = FolderOf(sha256);
        if (!Directory.Exists(folder))
            return 0;
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*.mp4").ToList())
        {
            if (keep != null && string.Equals(Path.GetFullPath(file), keep, StringComparison.OrdinalIgnoreCase)
                || keepPending && Pending.IsPending(file))
                continue;
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning("Quality", $"Could not delete kept encode {file}: {e.Message}");
            }
        }
        return deleted;
    }

    private static FileStream OpenRead(string path) =>
        WhenFree(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    /// <summary>A virus scanner may hold a file that was just written: tries again for half a second.</summary>
    private static T WhenFree<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception e) when (attempt < 10 && e is (IOException or UnauthorizedAccessException)
                                      && e is not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string CrfText(double crf) => crf.ToString("0.##", Inv);

    private string FolderOf(string sha256)
    {
        var name = string.Concat(sha256.Select(c => Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c));
        return Path.Combine(directory, name);
    }

    private string PathOf(QualityKey key)
    {
        var text = $"{key.Quality}|{CrfText(key.Crf)}|{key.Encoder}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..16];
        return Path.Combine(FolderOf(key.Sha256), hash + ".dqp");
    }

    private static void Write(Stream stream, QualityRecord r)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(MagicV2);
        w.Write(r.Key.Quality);
        w.Write(r.Key.Crf);
        w.Write((byte)r.Key.Encoder);
        w.Write((byte)r.Scope);
        w.Write(r.SourceDuration);
        w.Write(r.MaxKbps);
        w.Write(r.Created.UtcTicks);
        w.Write(r.Spans.Count);
        foreach (var (start, end) in r.Spans)
        {
            w.Write(start);
            w.Write(end);
        }
        w.Write(r.Frames.Length);
        foreach (var f in r.Frames)
        {
            w.Write(f.Time);
            w.Write(f.Size);
            w.Write(f.Vmaf);
        }
    }

    private static QualityRecord? Read(string path, string sha256)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var stream = OpenRead(path);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            var magic = r.ReadInt32();
            if (magic != Magic && magic != MagicV2)
                throw new InvalidDataException("bad magic");
            var quality = r.ReadString();
            var crf = r.ReadDouble();
            var encoder = (ProbeEncoder)r.ReadByte();
            var scope = (ProbeScope)r.ReadByte();
            if (!Enum.IsDefined(encoder) || !Enum.IsDefined(scope))
                throw new InvalidDataException("bad enum");
            if (magic == Magic && scope == ProbeScope.Sample)
                return null;  // obsolete 4-span sample; a new test overwrites it
            var duration = r.ReadDouble();
            var maxKbps = r.ReadInt32();
            var created = new DateTimeOffset(r.ReadInt64(), TimeSpan.Zero);
            var spanCount = r.ReadInt32();
            if (spanCount is < 0 or > MaxSpans)
                throw new InvalidDataException("bad span count");
            var spans = new List<(double, double)>(spanCount);
            for (var i = 0; i < spanCount; i++)
                spans.Add((r.ReadDouble(), r.ReadDouble()));
            var count = r.ReadInt32();
            if (count < 0 || (long)count * FrameBytes > stream.Length - stream.Position)
                throw new InvalidDataException("bad frame count");
            var frames = new ProbeFrame[count];
            for (var i = 0; i < count; i++)
                frames[i] = new ProbeFrame(r.ReadDouble(), r.ReadInt32(), r.ReadSingle());
            return new QualityRecord
            {
                Key = new QualityKey(sha256, quality, crf, encoder),
                Scope = scope,
                SourceDuration = duration,
                MaxKbps = maxKbps,
                Spans = spans,
                Frames = frames,
                Created = created,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or OverflowException)
        {
            Log.Warning("Quality", $"Invalid quality record ignored: {path}: {e.Message}");
            return null;
        }
    }
}
