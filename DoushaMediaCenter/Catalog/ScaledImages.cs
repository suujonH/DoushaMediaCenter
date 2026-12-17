using DoushaMediaCenter.Library;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Catalog;

/// <summary>
/// The scaled copies that were uploaded, kept beside the originals as cache/scaled/ab/abcd…-1280.jpg and made only once.
/// A picture that is small enough as it is has no copy.
/// </summary>
public sealed class ScaledImages(Func<string, byte[]?> readOriginal, string? root = null)
{
    private static readonly (string Extension, string Mime)[] Kinds = [(".jpg", "image/jpeg"), (".webp", "image/webp")];

    private readonly string _root = root ?? Path.Combine(ImageCache.Root, "scaled");

    private string PathOf(string sha256, int side, string extension) => Path.Combine(_root, sha256[..2], $"{sha256}-{side}{extension}");

    /// <summary>The picture with its longest side at most <paramref name="side"/>; null if there is none or it cannot be decoded.</summary>
    /// <param name="missing">True when neither the copy nor the original is there.</param>
    public ScaledImage? Get(string sha256, int side, out bool missing)
    {
        missing = false;
        foreach (var (extension, mime) in Kinds)
        {
            var path = PathOf(sha256, side, extension);
            if (File.Exists(path) && File.ReadAllBytes(path) is var kept && ImageImporter.Probe(kept) is { } info)
                return new ScaledImage(kept, mime, info.Width, info.Height);
        }
        if (readOriginal(sha256) is not { } original)
        {
            missing = true;
            return null;
        }
        var scaled = ImageScaler.Scale(original, side);
        if (scaled != null && !ReferenceEquals(scaled.Data, original))
            Keep(PathOf(sha256, side, Kinds.First(k => k.Mime == scaled.Mime).Extension), scaled.Data);
        return scaled;
    }

    private static void Keep(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, data);
        File.Move(temp, path, overwrite: true);
    }
}
