using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>
/// The pictures an item can have, for <see cref="ImagePicker"/>: one downloaded already goes by its hash, so the same picture of
/// two sources is one; what is saved goes by its address again (<see cref="LibraryService.SetImagesAsync"/>).
/// </summary>
internal sealed class ItemPictures(LibraryService service, CancellationToken ct)
{
    // The picker shows them by height: an upright one needs less width.
    private static int PreviewWidth(int? width, int? height, ImageType type) => (width is > 0 && height is > 0 ? width < height : type == ImageType.Primary) ? 240 : 400;

    private readonly Dictionary<string, string> _addresses = [];

    /// <param name="itemId">The item, when there is one: its own pictures come first.</param>
    /// <param name="videoSha">Offers the pictures in this video.</param>
    public IReadOnlyList<ImageCandidate> Offer(IReadOnlyList<ItemScrape> sources, string? itemId, string? videoSha)
    {
        var offered = new List<ImageCandidate>();
        if (itemId != null)
            offered.AddRange(service.Store.ListImages(itemId).Select(i => Recorded(i.Sha256, i.Type, "当前")));
        foreach (var source in sources)
            offered.AddRange(source.Images.DistinctBy(i => (i.Type, i.Url)).Select(i => Scraped(i, SourceNames.Of(service, source.Provider))));
        if (videoSha != null)
            offered.AddRange(service.PicturesIn(videoSha).Select(sha => Recorded(sha, ImageType.Primary, "视频内")));
        return offered;
    }

    /// <summary>The chosen pictures as the picker knows them.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Shown(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> chosen) =>
        chosen.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.Select(KeyOf).Distinct().ToList());

    /// <summary>The picker's answer as it is kept and saved.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Kept(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> read) =>
        read.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.Select(k => _addresses.GetValueOrDefault(k) ?? k).ToList());

    private string KeyOf(string address)
    {
        if (!address.Contains(':') || address.StartsWith(LibraryService.FilePrefix, StringComparison.Ordinal) || service.Scrapes.GetImage(address) is not { } known)
            return address;
        // Already a file of the library: nothing to look up when it is saved.
        if (service.Files.Get(known.Sha256) == null)
            _addresses.TryAdd(known.Sha256, address);
        return known.Sha256;
    }

    private ImageCandidate Scraped(ScrapedImage image, string source) => new(KeyOf(image.Url), image.Type, source, async () =>
    {
        // The whole picture is kept; only the preview is small.
        var path = await Task.Run(async () =>
        {
            await service.ScrapedImages.GetAsync(image.Url, ct);
            return service.ScrapedImages.PathOf(image.Url);
        }, ct);
        return await Thumbnails.FromFileAsync(path, PreviewWidth(image.Width, image.Height, image.Type));
    }, image.Width, image.Height, () => service.ScrapedImages.PathOf(image.Url));

    private ImageCandidate Recorded(string sha, ImageType type, string source)
    {
        var size = service.ImageSize(sha);
        return new ImageCandidate(sha, type, source, async () => await Thumbnails.FromFileAsync(service.Images.PathOf(sha), PreviewWidth(size?.Width, size?.Height, type)), size?.Width, size?.Height,
            () => service.Images.PathOf(sha));
    }
}

internal static class SourceNames
{
    public static string Of(LibraryService service, string provider) => service.FindProvider(provider)?.Name ?? provider[(provider.IndexOf(':') + 1)..];

    public static IReadOnlyList<(string Name, ItemScrape Scrape)> With(LibraryService service, IReadOnlyList<ItemScrape> sources) =>
        sources.Select(s => (Of(service, s.Provider), s)).ToList();
}
