using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter.Tests;

public sealed class SharedOptionTests
{
    [Fact]
    public void Only_what_all_have_is_shown()
    {
        Assert.Equal("a", Shared.Of(["a", "a"]));
        Assert.Null(Shared.Of(["a", "b", "a"]));
        Assert.Null(Shared.Of<string>([]));
        Assert.Equal(22.0, Shared.OfValues([22.0, 22.0]));
        Assert.Null(Shared.OfValues([true, false]));
    }

    [Fact]
    public void A_frame_rate_for_several_files_is_the_option_each_has_for_it()
    {
        var thirty = FrameRates.Several.First(r => r.Name == "30");
        Assert.Equal(30, FrameRates.For(thirty, 24000 / 1001.0, false).Fps);
        Assert.Null(FrameRates.For(thirty, 30, false).Fps);  // its own: nothing to convert
        Assert.Equal("29.97", FrameRates.For(FrameRates.Current, 30000 / 1001.0, false).Name);
        Assert.Equal(FrameRates.Dynamic, FrameRates.For(FrameRates.Current, 25, true));
        Assert.Equal(FrameRates.Dynamic, FrameRates.For(FrameRates.Dynamic, 25, false));
    }
}
