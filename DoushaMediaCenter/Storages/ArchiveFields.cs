using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Storages;

/// <summary>
/// The metadata field a library names its archived files after (<see cref="LibraryRecord.ArchiveField"/>). An item without the
/// field goes by "title (year)", as everything does with <see cref="MetaFields.Title"/>.
/// </summary>
public static class ArchiveFields
{
    /// <summary>The name by item id, for <see cref="ArchiveNaming"/>; items named "title (year)" are left out.</summary>
    public static IReadOnlyDictionary<string, string> Names(LibraryStore library, ScrapeStore scrapes) =>
        Names(library.ListLibraries(), library.ListAllItems(), scrapes);

    public static IReadOnlyDictionary<string, string> Names(IReadOnlyList<LibraryRecord> libraries, IReadOnlyList<ItemRecord> items, ScrapeStore scrapes)
    {
        var names = new Dictionary<string, string>();
        var inLibrary = items.ToLookup(i => i.LibraryId);
        foreach (var group in libraries.Where(l => l.Id != LibraryStore.UnsortedId).GroupBy(l => l.ArchiveField))
        {
            if (group.Key == MetaFields.Title || MetaFields.Find(group.Key) is not { } field)
                continue;
            var stored = scrapes.ValuesOf(field.Key);
            foreach (var of in group.Select(l => inLibrary[l.Id].ToList()))
            {
                var byId = of.ToDictionary(i => i.Id);
                var videos = of.Where(i => i.Kind == ItemKind.Video && i.ParentId != null).ToLookup(i => i.ParentId!);
                foreach (var item in of)
                {
                    // Only a 番号 tells the videos of one media apart; with any other field they are numbered.
                    var named = item.IsContainer || item.ParentId == null || field.Key == MetaFields.Number
                        || byId.GetValueOrDefault(item.ParentId) is { ParentId: null, Kind: ItemKind.Collection } && videos[item.ParentId].Count() == 1;
                    if (named && Text(field, stored.GetValueOrDefault(item.Id) ?? MetaFields.Values(item).GetValueOrDefault(field.Key)) is { } text)
                        names[item.Id] = text;
                }
            }
        }
        return names;
    }

    /// <summary>What is directly in a library but has no value for its field: item id → name of the field.</summary>
    public static IReadOnlyDictionary<string, string> Missing(IReadOnlyList<LibraryRecord> libraries, IReadOnlyList<ItemRecord> items, ScrapeStore scrapes)
    {
        var set = libraries.Where(l => l.ArchiveField != MetaFields.Title && l.Id != LibraryStore.UnsortedId && MetaFields.Find(l.ArchiveField) != null)
            .ToDictionary(l => l.Id, l => MetaFields.Find(l.ArchiveField)!.Name);
        if (set.Count == 0)
            return new Dictionary<string, string>();
        var names = Names(libraries, items, scrapes);
        var videos = items.Where(i => i.Kind == ItemKind.Video && i.ParentId != null).ToLookup(i => i.ParentId!);
        // A movie also goes by the field of its video.
        return items.Where(i => i.ParentId == null && set.ContainsKey(i.LibraryId) && !names.ContainsKey(i.Id)
                && !(i.Kind == ItemKind.Collection && videos[i.Id].ToList() is [var only] && names.ContainsKey(only.Id)))
            .ToDictionary(i => i.Id, i => set[i.LibraryId]);
    }

    /// <summary>
    /// What the media directly in a library are shown as (<see cref="LibraryRecord.NameField"/>), by item id; those shown by
    /// their name are left out, also when they lack the field.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Shown(IReadOnlyList<LibraryRecord> libraries, IReadOnlyList<ItemRecord> items, ScrapeStore scrapes)
    {
        var shown = new Dictionary<string, string>();
        var videos = items.Where(i => i.Kind == ItemKind.Video && i.ParentId != null).ToLookup(i => i.ParentId!);
        foreach (var group in libraries.Where(l => l.NameField != MetaFields.Title && l.Id != LibraryStore.UnsortedId).GroupBy(l => l.NameField))
        {
            if (MetaFields.Find(group.Key) is not { } field)
                continue;
            var stored = scrapes.ValuesOf(field.Key);
            string? Of(ItemRecord item) => Text(field, stored.GetValueOrDefault(item.Id) ?? MetaFields.Values(item).GetValueOrDefault(field.Key));
            var ids = group.Select(l => l.Id).ToHashSet();
            foreach (var item in items.Where(i => i.ParentId == null && ids.Contains(i.LibraryId)))
                // A movie also goes by the field of its video.
                if ((Of(item) ?? (item.Kind == ItemKind.Collection && videos[item.Id].ToList() is [var only] ? Of(only) : null)) is { } text)
                    shown[item.Id] = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        return shown;
    }

    /// <summary>The fields to choose from: those the library's own items have, then those of all the others.</summary>
    public static IReadOnlyList<MetaField> Choices(LibraryRecord library, IReadOnlyList<ItemRecord> items, ScrapeStore scrapes)
    {
        var stored = scrapes.FieldsOfItems();
        HashSet<string> Of(IEnumerable<ItemRecord> some) => some.SelectMany(i => stored[i.Id].Concat(MetaFields.Values(i).Keys)).ToHashSet();
        var own = Of(items.Where(i => i.LibraryId == library.Id));
        var all = Of(items);
        all.UnionWith([MetaFields.Title, library.ArchiveField, library.NameField]);
        return MetaFields.All.Where(f => all.Contains(f.Key)).OrderBy(f => own.Contains(f.Key) ? 0 : 1).ToList();
    }

    private static string? Text(MetaField field, string? value) => MetaFields.OfText(field.Kind == MetaKind.People
        ? string.Join(", ", MetaFields.ToPeople(value).Select(p => p.Name)) : MetaFields.Display(field, value));
}
