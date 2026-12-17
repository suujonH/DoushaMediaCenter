using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Scraping;

/// <summary>Actors of the MetaTube server, by "site:id" (<see cref="PersonInfo.Ids"/>["MetaTube"]) or by name.</summary>
public sealed class MetaTubePersonProvider(MetaTubeClient client) : IPersonProvider
{
    public const string Provider = "MetaTube";

    public async Task<PersonRecord?> GetPersonAsync(string id, CancellationToken cancellationToken = default)
    {
        var (site, actorId) = MetaTubeClient.SplitId("", id);
        if (site.Length == 0)
        {
            if ((await client.FindActorAsync(id.Trim(), cancellationToken).ConfigureAwait(false)).Id is not { } found)
                return null;
            (site, actorId) = MetaTubeClient.SplitId("", found);
        }
        var a = await client.GetActorAsync(site, actorId, cancellationToken).ConfigureAwait(false);
        if (a.Str("name") is not { } name)
            return null;
        var key = $"{a.Str("provider") ?? site}:{a.Str("id") ?? actorId}";
        return new PersonRecord(Provider, key, name, a.Str("homepage"), DateTimeOffset.UtcNow, ScrapeJson.Extra(
            ("Biography", a.Str("summary")),
            ("Birthday", MetaFields.OfDate(ScrapeJson.ParseDate(a.Str("birthday")))),
            ("BirthPlace", a.Str("nationality")),
            ("Aliases", MetaFields.OfList(a.Strings("aliases"))),
            ("ImageUrl", a.Strings("images").FirstOrDefault()),
            ("ProviderIds", MetaFields.OfIds(new Dictionary<string, string> { [Provider] = key }))), ScrapeJson.Raw(a));
    }
}
