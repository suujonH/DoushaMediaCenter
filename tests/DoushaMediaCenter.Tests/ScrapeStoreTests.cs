using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Tests;

public class ScrapeStoreTests
{
    [Fact]
    public void Sources_fields_and_nfo_come_back_as_stored()
    {
        using var db = new TestDatabase();
        var library = new LibraryStore(db.Database);
        var store = new ScrapeStore(db.Database);
        var item = library.CreateItem(ItemRecord.New(library.CreateLibrary("电影", LibraryCategory.Video).Id, null, ItemKind.Collection, "A"));
        var scrape = new ItemScrape("TmdbMovie", "603", "https://example.test/603", DateTimeOffset.FromUnixTimeMilliseconds(5),
            new Dictionary<string, string> { [MetaFields.Title] = "黑客帝国" }, [new ScrapedImage(ImageType.Primary, "https://example.test/p.jpg")], "{}");
        store.SetScrapes(item.Id, [scrape]);
        store.SetFields(item.Id, [new(MetaFields.Title, "黑客帝国", scrape.SourceKey), new(MetaFields.Tagline, null, null, Removed: true, Hints: false)]);

        var read = Assert.Single(store.ListScrapes(item.Id));
        Assert.Equal("TmdbMovie|603", read.SourceKey);
        Assert.Equal("黑客帝国", read.Values[MetaFields.Title]);
        Assert.Equal(ImageType.Primary, Assert.Single(read.Images).Type);
        Assert.True(store.ListFields(item.Id)[MetaFields.Tagline] is { Removed: true, Hints: false });

        new FileStore(db.Database).Upsert(new FileRecord("sha", 1, DateTimeOffset.UtcNow, "video/mp4"), true);
        store.PutNfo("sha", new NfoRecord("D:/a.nfo", "<movie/>", DateTimeOffset.UnixEpoch));
        store.PutNfo("missing", new NfoRecord("D:/b.nfo", "<movie/>", DateTimeOffset.UnixEpoch));
        Assert.Equal("<movie/>", Assert.Single(store.ListNfo("sha")).Content);
        Assert.Empty(store.ListNfo("missing"));

        library.DeleteItem(item.Id);
        Assert.Empty(store.ListScrapes(item.Id));
    }

    [Fact]
    public void The_value_most_sources_have_comes_first()
    {
        var field = MetaFields.Find(MetaFields.Genres)!;
        IReadOnlyDictionary<string, string> Of(params string[] genres) => new Dictionary<string, string> { [MetaFields.Genres] = MetaFields.OfList(genres)! };
        var choices = FieldChoices.Of(field, [("a", Of("动作")), ("b", Of("科幻", "动作")), ("c", Of("动作", "科幻"))]);
        Assert.Equal(["b", "c"], choices[0].Sources);
        Assert.Equal("科幻, 动作", MetaFields.Display(field, choices[0].Value));
        Assert.Equal(choices[0].Value, MetaFields.Parse(field, "科幻，动作"));
    }

    [Fact]
    public void Item_columns_survive_values_and_back()
    {
        var item = ItemRecord.New("l", null, ItemKind.Video, "A") with
        {
            Year = 1999, PremiereDate = new DateTimeOffset(1999, 3, 31, 0, 0, 0, TimeSpan.Zero), CommunityRating = 8.2, Genres = ["动作"],
            People = [new PersonInfo("基努", "Neo", "Actor", "https://example.test/k.jpg", new Dictionary<string, string> { ["Tmdb"] = "6384" })],
        };
        var copy = MetaFields.Apply(item with { Year = null, PremiereDate = null, CommunityRating = null, Genres = [], People = [] }, MetaFields.Values(item));
        Assert.Equal((item.Year, item.PremiereDate, item.CommunityRating), (copy.Year, copy.PremiereDate, copy.CommunityRating));
        Assert.Equal("6384", Assert.Single(copy.People).Ids!["Tmdb"]);
        var people = MetaFields.Find(MetaFields.People)!;
        Assert.Equal("6384", MetaFields.ToPeople(MetaFields.Parse(people, "基努 | 尼奥 | Actor", item.People))[0].Ids!["Tmdb"]);
    }
}
