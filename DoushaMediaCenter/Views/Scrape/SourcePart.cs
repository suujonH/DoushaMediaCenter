using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>Which part of a series a group or video of the library is, and what a source has for it.</summary>
internal static class SourcePart
{
    /// <summary>Season and episode of the item: as its fields say, else its recorded sources, its group and its name.</summary>
    /// <param name="fields">As edited now.</param>
    public static (int? Season, int? Episode) Of(LibraryStore store, ItemRecord item, IReadOnlyList<ItemScrape> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields)
    {
        int? Field(string key) => (int?)MetaFields.ToNumber(fields.GetValueOrDefault(key)?.Value);
        var parts = sources.Select(s => ScrapeSearcher.SplitPart(s.ProviderId)).Where(p => p.Season != null).ToList();
        var season = Field(MetaFields.SeasonNumber) ?? parts.Select(p => p.Season).FirstOrDefault();
        if (item.Kind == ItemKind.Session)
            return (season ?? item.Number ?? MediaNameParser.Parse(item.Name + ".mkv").Season, null);
        var parsed = MediaNameParser.Parse(item.Name + ".mkv");
        season ??= (item.ParentId == null ? null : store.GetItem(item.ParentId)?.Number) ?? parsed.Season;
        return (season, Field(MetaFields.EpisodeNumber) ?? parts.Select(p => p.Episode).FirstOrDefault(e => e != null) ?? parsed.Episode);
    }

    /// <summary>What the source says about the item: a season or episode of a series, else the whole work. Null when the series does not have it.</summary>
    public static ItemScrape? For(FetchedSource source, ItemKind kind, int? season, int? episode) =>
        source.Metadata.Seasons == null || kind == ItemKind.Collection ? source.Scrape
        : kind == ItemKind.Session ? season is { } s ? ScrapeSearcher.SeasonOf(source, s) : null
        : season is { } of && episode is { } e ? ScrapeSearcher.EpisodeOf(source, of, e) : null;
}
