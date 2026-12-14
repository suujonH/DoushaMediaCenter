using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Transcode.Adopt;

/// <summary>The result of merging one output's segments.</summary>
internal sealed record MergedOutput
{
    public required string File { get; init; }
    public required string Playlist { get; init; }
    public long Size { get; init; }
    public long InitLength { get; init; }
    public double DurationSeconds { get; init; }
    public long BitRate { get; init; }
    public long PeakBitRate { get; init; }
    public required byte[] Init { get; init; }
    public required IReadOnlyList<SegmentRange> Segments { get; init; }

    /// <summary>Kilobits in each second of the timeline.</summary>
    public required IReadOnlyList<long> KbpsPerSecond { get; init; }
}

/// <summary>Joins init.mp4 + NNNNN.m4s of a segment directory into one fMP4 file and writes its byte-range playlist.</summary>
internal static partial class SegmentMerger
{
    public const string FirstInit = "init0.mp4";

    [GeneratedRegex(@"^(\d+)\.m4s$")]
    private static partial Regex SegmentName();

    /// <summary>The complete segment files of dir in order (numbers 0..n-1 without gaps; anything after a gap is ignored).</summary>
    public static List<string> Segments(string dir)
    {
        if (!Directory.Exists(dir)) return [];
        var byNumber = new Dictionary<int, string>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var m = SegmentName().Match(Path.GetFileName(file));
            if (m.Success) byNumber[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = file;
        }

        var list = new List<string>();
        for (var i = 0; byNumber.TryGetValue(i, out var f); i++) list.Add(f);
        return list;
    }

    public static MergedOutput Merge(string segmentDir, string outFile, string playlistFile)
    {
        // A resumed run rewrites init.mp4; the first run's copy (init0.mp4) matches the earliest segments.
        var initPath = Path.Combine(segmentDir, FirstInit);
        if (!File.Exists(initPath)) initPath = Path.Combine(segmentDir, "init.mp4");
        var init = File.ReadAllBytes(initPath);
        var timing = Fmp4.ReadInit(init);
        var files = Segments(segmentDir);
        if (files.Count == 0) throw new InvalidDataException($"{segmentDir} 没有分段");

        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        var tmp = outFile + ".tmp";
        var ranges = new List<SegmentRange>();
        var bitsPerSecond = new List<long>();
        long offset = init.Length;
        long mediaBytes = 0;
        double total = 0, peak = 0;
        var sequence = 1;
        long? end = null;

        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            output.Write(init);
            foreach (var file in files)
            {
                var data = File.ReadAllBytes(file);
                // Lay the fragments end to end: the first keeps its decode time, the rest follow without gap.
                var samples = Fmp4.ReadSamples(data, timing, end);
                if (samples.Count > 0) end = samples[^1].DecodeTime + samples[^1].Duration;
                sequence = Fmp4.RenumberFragments(data, sequence);
                output.Write(data);

                var duration = samples.Sum(s => (double)s.Duration) / timing.Timescale;
                ranges.Add(new SegmentRange(offset, data.Length, duration));
                offset += data.Length;
                mediaBytes += data.Length;
                total += duration;
                if (duration > 0) peak = Math.Max(peak, data.Length * 8.0 / duration);

                foreach (var s in samples)
                {
                    var second = (int)Math.Max(0, Math.Floor((double)s.DecodeTime / timing.Timescale));
                    while (bitsPerSecond.Count <= second) bitsPerSecond.Add(0);
                    bitsPerSecond[second] += s.Size * 8L;
                }
            }
        }

        File.Move(tmp, outFile, true);
        var playlist = ByteRangePlaylist.Build(Path.GetFileName(outFile), init.Length, ranges);
        File.WriteAllText(playlistFile, playlist);

        return new MergedOutput
        {
            File = outFile,
            Playlist = playlistFile,
            Size = offset,
            InitLength = init.Length,
            DurationSeconds = total,
            BitRate = total > 0 ? (long)Math.Round(mediaBytes * 8 / total) : 0,
            PeakBitRate = (long)Math.Round(peak),
            Init = init,
            Segments = ranges,
            KbpsPerSecond = bitsPerSecond.Select(b => (long)Math.Round(b / 1000.0)).ToList(),
        };
    }
}

/// <summary>A segment inside the merged file: its byte range and duration in seconds.</summary>
internal sealed record SegmentRange(long Offset, long Length, double Duration);

/// <summary>A VOD media playlist pointing into one fMP4 file with EXT-X-BYTERANGE.</summary>
internal static class ByteRangePlaylist
{
    public static string Build(string uri, long initLength, IReadOnlyList<SegmentRange> segments)
    {
        static string I(long v) => v.ToString(CultureInfo.InvariantCulture);

        // EXTINF rounded to the nearest integer must not exceed the target duration (RFC 8216 4.3.3.1).
        var target = segments.Count == 0 ? 1 : Math.Max(1, segments.Max(s => (int)Math.Round(s.Duration, MidpointRounding.AwayFromZero)));
        var text = new StringBuilder();
        text.Append("#EXTM3U\n");
        text.Append("#EXT-X-VERSION:7\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{target}\n");
        text.Append("#EXT-X-MEDIA-SEQUENCE:0\n");
        text.Append("#EXT-X-PLAYLIST-TYPE:VOD\n");
        text.Append("#EXT-X-INDEPENDENT-SEGMENTS\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MAP:URI=\"{uri}\",BYTERANGE=\"{I(initLength)}@0\"\n");
        foreach (var s in segments)
        {
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{s.Duration:0.000000},\n");
            text.Append(CultureInfo.InvariantCulture, $"#EXT-X-BYTERANGE:{I(s.Length)}@{I(s.Offset)}\n");
            text.Append(uri).Append('\n');
        }

        text.Append("#EXT-X-ENDLIST\n");
        return text.ToString();
    }
}

/// <summary>bitrate.json: kbps in every second of each output's timeline.</summary>
internal static class BitrateMap
{
    public sealed record Document(int IntervalSeconds, IReadOnlyList<Entry> Video, IReadOnlyList<Entry> Audio);

    public sealed record Entry(string Id, IReadOnlyList<long> Kbps);

    public static Document Build(IReadOnlyList<(string Id, MergedOutput Merged)> video, IReadOnlyList<(int TrackIndex, MergedOutput Merged)> audio) => new(
        1,
        video.Select(v => new Entry(v.Id, v.Merged.KbpsPerSecond)).ToList(),
        audio.Select(a => new Entry(a.TrackIndex.ToString(CultureInfo.InvariantCulture), a.Merged.KbpsPerSecond)).ToList());
}
