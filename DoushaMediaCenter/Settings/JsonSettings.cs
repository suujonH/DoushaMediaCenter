using System.Text.Json;
using System.Text.Json.Serialization;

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

    private readonly string _path;

    public JsonSettings(string fileName)
    {
        _path = Path.Combine(AppContext.BaseDirectory, fileName);
        Value = Load();
    }

    public T Value { get; }

    public void Save()
    {
        // Write to a temp file first so a crash mid-write never leaves a truncated settings file.
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Value, Options));
        File.Move(temp, _path, overwrite: true);
    }

    private T Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(_path), Options) ?? new T();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Logging.Log.Warning("Settings", $"Ignoring unreadable settings file {_path}: {e.Message}");
        }
        return new T();
    }
}
