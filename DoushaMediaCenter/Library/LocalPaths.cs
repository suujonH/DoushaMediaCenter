using System.Collections.Concurrent;

namespace DoushaMediaCenter.Library;

/// <summary>
/// Where each file was last seen this session (File rows are path-independent), so later steps such as 确认编码 can
/// read the local original without asking for it again.
/// </summary>
public static class LocalPaths
{
    private static readonly ConcurrentDictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase);

    public static void Remember(string sha256, string path) => Paths[sha256] = path;

    /// <summary>The last path seen for this content, if the file is still there.</summary>
    public static string? Find(string sha256) =>
        Paths.TryGetValue(sha256, out var path) && File.Exists(path) ? path : null;
}
