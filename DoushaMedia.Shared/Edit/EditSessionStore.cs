using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Edit;

/// <summary>Edit sessions on disk: &lt;working dir&gt;/edit/&lt;sha&gt;/.</summary>
public sealed class EditSessionStore(Func<string> workingDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string DirectoryOf(string sha256) => Path.Combine(workingDirectory(), "edit", sha256);

    /// <summary>Missing or unreadable files give a new session.</summary>
    public EditSessionFile Load(string sha256)
    {
        try
        {
            var path = Path.Combine(DirectoryOf(sha256), "session.json");
            if (File.Exists(path))
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                // Mosaic selections are no longer supported: dropped from old sessions.
                if (node?["selections"] is JsonArray selections)
                    foreach (var s in selections.Where(s => string.Equals((string?)s?["mode"], "mosaic", StringComparison.OrdinalIgnoreCase)).ToList())
                        selections.Remove(s);
                return node.Deserialize<EditSessionFile>(Json) ?? new EditSessionFile();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            SharedLog.Warning("Edit", $"读取编辑会话失败：{e.Message}");
        }
        return new EditSessionFile();
    }

    /// <summary>Atomic: written to .tmp, then moved over the old file.</summary>
    public void Save(string sha256, EditSessionFile session)
    {
        var dir = DirectoryOf(sha256);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(session, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Removes the whole directory; IO errors are only logged.</summary>
    public void Delete(string sha256)
    {
        try
        {
            var dir = DirectoryOf(sha256);
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SharedLog.Warning("Edit", $"删除编辑会话失败：{e.Message}");
        }
    }
}
