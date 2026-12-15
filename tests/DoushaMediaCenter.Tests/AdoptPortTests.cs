using System.Text.Json;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter.Tests;

public class AdoptPortTests
{
    static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++) if (args[i] == flag) return i;
        throw new InvalidOperationException(flag);
    }

    [Fact]
    public void ByteRangePlaylist_PointsEverySegmentIntoOneFile()
    {
        var text = ByteRangePlaylist.Build("1080-h265.mp4", 812,
        [
            new SegmentRange(812, 1000, 6.006),
            new SegmentRange(1812, 2000, 6.006),
            new SegmentRange(3812, 500, 2.5),
        ]);

        Assert.Equal(
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
            "#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-MAP:URI=\"1080-h265.mp4\",BYTERANGE=\"812@0\"\n" +
            "#EXTINF:6.006000,\n#EXT-X-BYTERANGE:1000@812\n1080-h265.mp4\n" +
            "#EXTINF:6.006000,\n#EXT-X-BYTERANGE:2000@1812\n1080-h265.mp4\n" +
            "#EXTINF:2.500000,\n#EXT-X-BYTERANGE:500@3812\n1080-h265.mp4\n" +
            "#EXT-X-ENDLIST\n", text);
    }

    [Fact]
    public void ByteRangePlaylist_TargetDurationIsRoundedMaximum()
    {
        var text = ByteRangePlaylist.Build("a.mp4", 10, [new SegmentRange(10, 5, 6.6), new SegmentRange(15, 5, 4)]);
        Assert.Contains("#EXT-X-TARGETDURATION:7\n", text);
    }

    [Theory]
    [InlineData(192, 128_000L, 128)]
    [InlineData(192, 320_000L, 192)]
    [InlineData(192, null, 192)]
    [InlineData(192, 0L, 192)]
    [InlineData(192, 8_000L, 16)]
    public void Loudness_CapKbps_NeverAboveSource(int requested, long? source, int expected) =>
        Assert.Equal(expected, Loudness.CapKbps(requested, source));

    private static string Ebur128Summary(string i, string threshold, string lra, string peak) => $"""
        [Parsed_ebur128_0 @ 000001] Summary:

          Integrated loudness:
            I:         {i} LUFS
            Threshold: {threshold} LUFS

          Loudness range:
            LRA:        {lra} LU
            Threshold: -48.8 LUFS
            LRA low:   -33.0 LUFS
            LRA high:  -20.1 LUFS

          True peak:
            Peak:       {peak} dBFS
        """;

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Loudness_Parse_ReadsTheSummary(string newLine)
    {
        var stderr = Ebur128Summary("-27.6", "-39.2", "18.1", "-4.5").ReplaceLineEndings(newLine);
        Assert.Equal(new LoudnessMeasure(-27.6, -4.5, 18.1, -39.2), Loudness.Parse(stderr));
        Assert.Null(Loudness.Parse("nothing measured"));
    }

    [Fact]
    public void Loudness_Parse_SilenceGivesNull() =>
        Assert.Null(Loudness.Parse(Ebur128Summary("-70.0", "0.0", "0.0", "-inf")));

    [Fact]
    public void Audio_NormalizesWithMeasureAndCapsRate()
    {
        var plan = new AudioRendition(1, "aac", 192, 2, true, -16, -1.5);
        var measure = new LoudnessMeasure(-23.1, -4.2, 7.5, -33.4);
        var args = PackageArgs.Audio("src.mkv", plan, 128, 2, measure, 6, "seg/audio/1");

        Assert.Equal("0:a:1", args[IndexOf(args, "-map") + 1]);
        var af = args[IndexOf(args, "-af") + 1];
        Assert.StartsWith("loudnorm=I=-16:TP=-1.5:LRA=11:measured_I=-23.1:measured_TP=-4.2:measured_LRA=7.5:measured_thresh=-33.4:linear=true", af);
        Assert.Contains("atrim=start_sample=1024", af);
        Assert.Equal("128k", args[IndexOf(args, "-b:a") + 1]);
        Assert.Equal("make_zero", args[IndexOf(args, "-avoid_negative_ts") + 1]);
    }

    [Fact]
    public void Audio_WithoutMeasureHasNoLoudnorm()
    {
        var args = PackageArgs.Audio("src.mkv", new AudioRendition(0, "aac", 192, 2, false, -16, -1.5), 192, 2, null, 6, "d");
        Assert.DoesNotContain("loudnorm", args[IndexOf(args, "-af") + 1]);
    }

    [Fact]
    public void AudioAnalyze_CopiesAndOptionallyMeasures()
    {
        var plan = new AudioRendition(2, "aac", 192, 2, true, -16, -1.5);
        var plain = PackageArgs.AudioAnalyze("s.mkv", plan, false);
        Assert.DoesNotContain("-filter_complex", plain);
        Assert.Equal("copy", plain[IndexOf(plain, "-c:a") + 1]);
        var measured = PackageArgs.AudioAnalyze("s.mkv", plan, true);
        Assert.Contains("[0:a:2]ebur128=peak=true:framelog=quiet[ln]", measured);
        Assert.Contains("[ln]", measured);
    }

    [Fact]
    public void Subtitle_PgsIsCopiedTextBecomesWebVtt()
    {
        var pgs = PackageArgs.Subtitle("s.mkv", 2, true, "2.sup");
        Assert.Equal("0:s:2", pgs[IndexOf(pgs, "-map") + 1]);
        Assert.Equal("copy", pgs[IndexOf(pgs, "-c:s") + 1]);
        Assert.Equal("sup", pgs[IndexOf(pgs, "-f") + 1]);

        var vtt = PackageArgs.Subtitle("s.mkv", 0, false, "0.vtt");
        Assert.Equal("webvtt", vtt[IndexOf(vtt, "-c:s") + 1]);
    }

    [Theory]
    [InlineData(0, 720, 1280, 720)]
    [InlineData(1280, 0, 1280, 720)]
    [InlineData(640, 360, 640, 360)]
    public void OutputSize_FillsMissingSideFromAspect(int w, int h, int ew, int eh) =>
        Assert.Equal((ew, eh), PackageArgs.OutputSize(new VideoRung("x", "h264", w, h, 22, 0), 1920, 1080));

    [Theory]
    [InlineData("h264", "avc1")]
    [InlineData("h265", "hvc1")]
    public void VideoCopy_CopiesAndTagsWithoutShiftingTimes(string codec, string tag)
    {
        var args = PackageArgs.VideoCopy("enc.mp4", codec, 6, "seg\\video\\1080-x");
        Assert.Equal("enc.mp4", args[IndexOf(args, "-i") + 1]);
        Assert.Equal("copy", args[IndexOf(args, "-c:v") + 1]);
        Assert.Equal(tag, args[IndexOf(args, "-tag:v") + 1]);
        Assert.Equal("disabled", args[IndexOf(args, "-avoid_negative_ts") + 1]);
        Assert.Equal("6", args[IndexOf(args, "-hls_time") + 1]);
        Assert.Equal("seg/video/1080-x/index.m3u8", args[^1]);
    }

    [Fact]
    public void CodecStrings_FallBackWithoutInitBoxes()
    {
        Assert.Equal("avc1.640028", CodecStrings.Video("h264", [], 1080));
        Assert.Equal("hvc1.2.4.L120.90", CodecStrings.Video("h265", [], 1080));
        Assert.Equal("avc1.64002A", CodecStrings.Avc([.. "avcC"u8, 1, 0x64, 0x00, 0x2A]));
        Assert.Equal("mp4a.40.2", CodecStrings.Audio("aac"));
        Assert.Equal("Opus", CodecStrings.Audio("opus"));
    }

    [Fact]
    public void BitrateMap_UsesRungIdsAndTrackIndexes()
    {
        var merged = new MergedOutput
        {
            File = "f", Playlist = "p", Init = [], Segments = [], KbpsPerSecond = [100, 200],
        };
        var doc = BitrateMap.Build([("1080-h265", merged)], [(1, merged)]);
        Assert.Equal(1, doc.IntervalSeconds);
        Assert.Equal("1080-h265", doc.Video[0].Id);
        Assert.Equal("1", doc.Audio[0].Id);
        Assert.Equal([100L, 200L], doc.Audio[0].Kbps);
    }

    [Fact]
    public void PackageManifest_SerializesWithWorkerKeysAndWithPrefixMovesKeys()
    {
        var manifest = new PackageManifest
        {
            JobId = "j1",
            SourceSha256 = "abc",
            DurationMs = 20000,
            Video = [new PackageVideo { Id = "1080-h264", Codec = "h264", Key = "video/1080-h264.mp4", PlaylistKey = "video/1080-h264.m3u8", Codecs = "avc1.640028" }],
            Audio = [new PackageAudio { Codec = "aac", Key = "audio/0.mp4", PlaylistKey = "audio/0.m3u8", Codecs = "mp4a.40.2", Loudness = -16 }],
            Subtitles = [new PackageSubtitle { Format = "webvtt", Key = "subs/0.vtt" }],
            BitrateKey = "bitrate.json",
        };
        var moved = manifest.WithPrefix("media/adopt-1/", [new PackageFile("media/adopt-1/bitrate.json", 5, "ff")]);

        Assert.Equal("video/1080-h264.mp4", manifest.Video[0].Key);
        Assert.Equal("media/adopt-1/video/1080-h264.m3u8", moved.Video[0].PlaylistKey);
        Assert.Equal("media/adopt-1/audio/0.mp4", moved.Audio[0].Key);
        Assert.Equal("media/adopt-1/subs/0.vtt", moved.Subtitles[0].Key);
        Assert.Equal("media/adopt-1/bitrate.json", moved.BitrateKey);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(moved, ProtocolJson.Options));
        var root = doc.RootElement;
        Assert.Equal("j1", root.GetProperty("jobId").GetString());
        Assert.Equal("abc", root.GetProperty("sourceSha256").GetString());
        Assert.Equal(20000, root.GetProperty("durationMs").GetInt64());
        Assert.Equal("media/adopt-1/video/1080-h264.m3u8", root.GetProperty("video")[0].GetProperty("playlistKey").GetString());
        Assert.Equal(-16, root.GetProperty("audio")[0].GetProperty("loudness").GetDouble());
        Assert.Equal("media/adopt-1/bitrate.json", root.GetProperty("bitrateKey").GetString());
        Assert.Equal("ff", root.GetProperty("files")[0].GetProperty("sha256").GetString());
    }
}
