using System.Text.Json;
using System.Text.Json.Serialization;
using DoushaMediaCenter.Edit;

namespace DoushaMediaEditor;

public sealed class EditorSettings
{
    public EditSettings Edit { get; set; } = new();

    /// <summary>Sessions (trial files, models, scans); empty = EditorPaths.DefaultWorkingDirectory.</summary>
    public string? WorkingDirectory { get; set; }

    [JsonIgnore]
    public string EffectiveWorkingDirectory => string.IsNullOrWhiteSpace(WorkingDirectory)
        ? EditorPaths.DefaultWorkingDirectory
        : System.IO.Path.GetFullPath(WorkingDirectory.Trim());
}

/// <summary>Settings of type T in one JSON file; missing or unreadable = defaults; written on Save (atomic).</summary>
public sealed class SettingsFile<T> where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public SettingsFile(string path)
    {
        Path = path;
        var value = new T();
        try
        {
            if (File.Exists(path))
                value = JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning("Settings", $"忽略无法读取的设置文件 {path}：{e.Message}");
            value = new T();
        }
        Value = value;
    }

    public string Path { get; }

    public T Value { get; }

    public void Save()
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        // Write to a temp file first so a crash mid-write never leaves a truncated settings file.
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Value, Options));
        File.Move(temp, Path, overwrite: true);
    }
}
