using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views.Metadata;

/// <summary>One field of the form: its value, where that came from, and what every source says about it.</summary>
internal sealed class FormField
{
    private readonly IReadOnlyList<(string Key, string Value)> _sources;

    // The value last loaded or taken from a source: text that shows the same is that value, with all the text leaves out.
    private ItemFieldRecord _picked;

    public FormField(MetaField field, IReadOnlyList<(string Name, ItemScrape Scrape)> sources, ItemFieldRecord? stored)
    {
        Field = field;
        Choices = FieldChoices.Of(field, sources.Select(s => (s.Name, s.Scrape.Values)));
        _sources = sources.Where(s => !string.IsNullOrWhiteSpace(s.Scrape.Values.GetValueOrDefault(field.Key)))
            .Select(s => (s.Scrape.SourceKey, s.Scrape.Values[field.Key])).ToList();
        Tie = FieldChoices.Tie(field, sources.Select(s => s.Scrape.Values).ToList());
        Hints = stored?.Hints ?? true;
        if (stored is { Value: not null })
            _picked = stored with { Source = stored.Source ?? SourceOf(stored.Value) };
        // Emptied by hand: it stays empty.
        else if (stored is { Source: ScrapeStore.Manual, Removed: false })
            _picked = stored;
        else
            _picked = new ItemFieldRecord(field.Key, Choices.FirstOrDefault()?.Value, Choices.Count > 0 ? SourceOf(Choices[0].Value) : null);
        (Value, Source) = (_picked.Value, _picked.Source);
    }

    public MetaField Field { get; }

    /// <summary>By count, the most frequent first.</summary>
    public IReadOnlyList<FieldChoice> Choices { get; }

    /// <summary>The values between which the user has to decide; null when most sources agree.</summary>
    public string? Tie { get; }

    public string? Value { get; private set; }

    public string? Source { get; private set; }

    public bool Hints { get; init; }

    public string Text => MetaFields.Display(Field, Value);

    public bool IsMultiline => Field.Kind is MetaKind.LongText or MetaKind.People;

    /// <summary>The choice that is the current value.</summary>
    public FieldChoice? Current => Value is { } value ? Choices.FirstOrDefault(c => Same(c.Value, value)) : null;

    /// <summary>What other sources say instead, shown beside the value.</summary>
    public IReadOnlyList<FieldChoice> Others => !Hints ? [] : Choices.Where(c => Value is not { } value || !Same(c.Value, value)).ToList();

    /// <summary>Nothing else was found: every source that has the field says the current value.</summary>
    public bool Agreed => Hints && Choices.Count == 1 && Current != null;

    /// <summary>Takes what was typed; false when it is not valid for the field, which then keeps its value.</summary>
    public bool SetText(string? text)
    {
        text = (text ?? "").Replace("\r", "").Trim();
        if (text.Length == 0)
        {
            (Value, Source) = (null, ScrapeStore.Manual);
            return true;
        }
        if (text == Shown(_picked.Value))
        {
            (Value, Source) = (_picked.Value, _picked.Source);
            return true;
        }
        var known = Field.Kind != MetaKind.People ? [] : MetaFields.ToPeople(_picked.Value).Concat(_sources.SelectMany(s => MetaFields.ToPeople(s.Value)));
        if (MetaFields.Parse(Field, text, known) is not { } parsed)
            return false;
        var source = _sources.FirstOrDefault(s => text == Shown(s.Value) || parsed == s.Value);
        (Value, Source) = source.Key != null ? (source.Value, source.Key) : (parsed, ScrapeStore.Manual);
        return true;
    }

    public void Take(FieldChoice choice)
    {
        _picked = new ItemFieldRecord(Field.Key, choice.Value, SourceOf(choice.Value));
        (Value, Source) = (_picked.Value, _picked.Source);
    }

    private string? SourceOf(string value) => _sources.FirstOrDefault(s => s.Value == value).Key;

    private string Shown(string? value) => MetaFields.Display(Field, value).Replace("\r", "").Trim();

    private bool Same(string a, string b) => FieldChoices.Same(Field, a) == FieldChoices.Same(Field, b);
}

/// <summary>The fields of one item as edited in <see cref="MetadataForm"/>, without the controls.</summary>
internal sealed class MetadataFormModel
{
    private readonly IReadOnlyList<(string Name, ItemScrape Scrape)> _sources;
    private readonly IReadOnlyList<MetaField> _fields;
    private readonly Dictionary<string, FormField> _shown = [];
    private readonly HashSet<string> _removed;
    private readonly Dictionary<string, string> _judged;

    // Records of fields this level does not have: handed back as they came.
    private readonly List<ItemFieldRecord> _foreign;

    /// <param name="judged">What the user has decided: field → the <see cref="FormField.Tie"/> it was about. Added to here.</param>
    public MetadataFormModel(MetaLevel level, IReadOnlyList<(string Name, ItemScrape Scrape)> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields,
        Dictionary<string, string>? judged = null)
    {
        _judged = judged ?? new Dictionary<string, string>();
        _sources = sources;
        _fields = MetaFields.For(level).ToList();
        _foreign = fields.Values.Where(f => _fields.All(x => x.Key != f.Field)).ToList();
        _removed = fields.Values.Where(f => f.Removed && f.Field != MetaFields.Title && !_foreign.Contains(f)).Select(f => f.Field).ToHashSet();
        foreach (var field in _fields.Where(f => !_removed.Contains(f.Key)))
        {
            var form = new FormField(field, sources, fields.GetValueOrDefault(field.Key));
            if (field.Key == MetaFields.Title || form.Value != null || form.Choices.Count > 0)
                _shown[field.Key] = form;
        }
    }

    public IReadOnlyList<FormField> Shown => _fields.Where(f => _shown.ContainsKey(f.Key)).Select(f => _shown[f.Key]).ToList();

    /// <summary>Fields the sources disagree about without a majority, until the user decided.</summary>
    public IReadOnlyList<FormField> Conflicts => Shown.Where(f => f is { Hints: true, Tie: { } tie } && f.Source != ScrapeStore.Manual
                                                                  && _judged.GetValueOrDefault(f.Field.Key) != tie).ToList();

    public void Judge(FormField form)
    {
        if (form.Tie is { } tie)
            _judged[form.Field.Key] = tie;
    }

    /// <summary>The fields 添加 offers.</summary>
    public IReadOnlyList<MetaField> Hidden => _fields.Where(f => !_shown.ContainsKey(f.Key)).ToList();

    /// <summary>Shows a field; one that was removed before no longer has the other sources' values beside it.</summary>
    public FormField Add(MetaField field) =>
        _shown[field.Key] = new FormField(field, _sources, null) { Hints = !_removed.Remove(field.Key) };

    public void Remove(FormField form)
    {
        if (form.Field.Key == MetaFields.Title || !_shown.Remove(form.Field.Key))
            return;
        // An added row nothing was entered in leaves no trace.
        if (form.Value != null || form.Choices.Count > 0 || !form.Hints)
            _removed.Add(form.Field.Key);
    }

    public IReadOnlyDictionary<string, ItemFieldRecord> Read()
    {
        var result = _foreign.ToDictionary(f => f.Field);
        foreach (var f in Shown.Where(f => f.Value != null || f.Choices.Count > 0))
            result[f.Field.Key] = new ItemFieldRecord(f.Field.Key, f.Value, f.Source, Hints: f.Hints);
        foreach (var key in _removed)
            result[key] = new ItemFieldRecord(key, null, null, Removed: true, Hints: false);
        return result;
    }
}
