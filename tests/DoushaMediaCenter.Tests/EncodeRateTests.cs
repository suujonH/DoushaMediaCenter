using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter.Tests;

public sealed class EncodeRateTests
{
    [Fact]
    public void The_rate_is_that_of_the_last_second_not_the_average()
    {
        var rate = new RateWindow();
        Assert.Null(rate.At(0));
        rate.Add(0.5, 1);
        Assert.Null(rate.At(0.6));
        // 2x for ten seconds, then 4x.
        for (var i = 2; i <= 20; i++)
            rate.Add(i * 0.5, i);
        Assert.Equal(2, rate.At(10)!.Value, 3);
        rate.Add(10.5, 22);
        rate.Add(11, 24);
        Assert.Equal(4, rate.At(11)!.Value, 3);
        // Reports a little early still make a whole second.
        rate.Add(11.48, 25.92);
        rate.Add(11.96, 27.84);
        Assert.Equal(4, rate.At(12)!.Value, 3);
    }

    [Fact]
    public void The_rate_is_zero_when_nothing_moves_or_is_reported()
    {
        var rate = new RateWindow();
        rate.Add(0, 0);
        rate.Add(1, 3);
        Assert.Equal(3, rate.At(2)!.Value, 3);
        Assert.Equal(0, rate.At(5));
        rate.Add(6, 3);
        rate.Add(7, 3);
        Assert.Equal(0, rate.At(7));
        rate.Clear();
        Assert.Null(rate.At(7));
    }

    [Theory]
    [InlineData(3.03, 24000 / 1001.0, "73fps(3.03x)")]
    [InlineData(0.5, 24.0, "12fps(0.50x)")]
    [InlineData(0, 25.0, "0fps(0.00x)")]
    [InlineData(3.03, null, "3.03x")]
    public void The_rate_is_shown_in_frames_and_as_a_multiplier(double speed, double? frameRate, string text) =>
        Assert.Equal(text, JobRow.RateText(speed, frameRate));
}
