using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Views.Metadata;
using SkiaSharp;

namespace DoushaMediaCenter.Tests;

public sealed class PictureGroupTests
{
    /// <summary>A poster of circles that depend on the seed, with bars for a title.</summary>
    private static byte[] Poster(int seed, int width, int height, int[]? title = null, SKEncodedImageFormat format = SKEncodedImageFormat.Png, int quality = 100)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColor.Parse("#203050"));
            canvas.Scale(width / 600f, height / 900f);
            var random = new Random(seed);
            for (var i = 0; i < 12; i++)
            {
                using var paint = new SKPaint { Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)), IsAntialias = true };
                canvas.DrawCircle(random.Next(600), random.Next(900), random.Next(40, 160), paint);
            }
            using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
            foreach (var at in title ?? [0, 1, 2, 3, 4])
                canvas.DrawRect(60 + at * 100, 700, 80, 110, white);
        }
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, quality).ToArray();
    }

    private static PictureLook Look(byte[] bytes) => PictureLook.Of(bytes, null, null, bytes.Length)!;

    [Fact]
    public void The_same_picture_in_other_sizes_and_qualities_is_alike()
    {
        var full = Look(Poster(1, 1200, 1800));
        Assert.True(full.IsLike(Look(Poster(1, 300, 450, format: SKEncodedImageFormat.Jpeg, quality: 50))));
        Assert.False(full.IsLike(Look(Poster(2, 1200, 1800))));
        Assert.False(full.IsLike(Look(Poster(1, 1200, 675))));
        Assert.False(full.IsLike(Look(Poster(1, 1200, 1800, [0, 4]))));
        Assert.Null(PictureLook.Of([1, 2, 3], null, null, 3));
    }

    [Fact]
    public void Groups_take_the_best_version_and_sort_by_count_then_fit()
    {
        var looks = new Dictionary<string, PictureLook>
        {
            ["small"] = Look(Poster(1, 300, 450)), ["large"] = Look(Poster(1, 1200, 1800)), ["wide"] = Look(Poster(3, 900, 500)), ["fits"] = Look(Poster(4, 400, 600)),
            ["en"] = Look(Poster(5, 400, 600)), ["zh"] = Look(Poster(5, 500, 750)),
        };
        var groups = PictureGroup.Of(
        [
            new("wide", ImageType.Primary, "A"), new("small", ImageType.Primary, "A"), new("large", ImageType.Thumb, "B"), new("large", ImageType.Primary, "B"), new("fits", ImageType.Backdrop, "B"),
            new("en", ImageType.Primary, "C", Language: "en"), new("zh", ImageType.Primary, "C", Language: "zh"), new("later", ImageType.Primary, "C"),
        ], looks);

        var same = groups.Single(g => g.Members.Count > 1);
        Assert.Equal(("large", 2), (same.Best, same.Members.Count));
        Assert.Equal([ImageType.Primary, ImageType.Thumb], same.Types);
        Assert.Equal(["large", "fits", "en", "zh", "wide", "later"], PictureGroup.Sort(groups, 2.0 / 3).Select(g => g.Best));
    }

    [Fact]
    public void Sizes_never_enlarge_and_the_highest_is_the_default()
    {
        Assert.Equal([(1280, 853, 1280), (960, 640, 960), (640, 427, 640)], ImageSizes.Offer(ImageType.Primary, 1000, 1500));
        Assert.Equal([(1280, 800, 538), (640, 640, 430)], ImageSizes.Offer(ImageType.Primary, 800, 538));
        Assert.Equal([(2560, 2560, 1440), (1920, 1920, 1080), (1280, 1280, 720)], ImageSizes.Offer(ImageType.Backdrop, 3840, 2160));
        Assert.Equal((2560, 1920, 1280), (ImageSizes.SideOf(ImageType.Backdrop, null), ImageSizes.SideOf(ImageType.Backdrop, 1920), ImageSizes.SideOf(ImageType.Primary, 1920)));
        Assert.True(ImageSizes.Fills(ImageType.Primary, ImageSizes.Poster, 0.7));
        Assert.False(ImageSizes.Fills(ImageType.Primary, ImageSizes.Poster, 1.5));
    }

    [Theory]
    [InlineData(2.0 / 3, "2:3")]
    [InlineData(853.0 / 1280, "2:3")]
    [InlineData(16.0 / 9, "16:9")]
    [InlineData(2.78, "2.78:1")]
    [InlineData(1000.0 / 185, "5.41:1")]
    [InlineData(0.69, "0.69:1")]
    public void Ratios_are_named_as_usual(double ratio, string name) => Assert.Equal(name, ImageSizes.NameOf(ratio));
}
