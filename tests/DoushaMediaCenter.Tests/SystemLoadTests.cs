using DoushaMediaCenter.Library;
using DoushaMediaCenter.Views;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Tests;

public sealed class SystemLoadTests
{
    [Fact]
    public void Shares_are_between_0_and_100()
    {
        Assert.Equal(75, SystemLoad.Busy(25, 100));
        Assert.Equal(0, SystemLoad.Busy(101, 100));
        Assert.Null(SystemLoad.Busy(0, 0));
        Assert.Equal(25, new LoadSample(null, 1, 4, null, null, null).Ram);
        Assert.Null(new LoadSample(null, 1, 4, null, null, null).Vram);
        Assert.Equal(50, new LoadSample(null, 1, 4, 0, 2, 4).Vram);
    }

    [Fact]
    public void The_computer_can_be_read()
    {
        var load = new SystemLoad();
        Assert.Null(load.Read().Cpu);
        Thread.Sleep(100);
        var sample = load.Read();
        Assert.InRange(sample.Cpu!.Value, 0, 100);
        Assert.InRange(sample.Ram!.Value, 1, 100);
        if (sample.Vram is { } vram)
            Assert.InRange(vram, 0, 100);
    }

    [Fact]
    public void The_colour_warns()
    {
        Assert.Same(Ui.Green, LoadBar.BrushOf(39));
        Assert.Same(Ui.Amber, LoadBar.BrushOf(40));
        Assert.Same(Ui.Red, LoadBar.BrushOf(80));
    }
}
