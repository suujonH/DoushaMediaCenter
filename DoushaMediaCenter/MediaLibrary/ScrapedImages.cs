using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>
/// Pictures the sources have: the bytes are in the <see cref="ImageCache"/>, the address in ScrapedImage. Only one that
/// is used gets a File row, so the others are no orphaned files.
/// </summary>
/// <param name="resolve">The address to ask now for a recorded one (the app's own MetaTube server has another port each time).</param>
public sealed class ScrapedImages(ScrapeStore store, ImageImporter importer, Func<string, CancellationToken, Task<string>>? resolve = null)
{
    /// <summary>Downloads the picture unless it is there already; returns its SHA-256.</summary>
    public async Task<string> GetAsync(string url, CancellationToken ct = default)
    {
        if (Find(url) is { } known)
            return known.Image.Sha256;
        var bytes = await importer.FetchAsync(resolve == null ? url : await resolve(url, ct), ct);
        var (image, _) = importer.Cache(bytes, NameOf(url));
        store.PutImage(image with { Url = Key(url) });
        return image.Sha256;
    }

    /// <summary>The downloaded picture's file; null if it was not downloaded or is gone.</summary>
    public string? PathOf(string url) => Find(url)?.Path;

    /// <summary>Records a downloaded picture as a file, which an item or library can then have; returns its SHA-256.</summary>
    public string Use(string url)
    {
        var path = PathOf(url) ?? throw new InvalidOperationException($"图片还没有下载：{url}");
        return importer.Import(File.ReadAllBytes(path), imported: false, NameOf(url));
    }

    private (ScrapedImageRecord Image, string Path)? Find(string url) =>
        store.GetImage(Key(url)) is { } image && ImageCache.PathFor(image.Sha256, image.Mime) is var path && File.Exists(path) ? (image, path) : null;

    private static string NameOf(string url) => Path.GetFileName(new Uri(url).AbsolutePath);

    /// <summary>A picture of a MetaTube server on this computer; the port says nothing about it.</summary>
    internal static bool IsLocalMetaTube(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.AbsolutePath.StartsWith("/v1/images/", StringComparison.Ordinal);

    private static string Key(string url) => IsLocalMetaTube(url) ? "http://localhost" + new Uri(url).PathAndQuery : url;
}
