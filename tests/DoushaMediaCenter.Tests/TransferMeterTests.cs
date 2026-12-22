using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

public sealed class TransferMeterTests
{
    private long _now = 5000;
    private readonly List<(long Done, double Speed)> _reports = [];

    private TransferMeter Meter() => new((done, speed) => _reports.Add((done, speed)), () => _now);

    [Fact]
    public void The_speed_is_the_bytes_of_the_last_second_not_the_average()
    {
        using var meter = Meter();
        // 1000 bytes a second for ten seconds, then 100.
        for (var i = 1; i <= 100; i++)
        {
            _now += 100;
            meter.Add(i * 100);
        }
        meter.Tick();
        Assert.Equal((10_000, 1000), _reports[^1]);
        for (var i = 1; i <= 20; i++)
        {
            _now += 100;
            meter.Add(10_000 + i * 10);
        }
        meter.Tick();
        Assert.Equal((10_200, 100), _reports[^1]);
        Assert.InRange(_reports.Count, 40, 62);  // not every call
    }

    [Fact]
    public void A_transfer_that_stands_still_goes_down_to_zero()
    {
        using var meter = Meter();
        _now += 300;
        meter.Add(4000);
        _now += 10;
        meter.Add(4100);  // too soon to be reported by itself
        Assert.Equal((4000, 4000), _reports[^1]);
        _now += 500;
        meter.Tick();
        Assert.Equal((4100, 4100), _reports[^1]);
        _now += 1000;
        meter.Tick();
        Assert.Equal((4100, 0), _reports[^1]);
        // After a long silence only what came now counts.
        _now += 60_000;
        meter.Add(4600);
        Assert.Equal((4600, 500), _reports[^1]);
        // Parts that are sent again take bytes back.
        _now += 300;
        meter.Add(1000);
        Assert.Equal((1000, 0), _reports[^1]);
    }

    [Fact]
    public void The_end_is_reported_at_once_and_nothing_after_it()
    {
        var meter = Meter();
        _now += 300;
        meter.Add(10);
        meter.Add(20, last: true);
        Assert.Equal(20, _reports[^1].Done);
        var count = _reports.Count;
        meter.Dispose();
        _now += 5000;
        meter.Tick();
        meter.Add(30, last: true);
        Assert.Equal(count, _reports.Count);
    }

    [Fact]
    public async Task It_reports_by_itself_while_nothing_comes()
    {
        var zero = new TaskCompletionSource();
        using var meter = new TransferMeter((done, speed) =>
        {
            if (done == 500 && speed == 0)
                zero.TrySetResult();
        });
        meter.Add(500);
        await zero.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
