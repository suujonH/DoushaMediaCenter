namespace DoushaMediaCenter.Library;

/// <summary>
/// Derived images (extracted covers, uploads, transcodes) kept next to the executable as cache/ab/abcd….ext, so
/// they never need the source video again. Videos and audio are not copied here.
/// </summary>
public static class ImageCache
{
    public static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "cache");

    public static string PathFor(string sha256, string mime) =>
        Path.Combine(Root, sha256[..2], sha256 + Extension(mime));

    private static string Extension(string mime) => mime switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "image/bmp" => ".bmp",
        "image/tiff" => ".tif",
        "image/avif" => ".avif",
        "image/heic" => ".heic",
        "image/jxl" => ".jxl",
        _ => ".bin",
    };
}
