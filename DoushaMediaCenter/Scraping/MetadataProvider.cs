using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Scraping;

/// <summary>What a provider returns: a single work (movie, video) or a series with seasons and episodes.</summary>
public enum ScrapeKind
{
    Movie,
    Series,
}

/// <summary>One search hit, enough to show poster, title and year in a list.</summary>
/// <param name="Url">Its page on the site.</param>
/// <param name="Number">番号.</param>
public sealed record ScrapeSearchResult(string Id, string Title, int? Year, string? PosterUrl, string? OriginalTitle = null,
    string? Overview = null, string? Url = null, string? Number = null);

public sealed record ScrapedImage(ImageType Type, string Url, int? Width = null, int? Height = null, string? Language = null);

/// <summary>
/// Normalized metadata of one work, season or episode. Ratings are 0–10. Image URLs are absolute and fetched without
/// extra headers.
/// </summary>
/// <param name="Extra">Further values by <see cref="MetaField.Key"/>.</param>
/// <param name="Url">The work's page on the site.</param>
/// <param name="Raw">The complete answer as JSON.</param>
public sealed record ScrapedMetadata(
    string Id,
    string Title,
    string? OriginalTitle = null,
    string? Overview = null,
    int? Year = null,
    DateOnly? PremiereDate = null,
    string? OfficialRating = null,
    double? CommunityRating = null,
    IReadOnlyList<string>? Genres = null,
    IReadOnlyList<string>? Studios = null,
    IReadOnlyList<PersonInfo>? People = null,
    IReadOnlyDictionary<string, string>? ProviderIds = null,
    IReadOnlyList<ScrapedImage>? Images = null,
    IReadOnlyList<ScrapedSeason>? Seasons = null,
    IReadOnlyDictionary<string, string>? Extra = null,
    string? Url = null,
    string? Raw = null)
{
    public IReadOnlyList<string> GenreList => Genres ?? [];
    public IReadOnlyList<string> StudioList => Studios ?? [];
    public IReadOnlyList<PersonInfo> PeopleList => People ?? [];
    public IReadOnlyDictionary<string, string> ProviderIdMap => ProviderIds ?? new Dictionary<string, string>();
    public IReadOnlyList<ScrapedImage> ImageList => Images ?? [];
}

public sealed record ScrapedSeason(int Number, ScrapedMetadata Metadata, IReadOnlyList<ScrapedEpisode> Episodes);

public sealed record ScrapedEpisode(int Season, int Number, ScrapedMetadata Metadata);

/// <summary>A metadata source (TMDb movies, TMDb series, one MetaTube provider, manual entry).</summary>
public interface IMetadataProvider
{
    /// <summary>Stable key, e.g. "TmdbMovie", "TmdbSeries", "MetaTube:FANZA", "Manual".</summary>
    string Key { get; }

    /// <summary>Display name, e.g. "TMDb 电影".</summary>
    string Name { get; }

    ScrapeKind Kind { get; }

    Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default);

    /// <summary>Full metadata; for a series including all seasons and their episodes.</summary>
    Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>A site that describes people. The ids are those in <see cref="PersonInfo.Ids"/> under the record's Provider.</summary>
public interface IPersonProvider
{
    /// <summary>
    /// Null when the site does not know the person. Values: Biography, Birthday, Deathday, BirthPlace, Aliases, Gender, ImageUrl,
    /// Homepage, ProviderIds, Profession; in the form of <see cref="MetaFields"/>.
    /// </summary>
    Task<PersonRecord?> GetPersonAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>"手动": no remote source; search finds nothing and an id gives empty metadata to fill in.</summary>
public sealed class ManualProvider : IMetadataProvider
{
    public const string ProviderKey = "Manual";

    public string Key => ProviderKey;
    public string Name => "手动";
    public ScrapeKind Kind => ScrapeKind.Movie;

    public Task<IReadOnlyList<ScrapeSearchResult>> SearchAsync(string query, int? year, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ScrapeSearchResult>>([]);

    public Task<ScrapedMetadata> GetByIdAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ScrapedMetadata(id, id));
}
