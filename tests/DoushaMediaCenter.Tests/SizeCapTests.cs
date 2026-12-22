using DoushaMediaCenter.Views;

namespace DoushaMediaCenter.Tests;

public sealed class SizeCapTests
{
    [Fact]
    public void The_cap_is_the_one_the_files_share_and_blank_when_they_differ()
    {
        Assert.Equal(new SizeCap(2500, 2500), SizeCap.Of([(2500, 6000), (2500, 3000)]));
        Assert.Equal(new SizeCap(null, 6000), SizeCap.Of([(2500, 6000), (0, 6000)]));
        Assert.Equal(new SizeCap(0, 6000), SizeCap.Of([(0, 6000), (0, 3000)]));  // none, but ticking brings the presets' largest
        Assert.Equal(new SizeCap(0, 6000), SizeCap.Of([(0, 0)]));
    }
}
