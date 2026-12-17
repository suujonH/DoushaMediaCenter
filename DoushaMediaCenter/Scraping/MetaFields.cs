using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Scraping;

public enum MetaKind
{
    Text,
    LongText,
    Number,
    /// <summary>yyyy-MM-dd.</summary>
    Date,
    /// <summary>JSON array of strings.</summary>
    List,
    /// <summary>JSON array of <see cref="PersonInfo"/>.</summary>
    People,
    /// <summary>JSON object: site → id.</summary>
    Ids,
    /// <summary>JSON array of web addresses; those of all sources together.</summary>
    Urls,
}

[Flags]
public enum MetaLevel
{
    Media = 1,
    Group = 2,
    Video = 4,
    All = Media | Group | Video,
}

/// <param name="Key">Stored in ItemField.Field and in the scraped data; never change one.</param>
public sealed record MetaField(string Key, string Name, string Category, MetaKind Kind, MetaLevel Levels = MetaLevel.All);

/// <summary>
/// The metadata an item can have, whichever source it comes from. A value is a string: plain for text, numbers and dates,
/// JSON for lists (<see cref="MetaKind"/>).
/// </summary>
public static class MetaFields
{
    public const string Title = "Title", OriginalTitle = "OriginalTitle", AlternativeTitles = "AlternativeTitles", SortName = "SortName",
        Number = "Number", SeasonNumber = "SeasonNumber", EpisodeNumber = "EpisodeNumber", Tagline = "Tagline", Overview = "Overview",
        Year = "Year", Premiere = "PremiereDate", End = "EndDate", Status = "Status", AirDays = "AirDays", AirTime = "AirTime",
        Runtime = "Runtime", Rating = "OfficialRating", Community = "CommunityRating", Votes = "VoteCount", Critic = "CriticRating",
        Popularity = "Popularity", Genres = "Genres", Tags = "Tags", Collection = "Collection", People = "People", Studios = "Studios",
        Labels = "Labels", Networks = "Networks", Countries = "Countries", OriginalLanguage = "OriginalLanguage", Languages = "Languages",
        Budget = "Budget", Revenue = "Revenue", Homepage = "Homepage", Trailers = "Trailers", ProviderIds = "ProviderIds", SourceUrls = "SourceUrls";

    private const string Basic = "基本", Release = "发行", Review = "评价", Sorting = "分类", Production = "制作", Links = "链接";

    public static IReadOnlyList<MetaField> All { get; } =
    [
        new(Title, "名称", Basic, MetaKind.Text),
        new(OriginalTitle, "原名", Basic, MetaKind.Text),
        new(AlternativeTitles, "别名", Basic, MetaKind.List, MetaLevel.Media),
        new(SortName, "排序名", Basic, MetaKind.Text),
        new(Number, "番号", Basic, MetaKind.Text, MetaLevel.Media | MetaLevel.Video),
        new(SeasonNumber, "季号", Basic, MetaKind.Number, MetaLevel.Group | MetaLevel.Video),
        new(EpisodeNumber, "集号", Basic, MetaKind.Number, MetaLevel.Video),
        new(Tagline, "宣传语", Basic, MetaKind.Text, MetaLevel.Media | MetaLevel.Video),
        new(Overview, "简介", Basic, MetaKind.LongText),
        new(Year, "年份", Release, MetaKind.Number),
        new(Premiere, "首映日期", Release, MetaKind.Date),
        new(End, "完结日期", Release, MetaKind.Date, MetaLevel.Media | MetaLevel.Group),
        new(Status, "状态", Release, MetaKind.Text, MetaLevel.Media),
        new(AirDays, "播出星期", Release, MetaKind.List, MetaLevel.Media),
        new(AirTime, "播出时间", Release, MetaKind.Text, MetaLevel.Media),
        new(Runtime, "片长（分钟）", Release, MetaKind.Number, MetaLevel.Media | MetaLevel.Video),
        new(Rating, "分级", Review, MetaKind.Text),
        new(Community, "观众评分", Review, MetaKind.Number),
        new(Votes, "评分人数", Review, MetaKind.Number),
        new(Critic, "影评人评分", Review, MetaKind.Number, MetaLevel.Media | MetaLevel.Video),
        new(Popularity, "热度", Review, MetaKind.Number, MetaLevel.Media),
        new(Genres, "类型", Sorting, MetaKind.List),
        new(Tags, "标签", Sorting, MetaKind.List),
        new(Collection, "系列", Sorting, MetaKind.Text, MetaLevel.Media | MetaLevel.Video),
        new(People, "演职员", Production, MetaKind.People),
        new(Studios, "制作公司", Production, MetaKind.List),
        new(Labels, "厂牌", Production, MetaKind.List, MetaLevel.Media | MetaLevel.Video),
        new(Networks, "电视网", Production, MetaKind.List, MetaLevel.Media),
        new(Countries, "制作国家", Production, MetaKind.List, MetaLevel.Media | MetaLevel.Video),
        new(OriginalLanguage, "原始语言", Production, MetaKind.Text, MetaLevel.Media | MetaLevel.Video),
        new(Languages, "对白语言", Production, MetaKind.List, MetaLevel.Media | MetaLevel.Video),
        new(Budget, "成本", Production, MetaKind.Number, MetaLevel.Media),
        new(Revenue, "票房", Production, MetaKind.Number, MetaLevel.Media),
        new(Homepage, "官网", Links, MetaKind.Text, MetaLevel.Media | MetaLevel.Video),
        new(Trailers, "预告片", Links, MetaKind.List),
        new(ProviderIds, "外部编号", Links, MetaKind.Ids),
        new(SourceUrls, "数据来源", Links, MetaKind.Urls),
    ];

    private static readonly Dictionary<string, MetaField> ByKey = All.ToDictionary(f => f.Key);

    public static MetaField? Find(string key) => ByKey.GetValueOrDefault(key);

    public static MetaLevel LevelOf(ItemKind kind) => kind switch
    {
        ItemKind.Collection => MetaLevel.Media,
        ItemKind.Session => MetaLevel.Group,
        _ => MetaLevel.Video,
    };

    public static IEnumerable<MetaField> For(MetaLevel level) => All.Where(f => (f.Levels & level) != 0);

    // Values

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string? OfText(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public static string? OfNumber(double? number) => number?.ToString("0.###", CultureInfo.InvariantCulture);

    public static string? OfDate(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? OfList(IEnumerable<string>? values)
    {
        var list = (values ?? []).Select(v => v.Trim()).Where(v => v.Length > 0).Distinct().ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, Json);
    }

    public static string? OfPeople(IReadOnlyList<PersonInfo>? people) => people is not { Count: > 0 } ? null : JsonSerializer.Serialize(people, Json);

    public static string? OfIds(IReadOnlyDictionary<string, string>? ids) => ids is not { Count: > 0 } ? null : JsonSerializer.Serialize(ids, Json);

    public static double? ToNumber(string? value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;

    public static DateOnly? ToDate(string? value) => DateOnly.TryParse(value, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static IReadOnlyList<string> ToList(string? value) => Read<List<string>>(value) ?? [];

    public static IReadOnlyList<PersonInfo> ToPeople(string? value) => Read<List<PersonInfo>>(value) ?? [];

    public static IReadOnlyDictionary<string, string> ToIds(string? value) => Read<Dictionary<string, string>>(value) ?? [];

    /// <summary>Addresses come from the sites or are typed: nothing else is kept as one or handed to Windows.</summary>
    public static bool IsWeb(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static T? Read<T>(string? value) where T : class
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(value, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The value as shown and typed: lists with commas, addresses one per line, one person per line as "姓名 | 角色 | 类型", ids as "Tmdb=603".</summary>
    public static string Display(MetaField field, string? value) => field.Kind switch
    {
        MetaKind.List => string.Join(", ", ToList(value)),
        MetaKind.People => string.Join("\n", ToPeople(value).Select(p => $"{p.Name} | {p.Role} | {p.Type}")),
        MetaKind.Urls => string.Join("\n", ToList(value)),
        MetaKind.Ids => string.Join(", ", ToIds(value).Select(p => $"{p.Key}={p.Value}")),
        _ => value ?? "",
    };

    /// <summary>What was typed as a value; null when empty or not valid. Known people keep their picture and ids (<paramref name="known"/>).</summary>
    public static string? Parse(MetaField field, string? text, IEnumerable<PersonInfo>? known = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        switch (field.Kind)
        {
            case MetaKind.Number:
                return OfNumber(ToNumber(text.Trim()));
            case MetaKind.Date:
                return OfDate(ToDate(text.Trim()));
            case MetaKind.List:
                return OfList(Split(text));
            case MetaKind.Urls:
                var urls = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return urls.All(IsWeb) ? OfList(urls) : null;
            case MetaKind.Ids:
                var ids = new Dictionary<string, string>();
                foreach (var pair in Split(text))
                {
                    var i = pair.IndexOf('=');
                    if (i > 0 && i < pair.Length - 1)
                        ids[pair[..i].Trim()] = pair[(i + 1)..].Trim();
                }
                return OfIds(ids);
            case MetaKind.People:
                var people = known?.ToList() ?? [];
                return OfPeople(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split('|', StringSplitOptions.TrimEntries)).Where(p => p[0].Length > 0)
                    .Select(p =>
                    {
                        var role = p.Length > 1 && p[1].Length > 0 ? p[1] : null;
                        var type = p.Length > 2 && p[2].Length > 0 ? p[2] : "Actor";
                        var same = people.FirstOrDefault(k => k.Name == p[0] && k.Type == type) ?? people.FirstOrDefault(k => k.Name == p[0]);
                        return new PersonInfo(p[0], role, type, same?.ImageUrl, same?.Ids);
                    }).ToList());
            default:
                return text.Trim();
        }
    }

    private static string[] Split(string text) =>
        text.Split([',', '，', '、', ';', '；', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // To and from the scraped record and the item's own row

    /// <summary>Every field the scraped record has a value for.</summary>
    public static Dictionary<string, string> Values(ScrapedMetadata m)
    {
        var values = new Dictionary<string, string>(m.Extra ?? new Dictionary<string, string>());
        void Set(string key, string? value)
        {
            if (value != null)
                values[key] = value;
        }
        Set(Title, OfText(m.Title));
        Set(OriginalTitle, OfText(m.OriginalTitle));
        Set(Overview, OfText(m.Overview));
        Set(Year, OfNumber(m.Year ?? m.PremiereDate?.Year));
        Set(Premiere, OfDate(m.PremiereDate));
        Set(Rating, OfText(m.OfficialRating));
        Set(Community, OfNumber(m.CommunityRating));
        Set(Genres, OfList(m.Genres));
        Set(Studios, OfList(m.Studios));
        Set(People, OfPeople(m.People));
        Set(ProviderIds, OfIds(m.ProviderIds));
        Set(SourceUrls, IsWeb(m.Url) ? OfList([m.Url!]) : null);
        return values;
    }

    /// <summary>The fields an item keeps in its own row.</summary>
    public static Dictionary<string, string> Values(ItemRecord item)
    {
        var values = Values(new ScrapedMetadata(item.Id, item.Name, null, item.Overview, item.Year,
            item.PremiereDate is { } p ? DateOnly.FromDateTime(p.UtcDateTime) : null, item.OfficialRating, item.CommunityRating, item.Genres,
            item.Studios, item.People, item.ProviderIds));
        if (OfText(item.SortName) is { } sort)
            values[SortName] = sort;
        return values;
    }

    /// <summary>The item with its own columns set from the values; a field without one is cleared, except the name.</summary>
    public static ItemRecord Apply(ItemRecord item, IReadOnlyDictionary<string, string> values)
    {
        var premiere = ToDate(values.GetValueOrDefault(Premiere));
        return item with
        {
            Name = OfText(values.GetValueOrDefault(Title)) ?? item.Name,
            SortName = OfText(values.GetValueOrDefault(SortName)),
            Overview = OfText(values.GetValueOrDefault(Overview)),
            Year = (int?)ToNumber(values.GetValueOrDefault(Year)) ?? premiere?.Year,
            PremiereDate = premiere is { } d ? new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null,
            OfficialRating = OfText(values.GetValueOrDefault(Rating)),
            CommunityRating = ToNumber(values.GetValueOrDefault(Community)) is { } c ? Math.Clamp(c, 0, 10) : null,
            Genres = ToList(values.GetValueOrDefault(Genres)),
            Studios = ToList(values.GetValueOrDefault(Studios)),
            People = ToPeople(values.GetValueOrDefault(People)),
            ProviderIds = ToIds(values.GetValueOrDefault(ProviderIds)),
        };
    }
}
