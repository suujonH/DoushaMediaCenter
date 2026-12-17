using System.Collections.Concurrent;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>
/// The pictures an item can have, for <see cref="ImagePicker"/>: one downloaded already goes by its hash, so the same file of
/// two sources is one; what is saved goes by its address again (<see cref="LibraryService.SetImagesAsync"/>).
/// </summary>
internal sealed class ItemPictures(LibraryService service, CancellationToken ct)
{
    private const string TmdbOriginal = "/t/p/original/";

    private readonly ConcurrentDictionary<string, string> _addresses = [];

    /// <param name="itemId">The item, when there is one: its own pictures are offered, too.</param>
    /// <param name="videoSha">Offers the pictures in this video.</param>
    /// <param name="extras">The user's uploads are not offered again.</param>
    public IReadOnlyList<ImageCandidate> Offer(IReadOnlyList<ItemScrape> sources, string? itemId, string? videoSha, ImageExtras? extras = null)
    {
        var offered = sources.SelectMany(source => source.Images.DistinctBy(i => (i.Type, i.Url))
            .Select(i => new ImageCandidate(KeyOf(i.Url), i.Type, SourceNames.Of(service, source.Provider), i.Width, i.Height, i.Language))).ToList();
        if (videoSha != null)
            offered.AddRange(service.PicturesIn(videoSha).Select(sha => Recorded(sha, ImageType.Primary, "视频内")));
        if (itemId != null)
        {
            // From a source that is gone, or made from the video.
            var known = offered.Select(o => o.Key).Concat(extras?.Uploads.Values.SelectMany(u => u) ?? []).ToHashSet();
            offered.AddRange(service.Store.ListImages(itemId).Where(i => !known.Contains(i.Sha256)).Select(i => Recorded(i.Sha256, i.Type, "当前")));
        }
        return offered;
    }

    /// <summary>The chosen pictures as the picker knows them.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Shown(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> chosen) =>
        chosen.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.Select(KeyOf).Distinct().ToList());

    public ImageExtras Shown(ImageExtras extras) => extras.Map(KeyOf);

    /// <summary>The picker's answer as it is kept and saved.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Kept(IReadOnlyDictionary<ImageType, IReadOnlyList<string>> read) =>
        read.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.Select(AddressOf).ToList());

    public ImageExtras Kept(ImageExtras extras) => extras.Map(AddressOf);

    private string AddressOf(string key) => _addresses.GetValueOrDefault(key) ?? key;

    private string KeyOf(string address)
    {
        if (!IsWeb(address) || service.Scrapes.GetImage(address) is not { } known)
            return address;
        // Already a file of the library: nothing to look up when it is saved.
        if (service.Files.Get(known.Sha256) == null)
            _addresses.TryAdd(known.Sha256, address);
        return known.Sha256;
    }

    private static bool IsWeb(string key) => key.Contains(':') && !key.StartsWith(LibraryService.FilePrefix, StringComparison.Ordinal);

    /// <summary>The file of a picture of the picker, downloaded if needed.</summary>
    public Task<string?> FileAsync(string key) => Task.Run(async () =>
    {
        if (key.StartsWith(LibraryService.FilePrefix, StringComparison.Ordinal))
            return key[LibraryService.FilePrefix.Length..];
        var address = AddressOf(key);
        if (!IsWeb(address))
            return service.Images.PathOf(key);
        await service.ScrapedImages.GetAsync(address, ct);
        return service.ScrapedImages.PathOf(address);
    }, ct);

    /// <summary>
    /// TMDb has hundreds of pictures per film in full size, but each in small sizes, too. Null when there is none, or when the
    /// picture is here already.
    /// </summary>
    public Task<SmallPicture?> SmallAsync(string key, ImageType type) => Task.Run(async () =>
    {
        var address = AddressOf(key);
        if (!IsWeb(address) || !address.Contains(TmdbOriginal, StringComparison.Ordinal) || service.ScrapedImages.PathOf(address) != null)
            return null;
        try
        {
            var length = service.Images.LengthAsync(address, ct);
            var bytes = service.Images.FetchAsync(address.Replace(TmdbOriginal, type == ImageType.Primary ? "/t/p/w342/" : "/t/p/w300/"), ct);
            await Task.WhenAll(length, bytes);
            return new SmallPicture(await bytes, await length);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }, ct);

    private ImageCandidate Recorded(string sha, ImageType type, string source)
    {
        var size = service.ImageSize(sha);
        return new ImageCandidate(sha, type, source, size?.Width, size?.Height);
    }
}

internal static class SourceNames
{
    public static string Of(LibraryService service, string provider) => service.FindProvider(provider)?.Name ?? provider[(provider.IndexOf(':') + 1)..];

    public static IReadOnlyList<(string Name, ItemScrape Scrape)> With(LibraryService service, IReadOnlyList<ItemScrape> sources) =>
        sources.Select(s => (Of(service, s.Provider), s)).ToList();
}
