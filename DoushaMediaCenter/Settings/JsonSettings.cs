using System.Text.Json;
using System.Text.Json.Serialization;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Settings;

/// <summary>
/// Preferences of type <typeparamref name="T"/> kept in their own JSON file next to the executable.
/// A missing or unreadable file falls back to defaults; the file is written on the first <see cref="Save"/>.
/// </summary>
public sealed class JsonSettings<T> where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path = "";
    private readonly AppDatabase? _database;
    private readonly string _key = "";

    public JsonSettings(string fileName)
    {
        _path = Path.Combine(AppContext.BaseDirectory, fileName);
        Value = Load();
    }

    /// <summary>
    /// Database mode: the JSON lives in the app.db Setting table under <paramref name="key"/>. When no row exists yet and
    /// <paramref name="legacyFileName"/> is present it is imported once and renamed to *.migrated.
    /// </summary>
    public JsonSettings(AppDatabase database, string key, string? legacyFileName = null)
    {
        _database = database;
        _key = key;
        Value = LoadFromDatabase(legacyFileName);
    }

    public T Value { get; }

    public void Save()
    {
        if (_database is not null)
        {
            SaveToDatabase();
            return;
        }

        // Write to a temp file first so a crash mid-write never leaves a truncated settings file.
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Value, Options));
        File.Move(temp, _path, overwrite: true);
    }

    private T Load() => LoadFile(_path) ?? new T();

    // Returns null when the file is missing or unreadable.
    private static T? LoadFile(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Logging.Log.Warning("Settings", $"Ignoring unreadable settings file {path}: {e.Message}");
        }
        return null;
    }

    private T LoadFromDatabase(string? legacyFileName)
    {
        try
        {
            using var connection = _database!.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM Setting WHERE Key = $key";
            command.Parameters.AddWithValue("$key", _key);
            if (command.ExecuteScalar() is string json)
            {
                try
                {
                    return JsonSerializer.Deserialize<T>(json, Options) ?? new T();
                }
                catch (JsonException e)
                {
                    // Never log the value itself: it may contain protected secrets.
                    Logging.Log.Warning("Settings", $"Ignoring unreadable setting '{_key}': {e.Message}");
                    return new T();
                }
            }
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Logging.Log.Warning("Settings", $"Cannot read setting '{_key}': {e.Message}");
            return new T();
        }

        if (legacyFileName is null)
            return new T();

        var legacyPath = Path.Combine(AppContext.BaseDirectory, legacyFileName);
        var imported = LoadFile(legacyPath);
        if (imported is null)
            return new T();

        // Import once: the DPAPI strings in the file are kept as they are.
        try
        {
            SaveToDatabase(imported);
            File.Move(legacyPath, legacyPath + ".migrated", overwrite: true);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Logging.Log.Warning("Settings", $"Cannot migrate settings file {legacyPath}: {e.Message}");
        }
        return imported;
    }

    private void SaveToDatabase(T? value = null)
    {
        using var connection = _database!.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Setting (Key, Value) VALUES ($key, $value) ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value";
        command.Parameters.AddWithValue("$key", _key);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(value ?? Value, Options));
        command.ExecuteNonQuery();
    }
}
