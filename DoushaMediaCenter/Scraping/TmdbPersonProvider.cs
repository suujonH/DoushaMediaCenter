using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Scraping;

/// <summary>People on TMDb, by the id in <see cref="PersonInfo.Ids"/>["Tmdb"].</summary>
public sealed class TmdbPersonProvider(TmdbClient client) : IPersonProvider
{
    public const string Provider = "Tmdb";

    public async Task<PersonRecord?> GetPersonAsync(string id, CancellationToken cancellationToken = default)
    {
        id = TmdbClient.ParseId(id);
        var p = await client.GetAsync($"/person/{id}",
            [("language", client.Language), ("append_to_response", "external_ids,images,translations")], cancellationToken, missingOk: true).ConfigureAwait(false);
        if (p.Str("name") is not { } name)
            return null;
        id = p.Str("id") ?? id;
        return new PersonRecord(Provider, id, name, $"{TmdbClient.SiteUrl}/person/{id}", DateTimeOffset.UtcNow, ScrapeJson.Extra(
            ("Biography", p.Str("biography")),
            ("Birthday", MetaFields.OfDate(ScrapeJson.ParseDate(p.Str("birthday")))),
            ("Deathday", MetaFields.OfDate(ScrapeJson.ParseDate(p.Str("deathday")))),
            ("BirthPlace", p.Str("place_of_birth")),
            ("Aliases", MetaFields.OfList(p.Strings("also_known_as"))),
            ("Gender", p.Int("gender") switch { 1 => "Female", 2 => "Male", 3 => "NonBinary", _ => null }),
            ("ImageUrl", client.ImageUrl(p.Str("profile_path"))),
            ("Homepage", p.Str("homepage")),
            ("ProviderIds", MetaFields.OfIds(TmdbClient.Ids(id, p))),
            ("Profession", p.Str("known_for_department"))), ScrapeJson.Raw(p));
    }
}
