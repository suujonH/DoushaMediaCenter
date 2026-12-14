using System.Text.Json;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class EncodeLogicTests
{
    private static readonly AudioSettings Audio = new();

    private static TranscodePlan MakePlan() =>
        TranscodePlanner.Plan(
            new SourceInfo(1920, 1080, 0, 20_000_000, "yuv420p", [new SourceAudio(0, 2, 320_000, "jpn")], []),
            new TranscodePreset(), Audio);

    private static string Json(TranscodePlan plan) => JsonSerializer.Serialize(plan, ProtocolJson.Options);

    private static string WithoutCrf(string json, string? except = null)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        foreach (var item in root["video"]!.AsArray())
            if (item is JsonObject o && (string?)o["id"] != except)
                o.Remove("crf");
        return root.ToJsonString();
    }

    // EncodeSpans

    [Fact]
    public void Auto_spreads_four_spans()
    {
        Assert.Equal([(14.75, 17.75), (37.25, 40.25), (59.75, 62.75), (82.25, 85.25)], EncodeSpans.Auto(100));
    }

    [Fact]
    public void Auto_short_file_gets_fewer_non_overlapping_spans()
    {
        var spans = EncodeSpans.Auto(10);
        Assert.Equal(3, spans.Count);
        Assert.All(spans, s => Assert.True(s.Start >= 0.5 - 1e-9 && s.End <= 9.5 + 1e-9));
        for (var i = 1; i < spans.Count; i++)
            Assert.True(spans[i - 1].End <= spans[i].Start);
    }

    [Fact]
    public void Auto_tiny_file_edge_cases()
    {
        Assert.Equal([(0.15, 2.85)], EncodeSpans.Auto(3).Select(s => (Math.Round(s.Start, 3), Math.Round(s.End, 3))));
        Assert.Equal([(0.0, 0.4)], EncodeSpans.Auto(0.4));
        Assert.Empty(EncodeSpans.Auto(0));
    }

    [Fact]
    public void AddAt_centers_and_clamps()
    {
        Assert.Equal([(48.5, 51.5)], EncodeSpans.AddAt([], 50, 100));
        Assert.Equal([(0.0, 3.0)], EncodeSpans.AddAt([], 0, 100));
        Assert.Equal([(97.0, 100.0)], EncodeSpans.AddAt([], 100, 100));
    }

    [Fact]
    public void AddAt_ignores_overlap_and_full_list_and_sorts()
    {
        List<(double Start, double End)> one = [(48.5, 51.5)];
        Assert.Equal(one, EncodeSpans.AddAt(one, 50, 100));
        Assert.Equal(one, EncodeSpans.AddAt(one, 52, 100));
        var full = Enumerable.Range(0, 8).Select(i => (i * 10.0, i * 10.0 + 3)).ToList();
        Assert.Equal(full, EncodeSpans.AddAt(full, 85, 100));
        Assert.Equal([(10.0, 13.0), (48.5, 51.5)], EncodeSpans.AddAt(one, 11.5, 100));
    }

    [Theory]
    [InlineData("1:02:03.5", 3723.5)]
    [InlineData("2:03", 123.0)]
    [InlineData("75", 75.0)]
    [InlineData("12：30", 750.0)]
    public void ParseTime_reads_clock_text(string text, double seconds)
    {
        Assert.Equal(seconds, EncodeSpans.ParseTime(text));
    }

    [Theory]
    [InlineData("１")]
    [InlineData("a")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("-3")]
    public void ParseTime_rejects_invalid_text(string? text)
    {
        Assert.Null(EncodeSpans.ParseTime(text));
    }

    // EncodeCrfs

    [Fact]
    public void Around_clamps_and_dedups()
    {
        Assert.Equal([20.0, 22.0, 24.0], EncodeCrfs.Around(22));
        Assert.Equal([0.0, 1.0, 3.0], EncodeCrfs.Around(1));
        Assert.Equal([48.0, 50.0, 51.0], EncodeCrfs.Around(50));
    }

    [Fact]
    public void Parse_crfs()
    {
        Assert.Equal([20.0, 22.0, 24.0], EncodeCrfs.Parse("24, 20，22"));
        Assert.Equal([22.5], EncodeCrfs.Parse("22.3"));
        Assert.Null(EncodeCrfs.Parse("1,2,3,4,5"));
        Assert.Null(EncodeCrfs.Parse("52"));
        Assert.Null(EncodeCrfs.Parse(""));
        Assert.Null(EncodeCrfs.Parse("x"));
    }

    [Fact]
    public void Format_crfs()
    {
        Assert.Equal("20, 22.5", EncodeCrfs.Format([20, 22.5]));
    }

    // PlanCrf

    [Fact]
    public void Apply_changes_only_named_crfs()
    {
        var plan = MakePlan();
        var json = Json(plan);
        var first = plan.Video[0].Id;
        var applied = PlanCrf.Apply(json, new Dictionary<string, double> { [first] = 19.3, ["nope"] = 30 });

        var read = PlanCrf.Read(applied)!;
        Assert.Equal(19.5, read.Video[0].Crf);
        Assert.Equal(plan.Video.Skip(1), read.Video.Skip(1));
        Assert.Equal(plan.Audio, read.Audio);
        Assert.Equal(plan.Subtitles, read.Subtitles);
        Assert.Equal(plan.SegmentSeconds, read.SegmentSeconds);
        Assert.Equal(plan.Preset, read.Preset);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(WithoutCrf(json)), JsonNode.Parse(WithoutCrf(applied))));
    }

    [Fact]
    public void Apply_clamps_to_51()
    {
        var plan = MakePlan();
        var applied = PlanCrf.Apply(Json(plan), new Dictionary<string, double> { [plan.Video[0].Id] = 60 });
        Assert.Equal(51, PlanCrf.Read(applied)!.Video[0].Crf);
    }

    [Fact]
    public void Read_returns_null_for_bad_json_and_matches_original()
    {
        Assert.Null(PlanCrf.Read("{not json"));
        Assert.Null(PlanCrf.Read("{}"));
        Assert.Equal("{\"x\":1}", PlanCrf.CarryOver("{}", "{\"x\":1}"));
        var plan = MakePlan();
        Assert.Equal(plan.Video, PlanCrf.Read(Json(plan))!.Video);
    }

    private static readonly IReadOnlyList<VideoRung> Rungs =
    [
        new("1080-h265", "h265", 1920, 1080, 22, 6000),
        new("720-h265", "h265", 1280, 720, 22, 3300),
        new("720-h264", "h264", 1280, 720, 21, 4000),
    ];

    private static Dictionary<string, double> Current() => Rungs.ToDictionary(r => r.Id, r => r.Crf);

    [Fact]
    public void Shift_moves_same_codec_rungs_by_the_same_difference()
    {
        var r = PlanCrf.Shift(Rungs, Current(), "1080-h265", 20, sameCodec: true);
        Assert.Equal(20, r["1080-h265"]);
        Assert.Equal(20, r["720-h265"]);
        Assert.Equal(21, r["720-h264"]);
    }

    [Fact]
    public void Shift_without_same_codec_changes_only_the_target()
    {
        var r = PlanCrf.Shift(Rungs, Current(), "1080-h265", 20, sameCodec: false);
        Assert.Equal(20, r["1080-h265"]);
        Assert.Equal(22, r["720-h265"]);
        Assert.Equal(21, r["720-h264"]);
    }

    [Fact]
    public void Shift_clamps_and_ignores_unknown_rung()
    {
        var r = PlanCrf.Shift(Rungs, Current(), "1080-h265", 0, sameCodec: true);
        Assert.Equal(0, r["720-h265"]);
        var high = PlanCrf.Shift(Rungs, Current(), "1080-h265", 60, sameCodec: true);
        Assert.Equal(51, high["1080-h265"]);
        Assert.Equal(51, high["720-h265"]);
        Assert.Equal(Current(), PlanCrf.Shift(Rungs, Current(), "missing", 10, sameCodec: true));
    }

    [Fact]
    public void DefaultRung_picks_the_largest_first_on_ties()
    {
        Assert.Equal(-1, PlanCrf.DefaultRung([]));
        Assert.Equal(0, PlanCrf.DefaultRung(Rungs));
        Assert.Equal(1, PlanCrf.DefaultRung([Rungs[2], Rungs[0], Rungs[0] with { Id = "x" }]));
        Assert.Equal(0, PlanCrf.DefaultRung([Rungs[1], Rungs[2]]));
    }

    [Fact]
    public void CarryOver_keeps_manual_crfs_by_rung_id()
    {
        var old = MakePlan();
        var edited = PlanCrf.Apply(Json(old), new Dictionary<string, double> { [old.Video[0].Id] = 17.5 });
        // The re-plan comes from a source with only the biggest rung's id in common.
        var fresh = Json(MakePlan());
        var merged = PlanCrf.Read(PlanCrf.CarryOver(edited, fresh))!;
        Assert.Equal(17.5, merged.Video[0].Crf);
        Assert.Equal(old.Video.Skip(1), merged.Video.Skip(1));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(WithoutCrf(fresh)), JsonNode.Parse(WithoutCrf(PlanCrf.CarryOver(edited, fresh)))));
    }

    [Fact]
    public void CarryOver_ignores_missing_rungs_and_unreadable_old_plan()
    {
        var plan = MakePlan();
        var fresh = Json(plan);
        Assert.Equal(fresh, PlanCrf.CarryOver(null, fresh));
        Assert.Equal(fresh, PlanCrf.CarryOver("", fresh));
        Assert.Equal(fresh, PlanCrf.CarryOver("{bad", fresh));
        var smaller = Json(plan with { Video = [plan.Video[0] with { Id = "other", Crf = 30 }] });
        var merged = PlanCrf.Read(PlanCrf.CarryOver(smaller, fresh))!;
        Assert.Equal(plan.Video, merged.Video);
    }

    // EncodeTestResult.Parse

    private const string Example = """
        {
          "version": 1, "fps": 23.976, "duration": 1440.5,
          "spans": [ { "start": 14.75, "end": 17.75, "frames": 72 } ],
          "encodes": [ { "crf": 20, "kbps": 4123.4, "bytes": 3092550, "seconds": 6.006, "estBytes": 742468000 } ],
          "samples": [
            {
              "span": 0, "index": 37, "time": 16.293, "frame": 391, "dark": false, "luma": 0.4213,
              "source": "frames/00-src.png",
              "encodes": [ { "crf": 20, "path": "frames/00-crf20.png", "type": null } ]
            }
          ]
        }
        """;

    [Fact]
    public void Parse_reads_result_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "enc-result");
        var r = EncodeTestResult.Parse(Example, dir);
        Assert.Equal(dir, r.Directory);
        Assert.Equal(23.976, r.Fps);
        Assert.Equal(1440.5, r.Duration);
        Assert.Equal(new EncodeSpanInfo(14.75, 17.75, 72), Assert.Single(r.Spans));
        Assert.Equal(new EncodeMeasure(20, 4123.4, 3092550, 6.006, 742468000), Assert.Single(r.Encodes));
        var s = Assert.Single(r.Samples);
        Assert.Equal((0, 37, 16.293, 391, false, 0.4213), (s.Span, s.Index, s.Time, s.Frame, s.Dark, s.Luma));
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "frames", "00-src.png")), s.Source);
        var e = Assert.Single(s.Encodes);
        Assert.Equal(20, e.Crf);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "frames", "00-crf20.png")), e.Path);
        Assert.Null(e.Type);
        Assert.Null(e.Psnr);
    }

    [Fact]
    public void Parse_reads_type_and_psnr_when_present()
    {
        var json = Example.Replace("\"type\": null", "\"type\": \"B\", \"psnr\": 41.27");
        var e = Assert.Single(Assert.Single(EncodeTestResult.Parse(json, "d").Samples).Encodes);
        Assert.Equal("B", e.Type);
        Assert.Equal(41.27, e.Psnr);
    }
}
