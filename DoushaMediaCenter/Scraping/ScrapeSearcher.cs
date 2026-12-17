using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Scraping;

/// <param name="Provider">Key of the provider that has it (<see cref="IMetadataProvider.Key"/>).</param>
/// <param name="PosterPath">The downloaded poster; null without one.</param>
public sealed record SourceHit(string Provider, string ProviderName, ScrapeKind Kind, ScrapeSearchResult Result, string? PosterPath);

/// <param name="Failures">One line per source that could not be asked.</param>
public sealed record SearchOutcome(IReadOnlyList<SourceHit> Hits, IReadOnlyList<string> Failures);

/// <param name="Scrape">What is recorded with the item.</param>
public sealed record FetchedSource(ItemScrape Scrape, ScrapedMetadata Metadata);

/// <summary>Asks several sources at once. One that fails is named in the failures and does not stop the others.</summary>
public sealed partial class ScrapeSearcher(LibraryService service)
{
    private const string MetaTubePrefix = "MetaTube:";
    private const int PosterDownloads = 8;

    [GeneratedRegex(@"^(.+)/S(\d+)(?:E(\d+))?$")]
    private static partial Regex PartId();

    /// <summary>
    /// Searches TMDb (movies and series) and the MetaTube sites; returns when all are done or failed and the posters are
    /// there or failed. What a source answered is kept while the app runs; a failed source is asked again.
    /// </summary>
    public async Task<SearchOutcome> SearchAsync(string query, bool tmdb, bool metaTube, IProgress<string>? progress, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0)
            return new SearchOutcome([], []);
        using var gate = new SemaphoreSlim(PosterDownloads);
        var sources = new List<Task<SearchOutcome>>();
        if (tmdb)
            sources.AddRange(service.Providers.Where(p => !IsMetaTube(p.Key)).Select(p => AskProviderAsync(p, query, gate, progress, ct)));
        if (metaTube)
            sources.Add(SearchMetaTubeAsync(query, gate, progress, ct));
        var found = await Task.WhenAll(sources);
        return new SearchOutcome(found.SelectMany(o => o.Hits).DistinctBy(h => (h.Provider, h.Result.Id)).ToList(), found.SelectMany(o => o.Failures).ToList());
    }

    private async Task<SearchOutcome> SearchMetaTubeAsync(string query, SemaphoreSlim gate, IProgress<string>? progress, CancellationToken ct)
    {
        if (service.SearchAllMetaTube is { } searchAll)
        {
            return await AskAsync("MetaTube", "MetaTube", query, async () =>
            {
                var wanted = service.Settings.MetaTubeProviders;
                return (await searchAll(query, ct)).Where(r => wanted.Count == 0 || wanted.Contains(r.Site, StringComparer.OrdinalIgnoreCase))
                    .Select(r => MetaTubeHit(r.Site, r.Result)).ToList();
            }, gate, progress, ct);
        }
        var sites = (await service.LoadProvidersAsync(ct)).Where(p => IsMetaTube(p.Key)).ToList();
        if (sites.Count == 0)
            return new SearchOutcome([], ["MetaTube：没有可用的站点"]);
        var found = await Task.WhenAll(sites.Select(p => AskProviderAsync(p, query, gate, progress, ct)));
        return new SearchOutcome(found.SelectMany(o => o.Hits).ToList(), found.SelectMany(o => o.Failures).ToList());
    }

    private Task<SearchOutcome> AskProviderAsync(IMetadataProvider provider, string query, SemaphoreSlim gate, IProgress<string>? progress, CancellationToken ct) =>
        AskAsync(provider.Key, provider.Name, query, async () => (await provider.SearchAsync(query, null, ct))
            .Select(r => IsMetaTube(provider.Key) ? MetaTubeHit(provider.Key[MetaTubePrefix.Length..], r)
                : new SourceHit(provider.Key, provider.Name, provider.Kind, r, null)).ToList(), gate, progress, ct);

    private async Task<SearchOutcome> AskAsync(string key, string name, string query, Func<Task<List<SourceHit>>> search, SemaphoreSlim gate,
        IProgress<string>? progress, CancellationToken ct)
    {
        var cacheKey = (key, query.ToLowerInvariant(), service.Settings.EffectiveLanguage);
        if (!service.SearchResults.TryGetValue(cacheKey, out var hits))
        {
            progress?.Report($"正在搜索 {name}…");
            try
            {
                hits = await Task.Run(search, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Warning("Scrape", $"Search on {key} failed: {e.Message}");
                return new SearchOutcome([], [$"{name}：{Reason(e)}"]);
            }
            service.SearchResults[cacheKey] = hits;
        }
        if (hits.Count > 0)
            progress?.Report($"{name}：{hits.Count} 个结果，下载封面…");
        return new SearchOutcome(await Task.WhenAll(hits.Select(h => AddPosterAsync(h, gate, ct))), []);
    }

    private async Task<SourceHit> AddPosterAsync(SourceHit hit, SemaphoreSlim gate, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(hit.Result.PosterUrl))
            return hit;
        await gate.WaitAsync(ct);
        try
        {
            await Task.Run(() => service.ScrapedImages.GetAsync(hit.Result.PosterUrl, ct), ct);
            return hit with { PosterPath = service.ScrapedImages.PathOf(hit.Result.PosterUrl) };
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Debug("Scrape", $"Poster {hit.Result.PosterUrl} not loaded: {e.Message}");
            return hit;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Gets everything the chosen sources have, in the given order.</summary>
    public async Task<(IReadOnlyList<FetchedSource> Sources, IReadOnlyList<string> Failures)> FetchAsync(
        IReadOnlyList<(string Provider, string Id)> sources, IProgress<string>? progress, CancellationToken ct)
    {
        var fetched = await Task.WhenAll(sources.Distinct().Select(s => FetchOneAsync(s.Provider, s.Id, progress, ct)));
        return (fetched.Select(f => f.Source).OfType<FetchedSource>().DistinctBy(s => s.Scrape.SourceKey).ToList(),
            fetched.Select(f => f.Failure).OfType<string>().ToList());
    }

    internal async Task<(FetchedSource? Source, string? Failure)> FetchOneAsync(string key, string id, IProgress<string>? progress, CancellationToken ct)
    {
        if (service.FindProvider(key) is not { } provider)
            return (null, $"{key}：未知的来源");
        progress?.Report($"正在从 {provider.Name} 获取…");
        try
        {
            return (ToSource(key, await Task.Run(() => provider.GetByIdAsync(id, ct), ct)), null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log.Warning("Scrape", $"{key} {id} failed: {e.Message}");
            return (null, $"{provider.Name}（{id}）：{Reason(e)}");
        }
    }

    /// <summary>The answer as it is recorded. MetaTube may have answered from another site than the one asked.</summary>
    internal static FetchedSource ToSource(string providerKey, ScrapedMetadata metadata)
    {
        var id = metadata.Id;
        if (IsMetaTube(providerKey))
        {
            var (site, plain) = MetaTubeClient.SplitId(providerKey[MetaTubePrefix.Length..], id);
            (providerKey, id) = (MetaTubePrefix + site, plain);
        }
        return new FetchedSource(ToScrape(providerKey, id, metadata, DateTimeOffset.UtcNow, null, null), metadata);
    }

    /// <summary>The source record of one season of a series ("1399/S1"); null if the source does not have it.</summary>
    public static ItemScrape? SeasonOf(FetchedSource series, int season) =>
        series.Metadata.Seasons?.FirstOrDefault(s => s.Number == season) is { } found
            ? ToScrape(series.Scrape.Provider, $"{series.Scrape.ProviderId}/S{season}", found.Metadata, series.Scrape.FetchedAt, season, null)
            : null;

    /// <summary>The source record of one episode of a series ("1399/S1E2"); null if the source does not have it.</summary>
    public static ItemScrape? EpisodeOf(FetchedSource series, int season, int episode) =>
        series.Metadata.Seasons?.FirstOrDefault(s => s.Number == season)?.Episodes.FirstOrDefault(e => e.Number == episode) is { } found
            ? ToScrape(series.Scrape.Provider, $"{series.Scrape.ProviderId}/S{season}E{episode}", found.Metadata, series.Scrape.FetchedAt, season, episode)
            : null;

    /// <summary>The work to ask for, and which part of it the id means.</summary>
    internal static (string Id, int? Season, int? Episode) SplitPart(string providerId) =>
        PartId().Match(providerId) is { Success: true } m
            ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : null)
            : (providerId, null, null);

    private static ItemScrape ToScrape(string provider, string id, ScrapedMetadata metadata, DateTimeOffset at, int? season, int? episode)
    {
        var values = MetaFields.Values(metadata);
        if (season != null)
            values.TryAdd(MetaFields.SeasonNumber, MetaFields.OfNumber(season)!);
        if (episode != null)
            values.TryAdd(MetaFields.EpisodeNumber, MetaFields.OfNumber(episode)!);
        return new ItemScrape(provider, id, metadata.Url, at, values, metadata.ImageList, metadata.Raw);
    }

    private static bool IsMetaTube(string key) => key.StartsWith(MetaTubePrefix, StringComparison.Ordinal);

    private static SourceHit MetaTubeHit(string site, ScrapeSearchResult result)
    {
        var (actual, id) = MetaTubeClient.SplitId(site, result.Id);
        return new SourceHit(MetaTubePrefix + actual, "MetaTube " + actual, ScrapeKind.Movie, result with { Id = id }, null);
    }

    private static string Reason(Exception e) => e is OperationCanceledException ? "超时" : e.Message;
}
