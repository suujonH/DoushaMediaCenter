using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Edit;

/// <summary>Edit sessions on disk: &lt;working dir&gt;/edit/&lt;sha&gt;/.</summary>
public sealed class EditSessionStore(Func<string> workingDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    // HasPendingEdits per file: (session.json write time, result).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Ticks, bool Pending)> _pending = new();

    /// <summary>A session was saved or deleted (the sha256); raised on the writing thread.</summary>
    public event Action<string>? Changed;

    public string DirectoryOf(string sha256) => Path.Combine(workingDirectory(), "edit", sha256);

    /// <summary>
    /// The file has selections with boxes that were not output yet (a replacement deletes the session). Such a file
    /// must not be queued until the edits are output or discarded.
    /// </summary>
    public bool HasPendingEdits(string sha256)
    {
        var file = new FileInfo(Path.Combine(DirectoryOf(sha256), "session.json"));
        if (!file.Exists)
            return false;
        var ticks = file.LastWriteTimeUtc.Ticks;
        if (_pending.TryGetValue(sha256, out var cached) && cached.Ticks == ticks)
            return cached.Pending;
        var pending = Load(sha256).Selections.Any(s => s.Boxes.Count > 0);
        _pending[sha256] = (ticks, pending);
        return pending;
    }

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
            Log.Warning("Edit", $"读取编辑会话失败：{e.Message}");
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
        Changed?.Invoke(sha256);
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
            Log.Warning("Edit", $"删除编辑会话失败：{e.Message}");
        }
        _pending.TryRemove(sha256, out _);
        Changed?.Invoke(sha256);
    }
}
