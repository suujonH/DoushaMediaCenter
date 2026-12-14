using DoushaMediaCenter.Edit;

namespace DoushaMediaEditor.Tests;

public class BoxEraseTests
{
    private static readonly BoxAt Box = new(5, 100, 100, 100, 100);

    [Fact]
    public void A_cut_that_misses_keeps_the_box()
    {
        Assert.Equal([Box], BoxErase.Subtract(Box, 0, 0, 50, 50));
        Assert.Equal([Box], BoxErase.Subtract(Box, 200, 100, 30, 30));  // touching edge only
    }

    [Fact]
    public void A_cut_covering_the_box_removes_it()
    {
        Assert.Empty(BoxErase.Subtract(Box, 90, 90, 200, 200));
    }

    [Fact]
    public void A_hole_in_the_middle_leaves_four_pieces_with_the_same_area()
    {
        var pieces = BoxErase.Subtract(Box, 140, 140, 20, 20);
        Assert.Equal(4, pieces.Count);
        Assert.Equal(100 * 100 - 20 * 20, pieces.Sum(p => p.W * p.H));
        Assert.All(pieces, p => Assert.Equal(5, p.At));
        Assert.Contains(new BoxAt(5, 100, 100, 100, 40), pieces);
        Assert.Contains(new BoxAt(5, 100, 160, 100, 40), pieces);
        Assert.Contains(new BoxAt(5, 100, 140, 40, 20), pieces);
        Assert.Contains(new BoxAt(5, 160, 140, 40, 20), pieces);
    }

    [Fact]
    public void Cutting_one_side_leaves_one_piece_and_slivers_are_dropped()
    {
        Assert.Equal([new BoxAt(5, 100, 100, 60, 100)], BoxErase.Subtract(Box, 160, 0, 500, 500));
        Assert.Empty(BoxErase.Subtract(Box, 105, 0, 500, 500));  // 5 px left over: dropped
    }

    [Fact]
    public void Apply_only_touches_erasable_boxes()
    {
        var other = new BoxAt(9, 100, 100, 100, 100);
        var result = BoxErase.Apply([Box, other], b => b.At == 5, 0, 0, 500, 500);
        Assert.Equal([other], result);
    }
}
