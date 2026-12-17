namespace DoushaMediaCenter.Scraping;

/// <summary>A value found for a field, with the sources that have it.</summary>
public sealed record FieldChoice(string Value, IReadOnlyList<string> Sources)
{
    public int Count => Sources.Count;
}

/// <summary>Ranks what several sources say about a field: the value most of them have comes first.</summary>
public static class FieldChoices
{
    /// <param name="sources">Name and values of each source, in the order they were chosen; the first of equals is only a suggestion (<see cref="Tie"/>).</param>
    public static IReadOnlyList<FieldChoice> Of(MetaField field, IEnumerable<(string Name, IReadOnlyDictionary<string, string> Values)> sources)
    {
        var having = sources.Where(s => !string.IsNullOrWhiteSpace(s.Values.GetValueOrDefault(field.Key))).ToList();
        if (field.Kind == MetaKind.Urls)
            // Every source has its own page: nothing to choose between.
            return MetaFields.OfList(having.SelectMany(s => MetaFields.ToList(s.Values[field.Key]))) is { } all ? [new FieldChoice(all, having.Select(s => s.Name).ToList())] : [];
        return having.GroupBy(s => Same(field, s.Values[field.Key]))
            .Select(g => new FieldChoice(g.First().Values[field.Key], g.Select(s => s.Name).ToList()))
            // Stable: equal counts keep the order of the sources.
            .OrderByDescending(c => c.Count).ToList();
    }

    /// <summary>
    /// The values between which no majority decides, as one string that is the same whatever the order of the sources;
    /// null when there is nothing for the user to decide.
    /// </summary>
    public static string? Tie(MetaField field, IReadOnlyList<IReadOnlyDictionary<string, string>> sources)
    {
        IEnumerable<string> tied;
        if (field.Kind == MetaKind.Ids)
            // The numbers of all sites are kept: only two for the same site exclude each other.
            tied = sources.SelectMany(s => MetaFields.ToIds(s.GetValueOrDefault(field.Key))).Distinct().GroupBy(p => p.Key).Where(g => g.Count() > 1)
                .SelectMany(g => g).Select(p => $"{p.Key}={p.Value}");
        else
            tied = Of(field, sources.Select(s => ("", s))) is { Count: > 1 } choices && choices[0].Count == choices[1].Count
                ? choices.TakeWhile(c => c.Count == choices[0].Count).Select(c => Same(field, c.Value)) : [];
        var text = string.Join("\u0001", tied.Order(StringComparer.Ordinal));
        return text.Length == 0 ? null : text;
    }

    /// <summary>What two spellings of one value share: case, width, spaces and, for lists, the order do not count.</summary>
    public static string Same(MetaField field, string value)
    {
        IEnumerable<string> parts = field.Kind switch
        {
            MetaKind.List or MetaKind.Urls => MetaFields.ToList(value).Order(StringComparer.OrdinalIgnoreCase),
            MetaKind.People => MetaFields.ToPeople(value).Select(p => $"{p.Name}|{p.Role}|{p.Type}"),
            MetaKind.Ids => MetaFields.ToIds(value).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}={p.Value}"),
            _ => [value],
        };
        return string.Join("\n", parts).Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant().Replace(" ", "").Replace("\r", "");
    }
}
