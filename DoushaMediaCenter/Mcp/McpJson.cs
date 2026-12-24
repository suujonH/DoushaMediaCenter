using System.Text.Json;
using System.Text.Json.Nodes;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Mcp;

/// <summary>JSON helpers for tool results: generic row reading (robust to added columns).</summary>
public static class McpJson
{
    public static readonly JsonSerializerOptions Options = ProtocolJson.Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>Text columns that hold JSON and are returned parsed.</summary>
    private static readonly HashSet<string> JsonColumns =
        new(["Tags", "DataStreams", "Fonts", "Host", "Manifest", "Plan"], StringComparer.OrdinalIgnoreCase);

    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Runs a read-only query; each row becomes an object keyed by camelCased column names.</summary>
    public static List<JsonObject> Rows(ResourceDatabase database, string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<JsonObject>();
        while (reader.Read())
            rows.Add(Row(reader));
        return rows;
    }

    public static long Scalar(ResourceDatabase database, string sql, params (string Name, object? Value)[] values)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    private static JsonObject Row(SqliteDataReader reader)
    {
        var row = new JsonObject();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var column = reader.GetName(i);
            row[Camel(column)] = reader.IsDBNull(i) ? null : Value(column, reader.GetValue(i));
        }
        return row;
    }

    private static JsonNode? Value(string column, object value) => value switch
    {
        // Unix milliseconds in *At, LastSeen and LastModified columns.
        long ms when IsTime(column) => JsonValue.Create(DateTimeOffset.FromUnixTimeMilliseconds(ms)),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s when JsonColumns.Contains(column) && s.Length > 0 && s[0] is '{' or '[' => ParseOrText(s),
        string s => JsonValue.Create(s),
        byte[] bytes => new JsonObject { ["bytes"] = bytes.Length },
        _ => JsonValue.Create(value.ToString()),
    };

    public static JsonNode? ParseOrText(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static bool IsTime(string column) =>
        column.EndsWith("At", StringComparison.Ordinal) || column is "LastSeen" or "LastModified";

    public static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
