using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Tests;

public class MetadataFormTests
{
    private static readonly Dictionary<string, ItemFieldRecord> None = [];

    private static (string, ItemScrape) Source(string provider, params (string Key, string? Value)[] values) =>
        (provider, new ItemScrape(provider, "1", null, DateTimeOffset.UnixEpoch, values.ToDictionary(v => v.Key, v => v.Value!), [], null));

    private static FormField Field(MetadataFormModel model, string key) => model.Shown.Single(f => f.Field.Key == key);

    [Fact]
    public void Only_fields_with_a_value_are_shown_and_the_most_frequent_is_filled_in()
    {
        var model = new MetadataFormModel(MetaLevel.Media,
            [Source("A", (MetaFields.Title, "一")), Source("B", (MetaFields.Title, "二")), Source("C", (MetaFields.Title, "二"), (MetaFields.EpisodeNumber, "3"))], None);

        var title = Assert.Single(model.Shown); // an episode number is nothing of a media
        Assert.Equal(("二", "B|1"), (title.Value, title.Source));
        Assert.Equal("一", Assert.Single(title.Others).Value);
        Assert.DoesNotContain(model.Hidden, f => f.Key is MetaFields.Title or MetaFields.EpisodeNumber);

        Assert.Equal(MetaFields.Title, Assert.Single(new MetadataFormModel(MetaLevel.Group, [], None).Shown).Field.Key);
    }

    [Fact]
    public void Only_what_no_majority_decides_is_a_conflict_until_the_user_does()
    {
        var judged = new Dictionary<string, string>();
        var sources = new[]
        {
            Source("A", (MetaFields.Title, "一"), (MetaFields.Year, "2021"), (MetaFields.ProviderIds, """{"Tmdb":"1"}"""), (MetaFields.Overview, "x")),
            Source("B", (MetaFields.Title, "二"), (MetaFields.Year, "2021"), (MetaFields.ProviderIds, """{"Imdb":"tt1"}"""), (MetaFields.Overview, "y")),
        };
        IEnumerable<string> Keys(MetadataFormModel m) => m.Conflicts.Select(f => f.Field.Key);

        var model = new MetadataFormModel(MetaLevel.Media, sources, None, judged);
        Assert.Equal([MetaFields.Title, MetaFields.Overview], Keys(model));
        // Staying with the value that is selected is a decision too.
        var title = Field(model, MetaFields.Title);
        Assert.Equal("一", title.Current?.Value);
        title.Take(title.Current!);
        model.Judge(title);
        Assert.Equal([MetaFields.Overview], Keys(model));
        Field(model, MetaFields.Overview).SetText("z");
        Assert.Empty(model.Conflicts);

        // Decided for these values, in whatever order; others are a new question, and a majority is none.
        Assert.Equal([MetaFields.Overview], Keys(new MetadataFormModel(MetaLevel.Media, sources.Reverse().ToList(), None, judged)));
        Assert.Equal([MetaFields.Title, MetaFields.Overview], Keys(new MetadataFormModel(MetaLevel.Media, [.. sources, Source("C", (MetaFields.Title, "三"))], None, judged)));
        Assert.Equal([MetaFields.Overview], Keys(new MetadataFormModel(MetaLevel.Media, [.. sources, Source("C", (MetaFields.Title, "二"))], None, [])));
        Assert.Equal([MetaFields.ProviderIds], Keys(new MetadataFormModel(MetaLevel.Media, [sources[0], Source("C", (MetaFields.ProviderIds, """{"Tmdb":"2"}"""))], None, [])));
    }

    [Fact]
    public void The_pages_of_all_sources_are_listed_and_can_be_edited()
    {
        var model = new MetadataFormModel(MetaLevel.Media,
        [
            Source("A", (MetaFields.Title, "一"), (MetaFields.Year, "2021"), (MetaFields.SourceUrls, """["https://a.test/1"]""")),
            Source("B", (MetaFields.Title, "二"), (MetaFields.Year, "2021"), (MetaFields.SourceUrls, """["https://b.test/1"]""")),
        ], None);
        Assert.Equal((false, true), (Field(model, MetaFields.Title).Agreed, Field(model, MetaFields.Year).Agreed));
        Assert.True(Field(model, MetaFields.Year).SetText("2020"));
        Assert.False(Field(model, MetaFields.Year).Agreed);

        var urls = Field(model, MetaFields.SourceUrls);
        Assert.Equal("https://a.test/1\nhttps://b.test/1", urls.Text);
        Assert.DoesNotContain(urls, model.Conflicts);
        Assert.False(urls.SetText("https://a.test/1\nfile:///c:/x"));
        Assert.True(urls.SetText("https://b.test/1\nhttps://c.test/a,b"));
        Assert.Equal(["https://b.test/1", "https://c.test/a,b"], MetaFields.ToList(model.Read()[MetaFields.SourceUrls].Value));
        Assert.True(urls.SetText(""));
        Assert.Equal(new ItemFieldRecord(MetaFields.SourceUrls, null, ScrapeStore.Manual), model.Read()[MetaFields.SourceUrls]);
    }

    [Fact]
    public void The_stored_value_wins_and_stays_as_it_is()
    {
        var stored = new Dictionary<string, ItemFieldRecord>
        {
            [MetaFields.Title] = new(MetaFields.Title, "我的", ScrapeStore.Manual),
            [MetaFields.Studios] = new(MetaFields.Studios, MetaFields.OfList(["Foo, Inc."]), "Gone|9"),
            [MetaFields.Tagline] = new(MetaFields.Tagline, null, null, Removed: true, Hints: false),
            [MetaFields.EpisodeNumber] = new(MetaFields.EpisodeNumber, "3", ScrapeStore.Manual),
        };
        var model = new MetadataFormModel(MetaLevel.Media, [Source("A", (MetaFields.Title, "一"), (MetaFields.Tagline, "x"))], stored);
        Assert.Equal([MetaFields.Title, MetaFields.Studios], model.Shown.Select(f => f.Field.Key));
        // Typing something and back keeps what the text cannot show: the comma is part of the name.
        var studios = Field(model, MetaFields.Studios);
        Assert.True(studios.SetText("Bar"));
        Assert.True(studios.SetText("Foo, Inc."));
        Assert.Equal(stored.Values.OrderBy(f => f.Field), model.Read().Values.OrderBy(f => f.Field));
    }

    [Fact]
    public void A_typed_value_is_manual_unless_a_source_has_it()
    {
        var model = new MetadataFormModel(MetaLevel.Media, [Source("A", (MetaFields.Title, "一"), (MetaFields.Year, "1999")), Source("B", (MetaFields.Title, "二"))], None);
        var title = Field(model, MetaFields.Title);
        Assert.Equal("A|1", title.Source);
        Assert.True(title.SetText("三"));
        Assert.Equal(("三", ScrapeStore.Manual, 2), (title.Value, title.Source, title.Others.Count));
        Assert.True(title.SetText(" 二 "));
        Assert.Equal(("二", "B|1"), (title.Value, title.Source));
        title.Take(title.Choices[0]);
        Assert.Equal(("一", "A|1"), (title.Value, title.Source));

        var year = Field(model, MetaFields.Year);
        Assert.False(year.SetText("19x"));
        Assert.Equal("1999", year.Value);
        Assert.True(year.SetText(""));
        // Emptied by hand: it is not filled in again.
        var again = new MetadataFormModel(MetaLevel.Media, [Source("A", (MetaFields.Year, "1999"))], model.Read());
        Assert.Null(Field(again, MetaFields.Year).Value);
    }

    [Fact]
    public void People_keep_their_picture_and_ids()
    {
        PersonInfo keanu = new("Keanu", "Neo", "Actor", "https://example.test/k.jpg", new Dictionary<string, string> { ["Tmdb"] = "6384" });
        PersonInfo carrie = new("Carrie", "Trinity", "Actor", "https://example.test/c.jpg");
        var model = new MetadataFormModel(MetaLevel.Media,
            [Source("A", (MetaFields.People, MetaFields.OfPeople([keanu]))), Source("B", (MetaFields.People, MetaFields.OfPeople([carrie])))], None);
        var people = Field(model, MetaFields.People);
        Assert.True(people.SetText("K"));
        Assert.True(people.SetText("Keanu | 尼奥 | Actor\r\nCarrie | 崔妮蒂 | Actor"));
        var read = MetaFields.ToPeople(people.Value);
        Assert.Equal(("尼奥", keanu.ImageUrl, "6384"), (read[0].Role, read[0].ImageUrl, read[0].Ids!["Tmdb"]));
        Assert.Equal(carrie.ImageUrl, read[1].ImageUrl);
    }

    [Fact]
    public void A_removed_field_comes_back_without_hints()
    {
        (string, ItemScrape)[] sources = [Source("A", (MetaFields.Title, "一"), (MetaFields.Year, "1999")), Source("B", (MetaFields.Year, "2000"))];
        var model = new MetadataFormModel(MetaLevel.Media, sources, None);
        model.Remove(Field(model, MetaFields.Title));
        Assert.Contains(model.Shown, f => f.Field.Key == MetaFields.Title);
        model.Remove(Field(model, MetaFields.Year));
        Assert.True(model.Read()[MetaFields.Year] is { Removed: true, Hints: false, Value: null });

        model = new MetadataFormModel(MetaLevel.Media, sources, model.Read());
        Assert.DoesNotContain(model.Shown, f => f.Field.Key == MetaFields.Year);
        var year = model.Add(model.Hidden.Single(f => f.Key == MetaFields.Year));
        Assert.Equal("1999", year.Value);
        Assert.Empty(year.Others);
        Assert.Equal(new ItemFieldRecord(MetaFields.Year, "1999", "A|1", Hints: false), model.Read()[MetaFields.Year]);

        // Added for the first time and left empty: nothing to keep, nor to mark when removed.
        var budget = model.Add(MetaFields.Find(MetaFields.Budget)!);
        Assert.True(budget.Hints);
        Assert.DoesNotContain(MetaFields.Budget, model.Read().Keys);
        model.Remove(budget);
        Assert.DoesNotContain(MetaFields.Budget, model.Read().Keys);
    }

    [Fact]
    public void Typing_filters_and_ranks_the_choices()
    {
        Choice[] choices = [new("The Matrix", null, 1, Best: true), new("Matrix Reloaded", null, 2), new("ＭＡＴＲＩＸ", null, 3), new("黑客帝国", null, 4)];
        Assert.Equal([3, 2, 1], ChoiceBox.Rank(choices, "matrix").Select(c => c.Value));
        Assert.Equal(choices, ChoiceBox.Rank(choices, " "));
        Assert.Empty(ChoiceBox.Rank(choices, "x-men"));
    }

    [Fact]
    public void Pictures_are_listed_once_and_only_backdrops_add_up()
    {
        static ImageCandidate Of(string key, ImageType type, string source, int? size = null) =>
            new(key, type, source, () => Task.FromResult<Avalonia.Media.IImage?>(null), size, size);

        var merged = ImagePicker.Merge([Of("x", ImageType.Primary, "A"), Of("x", ImageType.Primary, "B", 500), Of("x", ImageType.Thumb, "B"), Of("y", ImageType.Primary, "B")]);
        Assert.Equal(["A、B", "B", "B"], merged.Select(c => c.Source));
        Assert.Equal(500, merged[0].Width);

        // Every type offers all pictures once, its own first.
        merged = ImagePicker.Merge([.. merged, Of("z", ImageType.Thumb, "A")]);
        Assert.Equal([("x", ImageType.Thumb), ("z", ImageType.Thumb), ("y", ImageType.Primary)],
            ImagePicker.Offered(ImageType.Thumb, merged).Select(c => (c.Key, c.Type)));
        Assert.Equal(["x", "y", "z"], ImagePicker.Offered(ImageType.Logo, merged).Select(c => c.Key));

        Assert.Equal(["b"], ImagePicker.Pick(ImageType.Primary, ["a"], "b"));
        Assert.Equal(["a", "b"], ImagePicker.Pick(ImageType.Backdrop, ["a"], "b"));
        Assert.Equal(["b"], ImagePicker.Pick(ImageType.Backdrop, ["a", "b"], "a"));
    }
}
