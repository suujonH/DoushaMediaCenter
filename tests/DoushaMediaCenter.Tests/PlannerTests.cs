using System.Text.Json;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public class PlannerTests
{
    private static readonly AudioSettings Audio = new();

    private static SourceInfo Source(int width, int height, long bitRate = 20_000_000, int rotation = 0,
        IReadOnlyList<SourceAudio>? audio = null, IReadOnlyList<SourceSubtitle>? subtitles = null) =>
        new(width, height, rotation, bitRate, "yuv420p", audio ?? [new SourceAudio(0, 2, 320_000, "jpn")], subtitles ?? []);

    [Fact]
    public void Ladder_1080p_source_gets_fitted_rungs_without_upscaling()
    {
        var rungs = TranscodePlanner.Ladder(1920, 1080, [2160, 1440, 1080, 720, 480, 240]);
        Assert.Equal([(1080, 1920, 1080), (720, 1280, 720), (480, 854, 480), (240, 426, 240)], rungs);
    }

    [Fact]
    public void A_largest_size_gives_smaller_files_their_own_best()
    {
        static VideoRung R(int box, string codec) => new($"{box}-{codec}", codec, box * 16 / 9, box, 22, 0);
        VideoRung[] full = [R(1080, "h264"), R(1080, "h265"), R(720, "h264"), R(720, "h265")], small = [R(720, "h265"), R(480, "h265")];
        Assert.Equal("1080-h265", TranscodePlanner.AtMost(full, 1080, "h265")!.Id);
        Assert.Equal("720-h265", TranscodePlanner.AtMost(small, 1080, "h265")!.Id);
        Assert.Equal("720-h264", TranscodePlanner.AtMost(full, 720, "h264")!.Id);
        Assert.Equal("720-h265", TranscodePlanner.AtMost(small, 1080, "h264")!.Id);
        Assert.Equal("480-h265", TranscodePlanner.AtMost(small, 240, "h265")!.Id);
        Assert.Null(TranscodePlanner.AtMost([], 1080, "h265"));
    }

    [Fact]
    public void Ladder_drops_rung_with_less_than_one_and_a_half_times_fewer_pixels()
    {
        // 1440×810 → 1280×720 has only 1.27× fewer pixels: dropped.
        var rungs = TranscodePlanner.Ladder(1440, 810, [2160, 1440, 1080, 720, 480, 240]);
        Assert.Equal([1080, 480, 240], rungs.Select(r => r.Box));
        Assert.Equal((1440, 810), (rungs[0].Width, rungs[0].Height));
    }

    [Fact]
    public void Ladder_fits_wide_pictures_into_16_9_boxes()
    {
        var rungs = TranscodePlanner.Ladder(1280, 544, [2160, 1440, 1080, 720, 480, 240]);
        Assert.Equal([(720, 1280, 544), (480, 854, 362), (240, 426, 182)], rungs);
    }

    [Fact]
    public void Ladder_keeps_4k_rungs_for_4k_source()
    {
        var rungs = TranscodePlanner.Ladder(3840, 2160, [2160, 1440, 1080, 720, 480, 240]);
        Assert.Equal([2160, 1440, 1080, 720, 480, 240], rungs.Select(r => r.Box));
    }

    [Fact]
    public void Plan_uses_display_size_of_rotated_video()
    {
        var plan = TranscodePlanner.Plan(Source(1920, 1080, rotation: 90), new TranscodePreset(), Audio);
        Assert.All(plan.Video, v => Assert.True(v.Width <= 1080 && v.Height > v.Width));
        Assert.Equal((1080, 1920), (plan.Video[0].Width, plan.Video[0].Height));
    }

    [Fact]
    public void Caps_scale_with_pixels_and_never_exceed_source()
    {
        var plan = TranscodePlanner.Plan(Source(1920, 1080, bitRate: 20_000_000), new TranscodePreset(), Audio);
        var caps = plan.Video.ToDictionary(v => v.Id, v => v.MaxKbps);
        Assert.Equal(6000, caps["1080-h265"]);
        Assert.Equal(3300, caps["720-h265"]);   // 6000 × (1280·720 / 1920·1080)^0.75 ≈ 3266
        Assert.True(caps["480-h265"] < caps["720-h265"]);
        Assert.True(caps["240-h265"] < caps["480-h265"]);

        var lowBitRate = TranscodePlanner.Plan(Source(1920, 1080, bitRate: 2_500_000), new TranscodePreset(), Audio);
        Assert.Equal(2500, lowBitRate.Video[0].MaxKbps);
        Assert.All(lowBitRate.Video, v => Assert.True(v.MaxKbps <= 2500));
    }

    [Fact]
    public void Both_codecs_make_a_ladder_each_with_their_own_crf()
    {
        var preset = new TranscodePreset { Codecs = ["h265", "h264"], CrfH265 = 22, CrfH264 = 20 };
        var plan = TranscodePlanner.Plan(Source(1280, 720), preset, Audio);
        Assert.Equal(["720-h265", "720-h264", "480-h265", "480-h264", "240-h265", "240-h264"], plan.Video.Select(v => v.Id));
        Assert.All(plan.Video.Where(v => v.Codec == "h264"), v => Assert.Equal(20, v.Crf));
        Assert.True(plan.Video.First(v => v.Id == "720-h264").MaxKbps > plan.Video.First(v => v.Id == "720-h265").MaxKbps);
    }

    [Fact]
    public void Max_rungs_keeps_the_largest()
    {
        var plan = TranscodePlanner.Plan(Source(3840, 2160), new TranscodePreset { MaxRungs = 2 }, Audio);
        Assert.Equal(["2160-h265", "1440-h265"], plan.Video.Select(v => v.Id));
    }

    [Fact]
    public void Audio_bit_rate_is_capped_at_the_source_track()
    {
        var source = Source(1920, 1080, audio:
        [
            new SourceAudio(0, 2, 128_000, "jpn"),
            new SourceAudio(1, 6, 640_000, "eng"),
            new SourceAudio(2, 1, 0, null),
        ]);
        var plan = TranscodePlanner.Plan(source, new TranscodePreset { AudioKbps = 192, MaxAudioChannels = 2 }, Audio);
        Assert.Equal(128, plan.Audio[0].Kbps);         // source is below the preset
        Assert.Equal((2, 192), (plan.Audio[1].Channels, plan.Audio[1].Kbps)); // downmixed to stereo
        Assert.Equal((1, 96), (plan.Audio[2].Channels, plan.Audio[2].Kbps));  // mono, unknown source rate
        Assert.All(plan.Audio, a => Assert.Equal((true, -16.0, -1.5), (a.Normalize, a.LoudnessTarget, a.TruePeak)));

        var surround = TranscodePlanner.Plan(source, new TranscodePreset { AudioKbps = 192, MaxAudioChannels = 6 }, Audio);
        Assert.Equal((6, 384), (surround.Audio[1].Channels, surround.Audio[1].Kbps));
    }

    [Fact]
    public void Text_subtitles_become_webvtt_pgs_stays_and_others_are_skipped()
    {
        var source = Source(1920, 1080, subtitles:
        [
            new SourceSubtitle(0, "SRT", "chi"), new SourceSubtitle(1, "ASS", "chi"), new SourceSubtitle(2, "PGS", "eng"),
            new SourceSubtitle(3, "VobSub", "eng"),
        ]);
        var plan = TranscodePlanner.Plan(source, new TranscodePreset(), Audio);
        Assert.Equal([(0, "webvtt"), (1, "webvtt"), (2, "pgs")], plan.Subtitles.Select(s => (s.TrackIndex, s.Format)));
        Assert.Empty(TranscodePlanner.Plan(source, new TranscodePreset { IncludeSubtitles = false }, Audio).Subtitles);
    }

    [Fact]
    public void Plan_json_matches_the_protocol_shape()
    {
        var plan = TranscodePlanner.Plan(Source(1920, 1080), new TranscodePreset(), Audio);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(plan, ProtocolJson.Options));
        var root = json.RootElement;
        Assert.Equal(6, root.GetProperty("segmentSeconds").GetInt32());
        Assert.Equal("slow", root.GetProperty("preset").GetString());
        var rung = root.GetProperty("video")[0];
        Assert.Equal("1080-h265", rung.GetProperty("id").GetString());
        foreach (var name in new[] { "codec", "width", "height", "crf", "maxKbps" })
            Assert.True(rung.TryGetProperty(name, out _), name);
        var audio = root.GetProperty("audio")[0];
        foreach (var name in new[] { "trackIndex", "codec", "kbps", "channels", "normalize", "loudnessTarget", "truePeak" })
            Assert.True(audio.TryGetProperty(name, out _), name);
        Assert.False(root.GetProperty("tonemapHdr").GetBoolean());
        Assert.False(root.GetProperty("deinterlace").GetBoolean());
    }

    [Fact]
    public void Interlaced_and_hdr_sources_turn_on_deinterlace_and_tonemap()
    {
        var plan = TranscodePlanner.Plan(Source(1920, 1080) with { Interlaced = true, ColorTransfer = "smpte2084" }, new TranscodePreset(), Audio);
        Assert.True(plan.Deinterlace);
        Assert.True(plan.TonemapHdr);
        var sdr = TranscodePlanner.Plan(Source(1920, 1080) with { ColorTransfer = "bt709" }, new TranscodePreset(), Audio);
        Assert.False(sdr.Deinterlace);
        Assert.False(sdr.TonemapHdr);
    }

    [Fact]
    public void Idet_log_gives_the_interlaced_share()
    {
        const string log = "[Parsed_idet_0 @ 0] Single frame detection: TFF:    24 BFF:     0 Progressive:   419 Undetermined:    58\n" +
                           "[Parsed_idet_0 @ 0] Multi frame detection: TFF:    33 BFF:     0 Progressive:   468 Undetermined:     0\n";
        Assert.Equal(33.0 / 501, Library.Ffmpeg.ParseIdet(log)!.Value, 6);
        Assert.Null(Library.Ffmpeg.ParseIdet("Multi frame detection: TFF: 0 BFF: 0 Progressive: 0 Undetermined: 9"));
        Assert.Null(Library.Ffmpeg.ParseIdet("no idet here"));
    }
}
