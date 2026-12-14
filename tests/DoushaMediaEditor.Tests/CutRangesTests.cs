using DoushaMediaCenter.Edit;

namespace DoushaMediaEditor.Tests;

public sealed class CutRangesTests
{
    [Fact]
    public void Normalize_sorts_merges_and_clamps()
    {
        var r = CutRanges.Normalize([(30, 40), (-5, 2), (1, 4), (40, 50), (95, 120), (60, 60)], 100);
        Assert.Equal(new[] { (0.0, 4.0), (30.0, 50.0), (95.0, 100.0) }, r);
    }

    [Fact]
    public void Normalize_drops_ranges_outside_the_file()
    {
        Assert.Empty(CutRanges.Normalize([(120, 130)], 100));
    }

    [Fact]
    public void Kept_is_the_complement()
    {
        var removed = CutRanges.Normalize([(10, 20), (50, 60)], 100);
        Assert.Equal(new[] { (0.0, 10.0), (20.0, 50.0), (60.0, 100.0) }, CutRanges.Kept(removed, 100));
        Assert.Equal(80, CutRanges.KeptDuration(removed, 100), 6);
    }

    [Fact]
    public void Kept_handles_the_edges()
    {
        Assert.Equal(new[] { (5.0, 100.0) }, CutRanges.Kept([(0.0, 5.0)], 100));
        Assert.Equal(new[] { (0.0, 95.0) }, CutRanges.Kept([(95.0, 100.0)], 100));
        Assert.Empty(CutRanges.Kept([(0.0, 100.0)], 100));
        Assert.Equal(new[] { (0.0, 100.0) }, CutRanges.Kept([], 100));
    }

    [Fact]
    public void ToCut_and_FromCut_map_between_the_timelines()
    {
        (double, double)[] removed = [(10, 20), (50, 60)];
        Assert.Equal(5.0, CutRanges.ToCut(removed, 5), 6);
        Assert.Equal(10.0, CutRanges.ToCut(removed, 15), 6);
        Assert.Equal(25.0, CutRanges.ToCut(removed, 35), 6);
        Assert.Equal(50.0, CutRanges.ToCut(removed, 70), 6);
        Assert.Equal(5.0, CutRanges.FromCut(removed, 5), 6);
        Assert.Equal(20.0, CutRanges.FromCut(removed, 10), 6);
        Assert.Equal(35.0, CutRanges.FromCut(removed, 25), 6);
        Assert.Equal(70.0, CutRanges.FromCut(removed, 50), 6);
    }

    [Fact]
    public void SkipTarget_is_the_end_of_the_containing_range()
    {
        (double, double)[] removed = [(10, 20), (50, 60)];
        Assert.Equal(20.0, CutRanges.SkipTarget(removed, 10));
        Assert.Equal(20.0, CutRanges.SkipTarget(removed, 15));
        Assert.Null(CutRanges.SkipTarget(removed, 20));
        Assert.Null(CutRanges.SkipTarget(removed, 5));
        Assert.Equal(60.0, CutRanges.SkipTarget(removed, 55));
    }

    [Fact]
    public void Snap_picks_the_nearest_allowed_point_or_frame()
    {
        double[] points = [0, 0.5333, 0.7667, 1.3];
        Assert.Equal(0.5333, CutRanges.Snap(points, 0.6, 30));
        Assert.Equal(0.7667, CutRanges.Snap(points, 0.7, 30));
        Assert.Equal(0, CutRanges.Snap(points, -1, 30));
        Assert.Equal(1.3, CutRanges.Snap(points, 9, 30));
        Assert.Equal(1.0, CutRanges.Snap(null, 1.01, 30), 6);
        Assert.Equal(0.5333, CutRanges.Spacing(points, 30), 4);
        Assert.Equal(1 / 30.0, CutRanges.Spacing(null, 30), 6);
    }
}
