using System.Text.Encodings.Web;
using System.Text.Json;
using DoushaMediaCenter.Scraping;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Data;

/// <summary>
/// What one source said about an item when it was asked. Provider and ProviderId are enough to ask it again (a season or
/// episode has the id of its series in it: "1399/S1", "1399/S1E2").
/// </summary>
/// <param name="Values">By <see cref="MetaField.Key"/>.</param>
/// <param name="Raw">The complete answer, for what the fields do not cover.</param>
public sealed record ItemScrape(string Provider, string ProviderId, string? Url, DateTimeOffset FetchedAt,
    IReadOnlyDictionary<string, string> Values, IReadOnlyList<ScrapedImage> Images, string? Raw)
{
    /// <summary>Stored in <see cref="ItemFieldRecord.Source"/>.</summary>
    public string SourceKey => $"{Provider}|{ProviderId}";
}

/// <param name="Source">Where the value came from (<see cref="ItemScrape.SourceKey"/>) or <see cref="ScrapeStore.Manual"/>.</param>
/// <param name="Removed">The user removed the field: it is not shown although a source has it.</param>
/// <param name="Hints">Whether the other sources' values are shown beside it; off once it was removed and added again.</param>
public sealed record ItemFieldRecord(string Field, string? Value, string? Source, bool Removed = false, bool Hints = true);

/// <summary>A person as a source describes them.</summary>
public sealed record PersonRecord(string Provider, string ProviderId, string Name, string? Url, DateTimeOffset FetchedAt,
    IReadOnlyDictionary<string, string> Values, string? Raw);

public sealed record ScrapedImageRecord(string Url, string Sha256, string Mime, long Size, int Width, int Height);

public sealed record NfoRecord(string Path, string Content, DateTimeOffset ModifiedAt);

/// <summary>
/// Rows of ItemScrape, ItemField, Person, ScrapedImage and FileNfo in resource.db: where an item's metadata came from and
/// everything the sources said. Only on this computer.
/// </summary>
public sealed class ScrapeStore(ResourceDatabase database)
{
    public const string Manual = "Manual";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private sealed record Body(Dictionary<string, string> Values, List<ScrapedImage> Images);

    // Sources

    public IReadOnlyList<ItemScrape> ListScrapes(string itemId) =>
        Query("SELECT Provider, ProviderId, Url, FetchedAt, Data, Raw FROM ItemScrape WHERE ItemId = $id ORDER BY Ordinal", r =>
        {
            var body = JsonSerializer.Deserialize<Body>(r.GetString(4), Json);
            return new ItemScrape(r.GetString(0), r.GetString(1), Text(r, 2), Time(r, 3), body?.Values ?? [], body?.Images ?? [], Text(r, 5));
        }, ("$id", itemId));

    /// <summary>The item's sources are exactly these, in this order.</summary>
    public void SetScrapes(string itemId, IReadOnlyList<ItemScrape> scrapes) => Write(connection =>
    {
        Run(connection, "DELETE FROM ItemScrape WHERE ItemId = $id", ("$id", itemId));
        var order = 0;
        foreach (var s in scrapes.DistinctBy(s => s.SourceKey))
            Run(connection, "INSERT INTO ItemScrape (ItemId, Provider, ProviderId, Ordinal, Url, FetchedAt, Data, Raw) " +
                            "VALUES ($id, $provider, $pid, $order, $url, $at, $data, $raw)",
                ("$id", itemId), ("$provider", s.Provider), ("$pid", s.ProviderId), ("$order", order++), ("$url", s.Url),
                ("$at", s.FetchedAt.ToUnixTimeMilliseconds()), ("$raw", s.Raw),
                ("$data", JsonSerializer.Serialize(new Body(s.Values.ToDictionary(), s.Images.ToList()), Json)));
    });

    // Fields

    public IReadOnlyDictionary<string, ItemFieldRecord> ListFields(string itemId) =>
        Query("SELECT Field, Value, Source, Removed, Hints FROM ItemField WHERE ItemId = $id",
                r => new ItemFieldRecord(r.GetString(0), Text(r, 1), Text(r, 2), r.GetInt64(3) != 0, r.GetInt64(4) != 0), ("$id", itemId))
            .ToDictionary(f => f.Field);

    /// <summary>The value of one field by item id; items without one are left out.</summary>
    public IReadOnlyDictionary<string, string> ValuesOf(string field) =>
        Query("SELECT ItemId, Value FROM ItemField WHERE Field = $field AND Removed = 0 AND TRIM(IFNULL(Value, '')) <> ''",
            r => (Id: r.GetString(0), Value: r.GetString(1)), ("$field", field)).ToDictionary(v => v.Id, v => v.Value);

    /// <summary>The keys of the fields every item has a value for.</summary>
    public ILookup<string, string> FieldsOfItems() =>
        Query("SELECT ItemId, Field FROM ItemField WHERE Removed = 0 AND TRIM(IFNULL(Value, '')) <> ''", r => (Id: r.GetString(0), Field: r.GetString(1)))
            .ToLookup(f => f.Id, f => f.Field);

    public void SetFields(string itemId, IEnumerable<ItemFieldRecord> fields) => Write(connection =>
    {
        Run(connection, "DELETE FROM ItemField WHERE ItemId = $id", ("$id", itemId));
        foreach (var f in fields)
            Run(connection, "INSERT INTO ItemField (ItemId, Field, Value, Source, Removed, Hints) VALUES ($id, $field, $value, $source, $removed, $hints)",
                ("$id", itemId), ("$field", f.Field), ("$value", f.Value), ("$source", f.Source), ("$removed", f.Removed ? 1 : 0), ("$hints", f.Hints ? 1 : 0));
    });

    // People

    public void PutPerson(PersonRecord p) => Write(connection =>
        Run(connection, "INSERT INTO Person (Provider, ProviderId, Name, Url, FetchedAt, Data, Raw) VALUES ($provider, $id, $name, $url, $at, $data, $raw) " +
                        "ON CONFLICT (Provider, ProviderId) DO UPDATE SET Name = excluded.Name, Url = excluded.Url, FetchedAt = excluded.FetchedAt, " +
                        "Data = excluded.Data, Raw = excluded.Raw",
            ("$provider", p.Provider), ("$id", p.ProviderId), ("$name", p.Name), ("$url", p.Url), ("$at", p.FetchedAt.ToUnixTimeMilliseconds()),
            ("$data", JsonSerializer.Serialize(p.Values, Json)), ("$raw", p.Raw)));

    public PersonRecord? GetPerson(string provider, string providerId) =>
        Query("SELECT Provider, ProviderId, Name, Url, FetchedAt, Data, Raw FROM Person WHERE Provider = $provider AND ProviderId = $id",
            r => new PersonRecord(r.GetString(0), r.GetString(1), r.GetString(2), Text(r, 3), Time(r, 4),
                JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(5), Json) ?? [], Text(r, 6)),
            ("$provider", provider), ("$id", providerId)).FirstOrDefault();

    // Pictures of sources, used or not

    public ScrapedImageRecord? GetImage(string url) =>
        Query("SELECT Url, Sha256, Mime, Size, Width, Height FROM ScrapedImage WHERE Url = $url",
            r => new ScrapedImageRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt32(4), r.GetInt32(5)), ("$url", url)).FirstOrDefault();

    public void PutImage(ScrapedImageRecord i) => Write(connection =>
        Run(connection, "INSERT INTO ScrapedImage (Url, Sha256, Mime, Size, Width, Height, FetchedAt) VALUES ($url, $sha, $mime, $size, $w, $h, $at) " +
                        "ON CONFLICT (Url) DO UPDATE SET Sha256 = excluded.Sha256, Mime = excluded.Mime, Size = excluded.Size, Width = excluded.Width, " +
                        "Height = excluded.Height, FetchedAt = excluded.FetchedAt",
            ("$url", i.Url), ("$sha", i.Sha256), ("$mime", i.Mime), ("$size", i.Size), ("$w", i.Width), ("$h", i.Height), ("$at", Now())));

    // NFO files found beside a dropped file; they go with the file's own record

    public IReadOnlyList<NfoRecord> ListNfo(string sha256) =>
        Query("SELECT Path, Content, ModifiedAt FROM FileNfo WHERE Sha256 = $sha ORDER BY Path",
            r => new NfoRecord(r.GetString(0), r.GetString(1), Time(r, 2)), ("$sha", sha256));

    public void PutNfo(string sha256, NfoRecord nfo) => Write(connection =>
        Run(connection, "INSERT INTO FileNfo (Sha256, Path, Content, ModifiedAt) SELECT $sha, $path, $content, $at " +
                        "WHERE EXISTS (SELECT 1 FROM File WHERE Sha256 = $sha) " +
                        "ON CONFLICT (Sha256, Path) DO UPDATE SET Content = excluded.Content, ModifiedAt = excluded.ModifiedAt",
            ("$sha", sha256), ("$path", nfo.Path), ("$content", nfo.Content), ("$at", nfo.ModifiedAt.ToUnixTimeMilliseconds())));

    // Helpers

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTimeOffset Time(SqliteDataReader r, int i) => DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i));

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var list = new List<T>();
        while (reader.Read())
            list.Add(read(reader));
        return list;
    }

    private void Write(Action<SqliteConnection> write)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        write(connection);
        transaction.Commit();
    }

    private static void Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
