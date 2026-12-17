using DoushaMediaCenter.Data;
using SkiaSharp;

namespace DoushaMediaCenter.Views.Metadata;

/// <param name="Key">Identifies the picture: its SHA-256, else its URL.</param>
/// <param name="Source">Name of the source, shown under it.</param>
/// <param name="Language">Of the text on it, when the source says.</param>
public sealed record ImageCandidate(string Key, ImageType Type, string Source, int? Width = null, int? Height = null, string? Language = null);

/// <summary>What a picture looks like, to tell whether another is the same one in another size or quality.</summary>
/// <param name="Bytes">Of the original file; null when not known.</param>
internal sealed record PictureLook(float[] Pattern, float[] Colors, int Width, int Height, long? Bytes)
{
    private const int Side = 32, Cells = 4;

    // The same picture compressed or scaled is above 0.99; with another title on it, below.
    private const double Alike = 0.985;

    public double Ratio => (double)Width / Height;

    public double Quality => (double)Width * Height * Math.Max(1, Bytes ?? 1);

    /// <summary>The size is that of the bytes unless they are a small version of the picture.</summary>
    public static PictureLook? Of(byte[] picture, int? width, int? height, long? bytes)
    {
        using var data = SKData.CreateCopy(picture);
        using var codec = SKCodec.Create(data);
        using var bitmap = codec == null ? null : SKBitmap.Decode(codec);
        if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0)
            return null;
        using var small = new SKBitmap(new SKImageInfo(Side, Side, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(small))
        {
            // Logos are white or black on nothing.
            canvas.Clear(new SKColor(128, 128, 128));
            using var image = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(image, new SKRect(0, 0, Side, Side), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        var (pattern, colors) = (new float[Side * Side], new float[Cells * Cells * 3]);
        const float share = (float)(Cells * Cells) / (Side * Side);
        for (var y = 0; y < Side; y++)
        {
            for (var x = 0; x < Side; x++)
            {
                var pixel = small.GetPixel(x, y);
                pattern[y * Side + x] = 0.299f * pixel.Red + 0.587f * pixel.Green + 0.114f * pixel.Blue;
                var cell = (y * Cells / Side * Cells + x * Cells / Side) * 3;
                colors[cell] += pixel.Red * share;
                colors[cell + 1] += pixel.Green * share;
                colors[cell + 2] += pixel.Blue * share;
            }
        }
        var mean = pattern.Average();
        var length = (float)Math.Sqrt(pattern.Sum(p => (p - mean) * (p - mean)));
        // One plain color has no pattern: only the colors count.
        pattern = length < Side ? new float[pattern.Length] : pattern.Select(p => (p - mean) / length).ToArray();
        return new PictureLook(pattern, colors, width is > 0 ? width.Value : bitmap.Width, height is > 0 ? height.Value : bitmap.Height, bytes);
    }

    private bool IsPlain => Pattern.All(p => p == 0);

    public bool IsLike(PictureLook other)
    {
        if (Math.Abs(Ratio / other.Ratio - 1) > 0.03)
            return false;
        float difference = 0;
        for (var i = 0; i < Colors.Length; i++)
            difference += Math.Abs(Colors[i] - other.Colors[i]);
        if (difference / Colors.Length > 12)
            return false;
        float same = 0;
        for (var i = 0; i < Pattern.Length; i++)
            same += Pattern[i] * other.Pattern[i];
        return same >= Alike || IsPlain && other.IsPlain;
    }
}

/// <summary>One picture as the sources have it: the same in several sizes and qualities.</summary>
/// <param name="Members">Once per picture and source, the best first.</param>
/// <param name="Types">What the sources say it is.</param>
internal sealed record PictureGroup(IReadOnlyList<(ImageCandidate Picture, PictureLook? Look)> Members, IReadOnlyList<ImageType> Types)
{
    public string Best => Members[0].Picture.Key;

    public double? Ratio => Members[0] switch
    {
        (_, { } look) => look.Ratio,
        ({ Width: > 0 and var w, Height: > 0 and var h }, _) => (double)w / h,
        _ => null,
    };

    /// <summary>Puts together what looks the same; a picture that was not looked at yet only goes with itself.</summary>
    public static IReadOnlyList<PictureGroup> Of(IReadOnlyList<ImageCandidate> candidates, IReadOnlyDictionary<string, PictureLook> looks)
    {
        var groups = new List<(PictureLook? Look, string? Language, List<ImageCandidate> All)>();
        foreach (var same in candidates.GroupBy(c => c.Key))
        {
            var look = looks.GetValueOrDefault(same.Key);
            var language = same.Select(c => c.Language).FirstOrDefault(l => l != null);
            var i = look == null ? -1 : groups.FindIndex(g => g.Look != null && (language == null || g.Language == null || g.Language == language) && g.Look.IsLike(look));
            if (i < 0)
            {
                groups.Add((look, language, [.. same]));
            }
            else
            {
                groups[i].All.AddRange(same);
                groups[i] = groups[i] with { Language = groups[i].Language ?? language };
            }
        }
        return groups.Select(g => new PictureGroup(
            g.All.DistinctBy(c => (c.Key, c.Source)).Select(c => (Picture: c, Look: looks.GetValueOrDefault(c.Key))).OrderByDescending(m => m.Look?.Quality ?? 0).ToList(),
            g.All.Select(c => c.Type).Distinct().Order().ToList())).ToList();
    }

    /// <summary>Those most sources have first, then those that fit the place best.</summary>
    public static IReadOnlyList<PictureGroup> Sort(IEnumerable<PictureGroup> groups, double ratio) =>
        groups.OrderByDescending(g => g.Members.Count).ThenBy(g => g.Ratio is { } own ? Math.Round(Math.Abs(Math.Log(own / ratio)), 2) : 99).ToList();
}
