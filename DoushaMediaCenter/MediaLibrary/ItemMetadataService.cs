using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>
/// An item's fields: which value of which source each one has, and asking the sources again. The item's own row always
/// has the values of its fields.
/// </summary>
public sealed class ItemMetadataService(LibraryService service)
{
    private const int PeopleAtOnce = 4, PeopleFailures = 5;

    /// <summary>
    /// The value of each field: typed or emptied ones and removed fields stay as they are; the rest get what most sources say. A
    /// value the user chose against the majority keeps following its source as long as that one has the field. Without
    /// a source the item's own value is used.
    /// </summary>
    /// <param name="existing">The fields so far, stored or being edited.</param>
    /// <param name="item">The item the fields are for; null while it is not created.</param>
    public IReadOnlyDictionary<string, ItemFieldRecord> Defaults(MetaLevel level, IReadOnlyList<ItemScrape> sources,
        IReadOnlyDictionary<string, ItemFieldRecord>? existing, ItemRecord? item)
    {
        var stored = item == null ? new Dictionary<string, ItemFieldRecord>() : service.Scrapes.ListFields(item.Id);
        var before = item == null ? [] : service.Scrapes.ListScrapes(item.Id);
        var row = item == null ? [] : RowValues(item);
        // What the row would be had nobody else (the MCP, a rename) changed it since the fields were saved.
        var saved = item == null || stored.Count == 0 ? null : RowValues(Write(item, stored));
        // Records of fields the level does not have are not ours to judge.
        var fields = (existing?.Values ?? []).Where(f => MetaFields.Find(f.Field) is not { } known || (known.Levels & level) == 0).ToDictionary(f => f.Field);
        foreach (var field in MetaFields.For(level))
        {
            var key = field.Key;
            var old = existing?.GetValueOrDefault(key);
            var own = row.GetValueOrDefault(key);
            var hints = old?.Hints ?? true;
            var asStored = old == stored.GetValueOrDefault(key);
            if (saved != null && asStored && !Same(field, own, saved.GetValueOrDefault(key)))
                fields[key] = new ItemFieldRecord(key, own, ScrapeStore.Manual, Hints: hints);
            else if (old is { Removed: true } or { Source: ScrapeStore.Manual })
                fields[key] = old;
            else if (old != null && field.Kind != MetaKind.Urls && Chosen(field, old, asStored ? before : null, sources) is { } value)
                fields[key] = old with { Value = value };
            else if (Default(field, sources) is { } most)
                fields[key] = new ItemFieldRecord(key, most.Value, most.Source, Hints: hints);
            else if (own != null && old?.Source == null)
                // An item whose sources had no name got a makeshift one, which a source's may replace later.
                fields[key] = new ItemFieldRecord(key, own, stored.Count > 0 && key == MetaFields.Title ? null : ScrapeStore.Manual, Hints: hints);
        }
        return fields;
    }

    /// <summary>The current value of the source the user chose for the field; null if the field just had the default.</summary>
    /// <param name="before">The sources the stored field was chosen from; null when the field is not stored.</param>
    private static string? Chosen(MetaField field, ItemFieldRecord old, IReadOnlyList<ItemScrape>? before, IReadOnlyList<ItemScrape> sources)
    {
        var now = sources.FirstOrDefault(s => s.SourceKey == old.Source)?.Values.GetValueOrDefault(field.Key);
        if (string.IsNullOrWhiteSpace(now))
            return null;
        var chosen = before != null && Default(field, before) is { } was ? !Same(field, was.Value, old.Value) : Same(field, now, old.Value);
        return chosen ? now : null;
    }

    private static (string Value, string Source)? Default(MetaField field, IReadOnlyList<ItemScrape> sources)
    {
        if (field.Kind != MetaKind.Ids)
            return FieldChoices.Of(field, sources.Select(s => (s.SourceKey, s.Values))) is [var most, ..] ? (most.Value, most.Sources[0]) : null;
        // Every site has its own number for the work: all of them are kept, not the one most agree on.
        var ids = new Dictionary<string, string>();
        string? first = null;
        foreach (var source in sources)
        {
            foreach (var (site, id) in MetaFields.ToIds(source.Values.GetValueOrDefault(field.Key)))
            {
                ids.TryAdd(site, id);
                first ??= source.SourceKey;
            }
        }
        return first == null ? null : (MetaFields.OfIds(ids)!, first);
    }

    private static bool Same(MetaField field, string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)
            ? string.IsNullOrWhiteSpace(a) == string.IsNullOrWhiteSpace(b)
            : FieldChoices.Same(field, a) == FieldChoices.Same(field, b);

    /// <summary>The fields of a new item made from <paramref name="metadata"/>: its values, completed by the sources.</summary>
    internal IReadOnlyDictionary<string, ItemFieldRecord> FieldsOf(MetaLevel level, IReadOnlyList<ItemScrape> sources, ScrapedMetadata? metadata)
    {
        var fields = Defaults(level, sources, null, null).ToDictionary();
        if (metadata == null)
            return fields;
        foreach (var (key, value) in MetaFields.Values(metadata))
        {
            var current = fields.GetValueOrDefault(key)?.Value;
            if (MetaFields.Find(key) is not { } field || (field.Levels & level) == 0 || Same(field, current, value))
                continue;
            if (field.Kind == MetaKind.Urls && current != null)
                continue;
            if (field.Kind == MetaKind.Ids && MetaFields.ToIds(current) is var all && MetaFields.ToIds(value).All(p => all.GetValueOrDefault(p.Key) == p.Value))
                continue;
            var source = sources.FirstOrDefault(s => Same(field, s.Values.GetValueOrDefault(key), value));
            fields[key] = new ItemFieldRecord(key, value, source?.SourceKey ?? ScrapeStore.Manual);
        }
        return fields;
    }

    /// <summary>Records the sources and fields and writes the fields to the item. The people's details follow in the background.</summary>
    public void Save(string itemId, IReadOnlyList<ItemScrape> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields)
    {
        var item = service.Store.GetItem(itemId) ?? throw new InvalidOperationException("项目不存在");
        service.Scrapes.SetScrapes(itemId, sources);
        service.Scrapes.SetFields(itemId, fields.Values);
        var written = Write(item, fields);
        if (written.Number != item.Number)
            service.Store.SetNumber(itemId, written.Number);
        service.Store.UpdateItem(written);
        service.QueuePeople(sources);
    }

    private static ItemRecord Write(ItemRecord item, IReadOnlyDictionary<string, ItemFieldRecord> fields)
    {
        var values = fields.Values.Where(f => f is { Removed: false, Value: not null }).ToDictionary(f => f.Field, f => f.Value!);
        var written = MetaFields.Apply(item, values);
        // A year taken out does not come back from the premiere.
        if (fields.ContainsKey(MetaFields.Year) && !values.ContainsKey(MetaFields.Year))
            written = written with { Year = null };
        return item.Kind == ItemKind.Session && MetaFields.ToNumber(values.GetValueOrDefault(MetaFields.SeasonNumber)) is { } number
            ? written with { Number = (int)number } : written;
    }

    private static Dictionary<string, string> RowValues(ItemRecord item)
    {
        var values = MetaFields.Values(item);
        if (item is { Kind: ItemKind.Session, Number: { } number })
            values[MetaFields.SeasonNumber] = MetaFields.OfNumber(number)!;
        return values;
    }

    /// <summary>
    /// 更新元数据: asks the recorded sources again and updates the fields that follow them. A source that fails keeps what
    /// it said before. Returns one line per failure.
    /// </summary>
    public async Task<IReadOnlyList<string>> RefreshAsync(string itemId, IProgress<string>? progress, CancellationToken ct)
    {
        var sources = service.Scrapes.ListScrapes(itemId);
        if (sources.Count == 0)
            return ["没有记录来源"];
        var searcher = new ScrapeSearcher(service);
        // A season or episode is asked for through its series.
        var works = sources.Select(s => (s.Provider, ScrapeSearcher.SplitPart(s.ProviderId).Id)).Distinct().ToList();
        var fetched = (await Task.WhenAll(works.Select(async w => (Work: w, Result: await searcher.FetchOneAsync(w.Provider, w.Id, progress, ct)))))
            .ToDictionary(r => r.Work, r => r.Result);
        var failures = fetched.Values.Select(r => r.Failure).OfType<string>().ToList();
        var updated = new Dictionary<string, ItemScrape>();
        foreach (var old in sources)
        {
            var (id, season, episode) = ScrapeSearcher.SplitPart(old.ProviderId);
            if (fetched[(old.Provider, id)].Source is not { } source)
                continue;
            var part = season == null ? source.Scrape
                : episode == null ? ScrapeSearcher.SeasonOf(source, season.Value)
                : ScrapeSearcher.EpisodeOf(source, season.Value, episode.Value);
            if (part == null)
                failures.Add($"{service.FindProvider(old.Provider)?.Name ?? old.Provider}（{id}）：没有第 {season} 季" + (episode == null ? "" : $"第 {episode} 集"));
            else
                // The fields refer to the source by its recorded name.
                updated[old.SourceKey] = part with { Provider = old.Provider, ProviderId = old.ProviderId };
        }
        ct.ThrowIfCancellationRequested();
        // Read again: the item may have been edited, or deleted, meanwhile.
        if (updated.Count == 0 || service.Store.GetItem(itemId) is not { } item)
            return failures;
        sources = service.Scrapes.ListScrapes(itemId).Select(s => updated.GetValueOrDefault(s.SourceKey) ?? s).ToList();
        Save(itemId, sources, Defaults(MetaFields.LevelOf(item.Kind), sources, service.Scrapes.ListFields(itemId), item));
        return failures;
    }

    /// <summary>Gets the people of the sources that are not recorded yet. Best effort: failures are only logged.</summary>
    public async Task SavePeopleAsync(IReadOnlyList<ItemScrape> sources, CancellationToken ct)
    {
        var people = sources.SelectMany(s => MetaFields.ToPeople(s.Values.GetValueOrDefault(MetaFields.People)))
            .SelectMany(p => p.Ids ?? new Dictionary<string, string>()).Select(p => (Site: p.Key, Id: p.Value))
            .Where(p => service.PersonProviders.ContainsKey(p.Site)).Distinct().ToList();
        var failed = 0;
        await Parallel.ForEachAsync(people, new ParallelOptions { MaxDegreeOfParallelism = PeopleAtOnce, CancellationToken = ct }, async (p, token) =>
        {
            // The site is down or refuses: the rest would only wait for it.
            if (Volatile.Read(ref failed) >= PeopleFailures)
                return;
            try
            {
                if (service.Scrapes.GetPerson(p.Site, p.Id) == null && await service.PersonProviders[p.Site].GetPersonAsync(p.Id, token) is { } person)
                    service.Scrapes.PutPerson(person with { Provider = p.Site, ProviderId = p.Id });
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                Log.Warning("Scrape", $"Person {p.Site} {p.Id} not loaded: {e.Message}");
            }
        });
    }
}
