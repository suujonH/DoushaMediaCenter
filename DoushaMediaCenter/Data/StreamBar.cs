using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>Lowest / median (average) / highest of per-second values; a part that is not known is null.</summary>
public sealed record Spread(double? Min, double? Median, double? Mean, double? Max)
{
    /// <summary>"312/3,412(3,745)/9,876"; "–" for an unknown part.</summary>
    public string Text(string format)
    {
        return $"{Part(Min)}/{Part(Median)}({Part(Mean)})/{Part(Max)}";
        string Part(double? v) => v?.ToString(format, CultureInfo.InvariantCulture) ?? "–";
    }

    /// <summary>Of the whole seconds in <paramref name="seconds"/>; the average is given, as it covers the rest too.</summary>
    public static Spread? Of(IEnumerable<double> seconds, double mean)
    {
        var sorted = seconds.Order().ToArray();
        if (sorted.Length == 0)
            return null;
        var middle = sorted.Length / 2;
        var median = sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        return new Spread(sorted[0], median, mean, sorted[^1]);
    }
}

public enum StreamBarKind { Source, Gpu, Cpu }

/// <summary>The size of the original or of one rendition of the current stream, as a bar; the largest is 100 %.</summary>
public sealed record StreamBar(string Name, StreamBarKind Kind, long Size, Spread? Kbps, Spread? Vmaf)
{
    public double Percent { get; init; }

    public bool IsGpu => Kind == StreamBarKind.Gpu;

    public bool IsCpu => Kind == StreamBarKind.Cpu;

    public string SizeText => $"{Name} · {Library.Size.Format(Size)}";

    public string? KbpsText => Kbps?.Text("N0") + (Kbps == null ? null : " kbps");

    public string? VmafText => Vmaf == null ? null : "VMAF " + Vmaf.Text("0.#");
}

/// <summary>
/// Reads the bars of a file: the original first, then the renditions from the lowest quality up, H.264 before H.265.
/// Reads whole measurement files: not for the UI thread.
/// </summary>
public sealed class StreamBarReader(ResourceDatabase database, QualityStore quality, PacketSizeStore packets)
{
    private sealed record Video(string Id, string Codec, int Height, long Size, long BitRate, long PeakBitRate);

    private sealed record Output(List<Video>? Video);

    public IReadOnlyList<StreamBar> Read(string sha256, string outputId)
    {
        string manifest;
        long sourceSize;
        double? sourceKbps;
        QualityKey? key = null;
        var measured = new Dictionary<string, OutputVmaf>();
        using (var connection = database.Open())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT o.Manifest, f.Size, m.BitRate, a.Quality, a.Crf, a.Encoder FROM TranscodeOutput o JOIN File f ON f.Sha256 = $sha " +
                    "LEFT JOIN MediaInfo m ON m.Sha256 = f.Sha256 LEFT JOIN AdoptedEncode a ON a.OutputId = o.Id WHERE o.Id = $id";
                command.Parameters.AddWithValue("$sha", sha256);
                command.Parameters.AddWithValue("$id", outputId);
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    return [];
                manifest = reader.GetString(0);
                sourceSize = reader.GetInt64(1);
                sourceKbps = reader.IsDBNull(2) || reader.GetInt64(2) <= 0 ? null : reader.GetInt64(2) / 1000.0;
                if (!reader.IsDBNull(3) && Enum.TryParse<ProbeEncoder>(reader.GetString(5), out var encoder))
                    key = new QualityKey(sha256, reader.GetString(3), reader.GetDouble(4), encoder);
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT VideoId, Min, Mean, Max FROM OutputVmaf WHERE OutputId = $id";
                command.Parameters.AddWithValue("$id", outputId);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    measured[reader.GetString(0)] = new OutputVmaf(reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3));
            }
        }

        List<Video> videos;
        try
        {
            videos = JsonSerializer.Deserialize<Output>(manifest, ProtocolJson.Options)?.Video ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
        if (videos.Count == 0)
            return [];

        var original = packets.Load(sha256) is { } p
            ? KbpsOf(p.Samples.Select(s => (s.PtsMs / 1000.0, (long)s.Size)), p.DurationMs / 1000.0) : null;
        var bars = new List<StreamBar>
        {
            new("原片", StreamBarKind.Source, sourceSize, original ?? (sourceKbps == null ? null : new Spread(null, null, sourceKbps, null)), null),
        };
        // A local encode has one rendition and the record of every frame of it.
        var record = key != null && videos.Count == 1 ? quality.Load(key) : null;
        if (record?.Scope != ProbeScope.Full)
            record = null;
        var local = outputId.StartsWith("adopt-", StringComparison.Ordinal);
        foreach (var v in videos.OrderBy(v => StreamTag.QualityOf(v.Id, v.Height)).ThenBy(v => v.Codec, StringComparer.Ordinal))
        {
            var kbps = record == null ? null : KbpsOf(record.Frames.Select(f => (f.Time, (long)f.Size)), record.SourceDuration);
            var vmaf = record == null ? null : VmafOf(record.Frames);
            if (vmaf == null && measured.TryGetValue(v.Id, out var m))
                vmaf = new Spread(m.Min, null, m.Mean, m.Max);
            bars.Add(new StreamBar($"{StreamTag.QualityOf(v.Id, v.Height)}p {StreamTag.CodecName(v.Codec)}",
                local && key?.Encoder != ProbeEncoder.Cpu ? StreamBarKind.Gpu : StreamBarKind.Cpu, v.Size,
                kbps ?? new Spread(null, null, v.BitRate / 1000.0, v.PeakBitRate / 1000.0), vmaf));
        }
        var largest = Math.Max(1, bars.Max(b => b.Size));
        return bars.Select(b => b with { Percent = 100.0 * b.Size / largest }).ToList();
    }

    /// <summary>Bit rates of the whole seconds; the last, incomplete second only counts for the average.</summary>
    internal static Spread? KbpsOf(IEnumerable<(double Time, long Size)> frames, double duration)
    {
        var seconds = new double[Math.Max(0, (int)Math.Floor(duration))];
        long total = 0;
        foreach (var (time, size) in frames)
        {
            total += size;
            var second = (int)Math.Floor(time);
            if (second >= 0 && second < seconds.Length)
                seconds[second] += size * 8 / 1000.0;
        }
        return duration > 0 ? Spread.Of(seconds, total * 8 / 1000.0 / duration) : null;
    }

    /// <summary>Like <see cref="QualityRecord.RangeOf"/>, of 1-second averages, with their median.</summary>
    internal static Spread? VmafOf(IReadOnlyList<ProbeFrame> frames)
    {
        var known = frames.Where(f => !float.IsNaN(f.Vmaf)).ToList();
        return known.Count == 0 ? null
            : Spread.Of(known.GroupBy(f => (int)Math.Floor(f.Time)).Select(g => g.Average(f => (double)f.Vmaf)), known.Average(f => (double)f.Vmaf));
    }
}
