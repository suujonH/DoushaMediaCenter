using System.Security.Cryptography;
using System.Text;

namespace DoushaMediaEditor;

public static class EditorPaths
{
    public static string AppData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DoushaMediaEditor");

    public static string SettingsFile => Path.Combine(AppData, "settings.json");

    public static string LogFile => Path.Combine(AppData, "editor.log");

    public static string DefaultWorkingDirectory => Path.Combine(AppData, "temp");

    /// <summary>Session key of a file: path, size and modification time, so opening a big file never waits for a hash.</summary>
    public static string SessionKey(string path)
    {
        var f = new FileInfo(path);
        var text = $"{f.FullName.ToLowerInvariant()}|{(f.Exists ? f.Length : 0)}|{(f.Exists ? f.LastWriteTimeUtc.Ticks : 0)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    /// <summary>Deletes session directories untouched for two days (left behind by a crash).</summary>
    public static void CleanOldSessions(string workingDirectory)
    {
        try
        {
            var dir = Path.Combine(workingDirectory, "edit");
            if (!Directory.Exists(dir))
                return;
            foreach (var d in Directory.GetDirectories(dir))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-2))
                        Directory.Delete(d, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warning("Edit", $"删除旧会话失败：{e.Message}");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
