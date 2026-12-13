using DoushaMediaCenter.Edit;

namespace DoushaMediaCenter.Tests;

public sealed class EditRangesTests
{
    private const double Fps = 25;

    private static ScanSample Hit(double at, double score = 0.9, int x = 10, int y = 20, int w = 30, int h = 40) =>
        new(at, [new Detection(x, y, w, h, score, null)]);

    private static ScanSample Miss(double at) => new(at, []);

    private static DetectedRange Range(double start, double end) => new(start, end, 0, 0, 10, 10);

    [Fact]
    public void A_single_missed_sample_is_bridged_but_two_split_the_range()
    {
        ScanSample[] samples = [Hit(0), Hit(0.5), Miss(1.0), Hit(1.5), Miss(2.0), Miss(2.5), Hit(3.0)];
        var ranges = EditRanges.FromSamples(samples, 0.5, 0.5, Fps, 10);
        Assert.Equal(2, ranges.Count);
        Assert.Equal((0, 1.75), (ranges[0].Start, ranges[0].End));
        Assert.Equal((2.75, 3.25), (ranges[1].Start, ranges[1].End));
    }

    [Fact]
    public void Range_is_clamped_to_the_duration_and_unions_the_boxes()
    {
        ScanSample[] samples = [Hit(0.5, x: 10, y: 10, w: 10, h: 10), Hit(1.0, x: 30, y: 5, w: 10, h: 10)];
        var range = Assert.Single(EditRanges.FromSamples(samples, 0.5, 0.5, Fps, 1.1));
        Assert.Equal((0.25, 1.1), (range.Start, range.End));
        Assert.Equal((10, 5, 30, 15), (range.X, range.Y, range.W, range.H));
    }

    [Fact]
    public void Detections_below_the_threshold_are_not_hits()
    {
        ScanSample[] samples = [Hit(0, 0.3), Hit(0.5, 0.49), Hit(1.0, 0.5), Hit(1.5, 0.8)];
        var range = Assert.Single(EditRanges.FromSamples(samples, 0.5, 0.5, Fps, 10));
        Assert.Equal((0.75, 1.75), (range.Start, range.End));
        Assert.Empty(EditRanges.FromSamples(samples, 0.95, 0.5, Fps, 10));
        Assert.Empty(EditRanges.FromSamples([], 0.5, 0.5, Fps, 10));
    }

    [Fact]
    public void Split_uses_ranges_overlapping_an_accepted_span_and_leaves_the_rest_as_matches()
    {
        var ranges = new[] { Range(0, 2), Range(5, 8), Range(10, 12) };
        var (used, matches) = EditRanges.Split(ranges, [[6, 7]]);
        Assert.Equal([(5.0, 8.0)], used.Select(r => (r.Start, r.End)));
        Assert.Equal([(0.0, 2.0), (10.0, 12.0)], matches.Select(r => (r.Start, r.End)));

        // Touching is not overlapping; null (old sessions) uses everything.
        Assert.Empty(EditRanges.Split(ranges, [[2, 5]]).Used);
        Assert.Equal(3, EditRanges.Split(ranges, null).Used.Count);
        Assert.Empty(EditRanges.Split(ranges, []).Used);
    }

    [Fact]
    public void Subtract_can_cut_a_range_in_two_and_drops_slivers()
    {
        var cut = EditRanges.Subtract([Range(0, 10)], [(4, 6)], Fps);
        Assert.Equal([(0.0, 4.0), (6.0, 10.0)], cut.Select(r => (r.Start, r.End)));

        // Less than one frame (0.04 s) is left on the left side: dropped.
        var sliver = EditRanges.Subtract([Range(0, 10)], [(0.02, 6)], Fps);
        Assert.Equal([(6.0, 10.0)], sliver.Select(r => (r.Start, r.End)));

        Assert.Empty(EditRanges.Subtract([Range(2, 4)], [(1, 5)], Fps));
        Assert.Equal([(2.0, 4.0)], EditRanges.Subtract([Range(2, 4)], [(5, 6)], Fps).Select(r => (r.Start, r.End)));
    }

    [Fact]
    public void At_returns_the_nearest_sample_within_half_a_step()
    {
        ScanSample[] samples = [Hit(0), Hit(1.0, 0.9, x: 5), Hit(2.0, 0.2)];
        Assert.Single(EditRanges.At(samples, 1.2, 0.5, 1.0, Fps));
        Assert.Equal(5, EditRanges.At(samples, 0.9, 0.5, 1.0, Fps)[0].X);
        Assert.DoesNotContain(EditRanges.At(samples, 0.4, 0.5, 0.5, Fps), d => d.X == 5);
        Assert.DoesNotContain(EditRanges.At(samples, 1.6, 0.5, 1.0, Fps), d => d.X == 5);
        Assert.Empty(EditRanges.At(samples, 5, 0.5, 1.0, Fps));
        Assert.Empty(EditRanges.At(samples, 2.0, 0.5, 1.0, Fps));  // below the threshold
        Assert.Empty(EditRanges.At([], 1, 0.5, 1.0, Fps));
    }

    [Fact]
    public void At_uses_one_frame_as_the_step_when_the_interval_is_zero()
    {
        ScanSample[] samples = [Hit(1.0)];
        Assert.Single(EditRanges.At(samples, 1.015, 0.5, 0, Fps));   // 0.015 <= 0.02
        Assert.Empty(EditRanges.At(samples, 1.03, 0.5, 0, Fps));     // 0.03 > 0.02
    }

    [Fact]
    public void TrialSpan_uses_the_chosen_range_or_ten_seconds_around_t()
    {
        Assert.Equal((3.0, 7.0), EditRanges.TrialSpan(Range(3, 7), 50, 100));
        Assert.Equal((40.0, 60.0), EditRanges.TrialSpan(null, 50, 100));
        Assert.Equal((0.0, 14.0), EditRanges.TrialSpan(null, 4, 100));
        Assert.Equal((89.0, 100.0), EditRanges.TrialSpan(null, 99, 100));
        Assert.Equal((0.0, 5.0), EditRanges.TrialSpan(null, 2, 5));
    }
}
