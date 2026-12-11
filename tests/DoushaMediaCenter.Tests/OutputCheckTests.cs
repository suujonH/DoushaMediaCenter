using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Tests;

public class OutputCheckTests
{
    [Theory]
    [InlineData("h264", true)]
    [InlineData("HEVC", true)]
    [InlineData("av1", false)]
    public void VideoCodecs(string value, bool ok) => Assert.Equal(ok, OutputCheck.VideoCodec(value) == null);

    [Theory]
    [InlineData("1280×720", null)]
    [InlineData("1280x720", null)]
    [InlineData("3840×2160", "不会放大，最高 1920×1080")]
    [InlineData("1279×720", "宽和高需为偶数")]
    [InlineData("big", "格式应为 宽×高")]
    public void Resolution(string value, string? warning) => Assert.Equal(warning, OutputCheck.Resolution(value, 1920, 1080));

    [Theory]
    [InlineData("5000 kb/s", 5000.0)]
    [InlineData("5 Mb/s", 5000.0)]
    [InlineData("768", 768.0)]
    [InlineData("fast", null)]
    public void BitRates(string value, double? kbps) => Assert.Equal(kbps, OutputCheck.ParseKbps(value));

    [Fact]
    public void BitRateNeverAboveSource() =>
        Assert.Equal("不会超过原码率 8000 kb/s", OutputCheck.BitRate("9000", 8_000_000));

    [Theory]
    [InlineData("stereo", 2)]
    [InlineData("5.1(side)", 6)]
    [InlineData("7.1", 8)]
    [InlineData("2 声道", 2)]
    [InlineData("mono", 1)]
    [InlineData("surround", null)]
    public void ChannelLayouts(string value, int? channels) => Assert.Equal(channels, OutputCheck.ParseChannels(value));

    [Fact]
    public void ChannelsAreNeverAdded()
    {
        Assert.Null(OutputCheck.Channels("stereo", 6));
        Assert.Equal("不会增加声道，原为 2", OutputCheck.Channels("5.1", 2));
    }

    [Fact]
    public void AudioWhatTheWorkerEncodes()
    {
        Assert.Null(OutputCheck.AudioCodec("AAC"));
        Assert.Null(OutputCheck.AudioCodec("opus"));
        Assert.NotNull(OutputCheck.AudioCodec("eac3"));
        Assert.Null(OutputCheck.SampleRate("48 kHz"));
        Assert.Null(OutputCheck.SampleRate("48000"));
        Assert.NotNull(OutputCheck.SampleRate("44.1 kHz"));
    }
}
