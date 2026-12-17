using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Catalog;

/// <summary>The sizes a picture can be scaled to, and how Jellyfin shows it.</summary>
public static class ImageSizes
{
    // Longest sides. A backdrop fills the screen; the others are shown small.
    private static readonly int[] Wide = [ImageScaler.PhotoSide, 1920, 1280], Small = [ImageScaler.ItemImageSide, 960, 640];

    public static IReadOnlyList<int> Of(ImageType type) => type == ImageType.Backdrop ? Wide : Small;

    /// <summary>The longest side of the scaled copy; the highest there is until another was chosen.</summary>
    public static int SideOf(ImageType type, int? chosen) => Of(type) is var sides && chosen is { } side && sides.Contains(side) ? side : sides[0];

    /// <summary>What a picture of this size can become, the highest first. It is never made larger.</summary>
    public static IReadOnlyList<(int Side, int Width, int Height)> Offer(ImageType type, int width, int height)
    {
        var longest = Math.Max(width, height);
        return Of(type).Where((side, i) => i == 0 || side < longest).Select(side =>
        {
            var scale = Math.Min(1.0, (double)side / longest);
            return (side, Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
        }).ToList();
    }

    /// <summary>Width to height of the place Jellyfin shows the type in.</summary>
    /// <param name="poster">For a Primary picture: an episode's is wide, music's square.</param>
    public static double Ratio(ImageType type, double poster) => type switch
    {
        ImageType.Primary => poster,
        ImageType.Banner => 1000.0 / 185,
        // Its place is 25 % of the window's width and 16 % of its height.
        ImageType.Logo => 2.78,
        _ => 16.0 / 9,
    };

    public const double Poster = 2.0 / 3, Episode = 16.0 / 9, Square = 1;

    private static readonly (int Width, int Height)[] Usual = [(1, 1), (2, 3), (3, 2), (3, 4), (4, 3), (4, 5), (5, 4), (5, 7), (7, 5), (9, 16), (16, 9), (16, 10), (21, 9)];

    /// <summary>A ratio as it is usually written, such as 2:3, or else as 2.78:1.</summary>
    public static string NameOf(double ratio)
    {
        var (width, height) = Usual.MinBy(u => Math.Abs(ratio * u.Height / u.Width - 1));
        return Math.Abs(ratio * height / width - 1) <= 0.01 ? $"{width}:{height}" : FormattableString.Invariant($"{ratio:0.##}:1");
    }

    /// <summary>Whether Jellyfin fills the place and cuts off the rest: always for backdrops, for cards only when little is lost.</summary>
    public static bool Fills(ImageType type, double ratio, double picture) => type switch
    {
        ImageType.Backdrop => true,
        ImageType.Logo => false,
        _ => Math.Abs(picture - ratio) / ratio <= 0.2,
    };
}
