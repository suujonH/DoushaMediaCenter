namespace DoushaMediaCenter.Edit;

/// <summary>Removing a rectangle from the user's boxes (Alt-drag on the picture).</summary>
public static class BoxErase
{
    /// <summary>
    /// The box minus the cut, as up to four boxes (full-width bands above and below, then the sides); pieces thinner
    /// than <paramref name="min"/> are dropped. A box the cut misses comes back unchanged.
    /// </summary>
    public static IReadOnlyList<BoxAt> Subtract(BoxAt box, int x, int y, int w, int h, int min = 8)
    {
        int l = Math.Max(box.X, x), t = Math.Max(box.Y, y);
        int r = Math.Min(box.X + box.W, x + w), b = Math.Min(box.Y + box.H, y + h);
        if (l >= r || t >= b)
            return [box];
        var pieces = new List<BoxAt>
        {
            box with { H = t - box.Y },                                   // above
            box with { Y = b, H = box.Y + box.H - b },                    // below
            box with { Y = t, W = l - box.X, H = b - t },                 // left
            box with { X = r, Y = t, W = box.X + box.W - r, H = b - t },  // right
        };
        return pieces.Where(p => p.W >= min && p.H >= min).ToList();
    }

    /// <summary>Each of <paramref name="boxes"/> that <paramref name="erasable"/> allows, minus the cut; the rest unchanged.</summary>
    public static List<BoxAt> Apply(IEnumerable<BoxAt> boxes, Func<BoxAt, bool> erasable, int x, int y, int w, int h, int min = 8) =>
        boxes.SelectMany(b => erasable(b) ? Subtract(b, x, y, w, h, min) : [b]).ToList();
}
