using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;
using Microsoft.Data.Sqlite;

namespace DoushaMediaCenter.Mcp;

/// <summary>JSON helpers for tool results: generic row reading (robust to added columns) and secret redaction.</summary>
public static partial class McpJson
{
    public const string Redacted = "***";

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

    public static JsonObject? FirstRow(ResourceDatabase database, string sql, params (string Name, object? Value)[] values) =>
        Rows(database, sql, values).FirstOrDefault();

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

    // Redaction

    [GeneratedRegex("secret|token|password|passwd|apikey|api_key|accesskey|privatekey|credential", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    /// <summary>
    /// A settings object as JSON with every secret replaced by <see cref="Redacted"/> (or null when unset). Walks the
    /// properties itself so protected values are never decrypted or encrypted on the way.
    /// </summary>
    public static JsonNode? Redact(object? value, int depth = 0)
    {
        switch (value)
        {
            case null:
                return null;
            case string s:
                return JsonValue.Create(s);
            case bool b:
                return JsonValue.Create(b);
            case Enum e:
                return JsonValue.Create(e.ToString());
            case int or long or short or byte or uint or ulong or ushort or sbyte:
                return JsonValue.Create(Convert.ToInt64(value));
            case double or float or decimal:
                return JsonValue.Create(Convert.ToDouble(value));
            case DateTimeOffset or DateTime or TimeSpan or Guid:
                return JsonValue.Create(value.ToString());
        }
        if (depth > 8)
            return null;
        if (value is IDictionary dictionary)
        {
            var map = new JsonObject();
            foreach (DictionaryEntry entry in dictionary)
            {
                var key = entry.Key.ToString() ?? "";
                map[key] = SecretName().IsMatch(key) ? Mask(entry.Value) : Redact(entry.Value, depth + 1);
            }
            return map;
        }
        if (value is IEnumerable items)
            return new JsonArray(items.Cast<object?>().Select(i => Redact(i, depth + 1)).ToArray());

        var result = new JsonObject();
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || !property.CanRead)
                continue;
            var secret = SecretName().IsMatch(property.Name) ||
                         property.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType == typeof(ProtectedStringConverter);
            var item = property.GetValue(value);
            result[Camel(property.Name)] = secret ? Mask(item) : Redact(item, depth + 1);
        }
        return result;
    }

    private static JsonNode? Mask(object? value) =>
        value is null || value is string { Length: 0 } ? null : JsonValue.Create(Redacted);
}
