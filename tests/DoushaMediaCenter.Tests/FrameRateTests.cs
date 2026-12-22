using System.Text.Json;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter.Tests;

public sealed class FrameRateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dousha-fps").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly TranscodePlan Plan = new(6, "medium", [], [], [], false, false);
    private static readonly VideoRung Rung = new("1080-h265", "h265", 1920, 1080, 22, 6000);

    [Theory]
    [InlineData(90.0, false, "动态 24 30 60 90", "90")]
    [InlineData(30.0, false, "动态 24 30 60", "30")]
    [InlineData(24000 / 1001.0, false, "动态 23.976 24 30 60", "23.976")]
    [InlineData(48.0, false, "动态 24 30 48 60", "48")]
    [InlineData(41.3, true, "动态 24 30 60", "动态")]
    [InlineData(null, false, "动态 24 30 60", "动态")]
    public void The_choices_are_dynamic_the_common_rates_and_the_own_one(double? source, bool variable, string names, string chosen)
    {
        var options = FrameRates.Of(source, variable);
        Assert.Equal(names, string.Join(' ', options));
        Assert.Equal(chosen, FrameRates.DefaultOf(options).Name);
        // Nothing is converted unless asked for.
        Assert.Null(FrameRates.DefaultOf(options).Fps);
        Assert.Null(options[0].Fps);
        Assert.All(options.Where(o => o != FrameRates.DefaultOf(options)).Skip(1), o => Assert.Equal(o.Name, o.Fps!.Value.ToString()));
    }

    [Fact]
    public void For_several_files_each_keeps_its_own_rate_unless_another_is_chosen()
    {
        Assert.Equal("当前 动态 24 30 60", string.Join(' ', FrameRates.Several));
        Assert.Null(FrameRates.Resolve(null, 30, false));
        Assert.Null(FrameRates.Resolve(30, 30, false));
        Assert.Equal(30, FrameRates.Resolve(30, 30, true));
        Assert.Equal(24, FrameRates.Resolve(24, 24000 / 1001.0, false));
        Assert.Equal(60, FrameRates.Resolve(60, null, false));
    }

    /// <summary>The names under which everything measured before is stored.</summary>
    [Fact]
    public void Without_a_conversion_the_key_is_what_it_always_was()
    {
        var id = QualityProbe.QualityId(Plan, Rung);
        Assert.Equal("h265|1920x1080|6000|medium|6|0|0", id);
        var store = new QualityStore(_dir);
        Assert.Equal(Path.Combine(_dir, "sha", "1999d808827e9e44.mp4"), store.EncodePathOf(new QualityKey("sha", id, 22, ProbeEncoder.Gpu)));
        Assert.Equal("scale=w=1920:h=1080:flags=lanczos,setsar=1,format=p010le", QualityProbe.FilterChain(Plan, Rung, ProbeEncoder.Gpu));
        Assert.Equal("""{"id":"1080-h265","codec":"h265","width":1920,"height":1080,"crf":22,"maxKbps":6000}""",
            JsonSerializer.Serialize(Rung, ProtocolJson.Options));
    }

    [Fact]
    public void A_converted_rate_is_another_key_and_shows_in_the_label()
    {
        var (own, other) = (QualityProbe.QualityId(Plan, Rung), QualityProbe.QualityId(Plan, Rung with { Fps = 60 }));
        Assert.Equal(own + "|60fps", other);
        Assert.Equal((own, 60), FrameRates.Split(other));
        Assert.Equal((own, null), FrameRates.Split(own));
        Assert.Equal(" · 60fps", FrameRates.Label(60));
        Assert.Equal("", FrameRates.Label(null));
        Assert.Equal(" · 60fps", FrameRates.LabelOf(other, 30, true));
        Assert.Equal(" · 29.97fps", FrameRates.LabelOf(own, 30000 / 1001.0, false));
        Assert.Equal(" · 29.955fps (可变)", FrameRates.LabelOf(own, 29.955, true));
        Assert.Equal("", FrameRates.LabelOf(own, null, false));
        QualityRecord Encode(double fps) => new()
        {
            Key = new QualityKey("sha", own, 22, ProbeEncoder.Gpu), Scope = ProbeScope.Full, SourceDuration = 100, MaxKbps = 0, Spans = [(0, 100)],
            Frames = Enumerable.Range(0, 2000).Select(i => new ProbeFrame(i / fps, 10, 90)).ToArray(), Created = DateTimeOffset.UnixEpoch,
        };
        Assert.Equal(" · 23.976fps", FrameRates.LabelOf(Encode(24000 / 1001.0)));
        Assert.Equal(" · 29.97fps", FrameRates.LabelOf(Encode(30000 / 1001.0)));
        var record = new QualityRecord
        {
            Key = new QualityKey("sha", other, 22, ProbeEncoder.Gpu), Scope = ProbeScope.Full, SourceDuration = 1, MaxKbps = 0, Spans = [(0, 1)],
            Frames = [new ProbeFrame(0, 10, 90)], Created = DateTimeOffset.UnixEpoch,
        };
        var store = new QualityStore(_dir);
        store.Save(record);
        Assert.Null(store.Load(record.Key with { Quality = own }));
        Assert.Equal(record.Key, store.Load(record.Key)!.Key);
        Assert.Equal("1080p H.265 CRF 22 GPU · 60fps", Assert.Single(BitrateView.Curves([record])).Name);
    }

    [Fact]
    public void A_few_odd_frames_do_not_make_a_rate_variable()
    {
        static List<int> Times(params (int Count, double Fps)[] parts)
        {
            var (times, at) = (new List<int>(), 0.0);
            foreach (var (count, fps) in parts)
                for (var i = 0; i < count; i++, at += 1000 / fps)
                    times.Add((int)Math.Round(at));
            return times;
        }
        // An opening at 24, a pause of two seconds, then 29.97 for more than an hour.
        Assert.Equal(30000 / 1001.0, Library.BitrateMath.MainFrameRate(Times((40, 24000 / 1001.0), (1, 0.5), (150_000, 30000 / 1001.0))));
        Assert.Equal(24000 / 1001.0, Library.BitrateMath.MainFrameRate(Times((5000, 24000 / 1001.0))));
        Assert.Equal(30, Library.BitrateMath.MainFrameRate(Times((5000, 30))));
        Assert.Equal(12, Library.BitrateMath.MainFrameRate(Times((5000, 12)))!.Value, 2);
        Assert.Null(Library.BitrateMath.MainFrameRate(Times((1000, 24), (5000, 30))));
        Assert.Null(Library.BitrateMath.MainFrameRate([0, 40]));
        // Its own rate converts nothing, so an encode made before is the same one.
        Assert.Null(FrameRates.DefaultOf(FrameRates.Of(30000 / 1001.0, false)).Fps);
        Assert.Equal("29.97", FrameRates.DefaultOf(FrameRates.Of(30000 / 1001.0, false)).Name);
    }

    [Fact]
    public void Row_tags_give_the_set_quality_its_own_line()
    {
        (TranscodePlan, VideoRung)[] qualities =
        [
            (Plan, Rung with { Id = "720-h264", Codec = "h264", Width = 1280, Height = 720 }), (Plan, Rung with { Id = "1080-h264", Codec = "h264" }), (Plan, Rung),
        ];
        static string Lines(IReadOnlyList<IReadOnlyList<RowTag>> tags) =>
            string.Join(" / ", tags.Select(l => string.Join(", ", l.Select(t => t.Text + (t.Gpu == null ? "" : "*")))));
        Assert.Equal("1080p: H.265, 1080p: H.264, 720p: H.264", Lines(RowTag.Of(qualities, null)));
        Assert.Equal("1080p: H.265 (22)*, 1080p: H.264 / 720p: H.264",
            Lines(RowTag.Of(qualities, new RowSetting("a", QualityProbe.QualityId(Plan, Rung), 22, true, "", default))));
        // At another frame rate, and with settings the presets no longer have.
        Assert.Equal("1080p: H.265 (24) · 60fps*, 1080p: H.264 / 720p: H.264",
            Lines(RowTag.Of(qualities, new RowSetting("a", QualityProbe.QualityId(Plan, Rung with { Fps = 60 }), 24, false, "", default))));
        Assert.Equal("1080p: H.265 (24)*, 1080p: H.264 / 720p: H.264",
            Lines(RowTag.Of(qualities, new RowSetting("a", QualityProbe.QualityId(Plan, Rung with { MaxKbps = 1 }), 24, false, "", default))));
        // Those above it share a line, and those below.
        (TranscodePlan, VideoRung)[] all = [.. new[] { 240, 1440, 720, 2160, 480 }.Select(h => (Plan, Rung with { Id = $"{h}-h265", Width = h * 16 / 9, Height = h })), (Plan, Rung)];
        Assert.Equal("2160p: H.265, 1440p: H.265 / 1080p: H.265 (22)* / 720p: H.265, 480p: H.265, 240p: H.265",
            Lines(RowTag.Of(all, new RowSetting("a", QualityProbe.QualityId(Plan, Rung), 22, true, "", default))));
    }

    [Fact]
    public void Curves_have_different_names()
    {
        QualityRecord Make(string quality, ProbeScope scope) => new()
        {
            Key = new QualityKey("sha", quality, 22, ProbeEncoder.Gpu), Scope = scope, SourceDuration = 1, MaxKbps = 0, Spans = [(0, 1)],
            Frames = [], Created = DateTimeOffset.UnixEpoch,
        };
        Assert.Equal(["1080p H.265 CRF 22 GPU", "1080p H.265 CRF 22 GPU (2)", "720p H.265 CRF 22 GPU"], BitrateView.Curves([
            Make("h265|1280x720|0|medium|6|0|0", ProbeScope.Full), Make("h265|1920x1080|0|medium|6|0|0", ProbeScope.Full),
            Make("h265|1920x1080|5000|medium|6|0|0", ProbeScope.Full), Make("h265|1920x1080|9|medium|6|0|0", ProbeScope.Sample)]).Select(c => c.Name));
    }

    [Fact]
    public void The_rate_is_converted_before_scaling()
    {
        var rung = Rung with { Fps = 60 };
        const string scale = "scale=w=1920:h=1080:flags=lanczos,setsar=1,format=p010le";
        Assert.Equal("fps=60," + scale, QualityProbe.FilterChain(Plan, rung, ProbeEncoder.Gpu));
        Assert.Equal("fps=60,trim=start_pts=360:end_pts=720," + scale, QualityProbe.FilterChain(Plan, rung, ProbeEncoder.Gpu, (360, 720)));
        Assert.Equal("fps=60,trim=start_pts=361," + scale, QualityProbe.FilterChain(Plan, rung, ProbeEncoder.Gpu, (361, null)));
        Assert.StartsWith("bwdif=mode=send_frame:deint=interlaced,fps=60,", QualityProbe.FilterChain(Plan with { Deinterlace = true }, rung, ProbeEncoder.Gpu));
    }

    [Fact]
    public void Converted_frames_are_told_apart_by_number()
    {
        // MP4 times are rounded; frame 1234 stays frame 1234.
        Assert.Equal(1234, QualityProbe.NumberOf(1234 / 60.0 + 0.0005, 60));
        Assert.Equal(1234, QualityProbe.NumberOf(1234 / 60.0 - 0.0005, 60));
        // Half a frame goes up, as in ffmpeg's fps filter.
        Assert.Equal(13, QualityProbe.NumberOf(0.5, 25));
    }

    [Fact]
    public void Encodes_queued_by_an_older_version_still_load()
    {
        var store = new QualityStore(_dir);
        var key = new QualityKey("sha", "h265|1920x1080|6000|medium|6|0|0", 22, ProbeEncoder.Gpu);
        var path = Path.ChangeExtension(store.EncodePathOf(key), ".job");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {"key":{"sha256":"sha","quality":"h265|1920x1080|6000|medium|6|0|0","crf":22,"encoder":"Gpu"},"source":"D:\\a.mkv","sourceSize":1,"name":"a.mkv",
             "plan":{"segmentSeconds":6,"preset":"medium","video":[{"id":"1080-h265","codec":"h265","width":1920,"height":1080,"crf":22,"maxKbps":6000}],
             "audio":[],"subtitles":[],"tonemapHdr":false,"deinterlace":false},
             "rung":{"id":"1080-h265","codec":"h265","width":1920,"height":1080,"crf":22,"maxKbps":6000},"duration":100,"set":true,"created":"2026-12-16T01:01:00+00:00"}
            """);
        var old = Assert.Single(store.Pending.LoadAll());
        Assert.Equal(Rung, old.Rung);
        Assert.Equal(key.Quality, QualityProbe.QualityId(old.Plan, old.Rung));

        var converted = old with { Rung = Rung with { Fps = 24 }, Key = key with { Quality = key.Quality + "|24fps" } };
        store.Pending.Put(converted);
        Assert.Equal(24, new QualityStore(_dir).Pending.Get(converted.Key)!.Rung.Fps);
        Assert.Null(store.Pending.Get(key)!.Rung.Fps);
    }

    [Fact]
    public void The_cap_is_told_apart_from_the_quality()
    {
        var (own, free) = (QualityProbe.QualityId(Plan, Rung), QualityProbe.QualityId(Plan, Rung with { MaxKbps = 0, Fps = 60 }));
        Assert.Equal((QualityProbe.Split(own).Quality, 6000, null), QualityProbe.Split(own));
        Assert.Equal((QualityProbe.Split(own).Quality, 0, 60), QualityProbe.Split(free));
        Assert.NotEqual(QualityProbe.Split(own).Quality, QualityProbe.Split(QualityProbe.QualityId(Plan, Rung with { Height = 720 })).Quality);
        Assert.Equal(("odd", 0, null), QualityProbe.Split("odd"));
        Assert.Equal(("上限 6,000", "不限"), (QualityProbe.CapText(6000), QualityProbe.CapText(0)));
    }

    [Fact]
    public void The_plan_of_a_job_keeps_the_cap_for_later_encodes()
    {
        var plain = JsonSerializer.Serialize(Plan with { Video = [Rung, Rung with { Id = "720-h265" }] }, ProtocolJson.Options);
        var free = PlanCrf.ApplyCaps(plain, new Dictionary<string, int> { [Rung.Id] = 0 });
        Assert.Equal([0, 6000], PlanCrf.Read(free)!.Video.Select(v => v.MaxKbps));
        Assert.Equal(free, PlanCrf.CarryOver(free, plain));
    }

    [Fact]
    public void The_plan_of_a_job_keeps_the_rate_for_later_encodes()
    {
        var plain = JsonSerializer.Serialize(Plan with { Video = [Rung, Rung with { Id = "720-h265" }] }, ProtocolJson.Options);
        var converted = PlanCrf.ApplyFps(plain, 60);
        Assert.All(PlanCrf.Read(converted)!.Video, v => Assert.Equal(60, v.Fps));
        Assert.Equal(plain, PlanCrf.ApplyFps(converted, null));
        Assert.All(PlanCrf.Read(PlanCrf.CarryOver(converted, plain))!.Video, v => Assert.Equal(60, v.Fps));
        Assert.Equal(plain, PlanCrf.CarryOver(plain, plain));
    }

    [Fact]
    public void The_frame_rate_curve_is_level_at_a_constant_rate()
    {
        var times = Enumerable.Range(0, 240).Select(i => i * 1001 / 24000.0).ToArray();
        foreach (var from in new[] { 0, 0.01, 3.3, 8.99, 9.2 })
            Assert.Equal(24000 / 1001.0, BitrateMath.FrameRate(times, from, from + 1), 6);
        Assert.True(double.IsNaN(BitrateMath.FrameRate(times, 20, 21)));
        Assert.True(double.IsNaN(BitrateMath.FrameRate([1], 0, 2)));
        // 60 fps, then 30 fps; a picture that stands still for two seconds counts as its one frame.
        double[] changing = [.. Enumerable.Range(0, 60).Select(i => i / 60.0), .. Enumerable.Range(0, 31).Select(i => 1 + i / 30.0), 4];
        Assert.Equal(60, BitrateMath.FrameRate(changing, 0, 1), 6);
        Assert.Equal(30, BitrateMath.FrameRate(changing, 1, 2), 6);
        Assert.Equal(0.5, BitrateMath.FrameRate(changing, 2.5, 3.5), 6);
        // Two tested parts: the gap between them is no frame.
        double[] parts = [.. Enumerable.Range(0, 120).Select(i => i / 24.0), .. Enumerable.Range(0, 120).Select(i => 50 + i / 24.0)];
        Assert.Equal(24, BitrateMath.FrameRate(parts, 4, 5, 5), 6);
        Assert.Equal(24, BitrateMath.FrameRate(parts, 50, 51, 55), 6);
    }

    [Fact]
    public void The_chart_shows_what_it_always_did_until_changed()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"SmoothCharts":true}""")!;
        Assert.Equal((true, true, true, false), (settings.SmoothCharts, settings.ChartBitrate, settings.ChartVmaf, settings.ChartFrameRate));
    }
}
