namespace DoushaMediaCenter.Scraping;

/// <param name="Name">The number, or the title of works without one.</param>
public sealed record HitGroup(string Name, IReadOnlyList<SourceHit> Hits);

/// <summary>Puts the search results of several sources that are the same work together.</summary>
public static class HitGroups
{
    /// <summary>
    /// The works at least two results agree on, by number, else by title; the one with the most results first. A result without
    /// a number belongs to the numbered work of its title.
    /// </summary>
    public static IReadOnlyList<HitGroup> Of(IReadOnlyList<SourceHit> hits)
    {
        var numberOf = hits.Where(h => Number(h) != null).SelectMany(h => Titles(h).Select(t => (Key: (h.Kind, Title: t), Number: Number(h)!)))
            .GroupBy(p => p.Key).Where(g => g.Select(p => p.Number).Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First().Number);
        return hits.GroupBy(h => (h.Kind, Number(h) ?? Titles(h).Select(t => numberOf.GetValueOrDefault((h.Kind, t))).FirstOrDefault(n => n != null) ?? "\n" + Plain(h.Result.Title)))
            .Where(g => g.Count() > 1).OrderByDescending(g => g.Count())
            .Select(g => new HitGroup(g.Select(h => h.Result.Number).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.First().Result.Title, g.ToList())).ToList();
    }

    private static IEnumerable<string> Titles(SourceHit hit) => new[] { hit.Result.OriginalTitle, hit.Result.Title }.Select(Plain).Where(t => t.Length > 0).Distinct();

    /// <summary>"SKY-209", "sky209" and "SKY 209" are one; in numbers without letters - and _ tell sites apart (071319_870).</summary>
    private static string? Number(SourceHit hit)
    {
        var number = Plain(hit.Result.Number);
        return number.Length == 0 ? null : number.Any(char.IsLetter) ? number.Replace("-", "").Replace("_", "") : number;
    }

    private static string Plain(string? text) => string.Concat((text ?? "").Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant().Where(c => !char.IsWhiteSpace(c)));
}
