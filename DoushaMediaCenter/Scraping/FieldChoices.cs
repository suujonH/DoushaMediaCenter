namespace DoushaMediaCenter.Scraping;

/// <summary>A value found for a field, with the sources that have it.</summary>
public sealed record FieldChoice(string Value, IReadOnlyList<string> Sources)
{
    public int Count => Sources.Count;
}

/// <summary>Ranks what several sources say about a field: the value most of them have comes first.</summary>
public static class FieldChoices
{
    /// <param name="sources">Name and values of each source, in the user's order, which decides between equals.</param>
    public static IReadOnlyList<FieldChoice> Of(MetaField field, IEnumerable<(string Name, IReadOnlyDictionary<string, string> Values)> sources) =>
        sources.Where(s => !string.IsNullOrWhiteSpace(s.Values.GetValueOrDefault(field.Key)))
            .GroupBy(s => Same(field, s.Values[field.Key]))
            .Select(g => new FieldChoice(g.First().Values[field.Key], g.Select(s => s.Name).ToList()))
            // Stable: equal counts keep the order of the sources.
            .OrderByDescending(c => c.Count).ToList();

    /// <summary>What two spellings of one value share: case, width, spaces and, for lists, the order do not count.</summary>
    public static string Same(MetaField field, string value)
    {
        IEnumerable<string> parts = field.Kind switch
        {
            MetaKind.List => MetaFields.ToList(value).Order(StringComparer.OrdinalIgnoreCase),
            MetaKind.People => MetaFields.ToPeople(value).Select(p => $"{p.Name}|{p.Role}|{p.Type}"),
            MetaKind.Ids => MetaFields.ToIds(value).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}={p.Value}"),
            _ => [value],
        };
        return string.Join("\n", parts).Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant().Replace(" ", "").Replace("\r", "");
    }
}
