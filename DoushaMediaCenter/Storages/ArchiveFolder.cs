namespace DoushaMediaCenter.Storages;

/// <summary>The folder the user chose for a media inside the archive (Item.ArchiveFolder): relative, "/" between the parts.</summary>
public static class ArchiveFolder
{
    /// <summary>
    /// What was typed or picked as a relative folder. <paramref name="root"/> is the archive directory, null for object
    /// storage. Returns null and the reason when it cannot be used.
    /// </summary>
    public static string? Parse(string? root, string? text, out string? error)
    {
        error = null;
        var path = (text ?? "").Trim().Trim('"');
        if (root != null)
        {
            try
            {
                var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(rootFull, path)));
                if (full.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
                    path = "";
                else if (full.StartsWith(rootFull.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    path = full[(rootFull.TrimEnd('\\', '/').Length + 1)..];
                else
                {
                    error = $"必须在归档目录 {root} 里";
                    return null;
                }
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = "路径无效";
                return null;
            }
        }
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = "请选择或新建一个文件夹";
            return null;
        }
        // ".replaced" and the like belong to the app.
        if (parts.Any(p => p.StartsWith('.') || !IsName(p)))
        {
            error = "文件夹名称无效";
            return null;
        }
        return string.Join('/', parts);
    }

    /// <summary>Whether this can be the name of one folder.</summary>
    public static bool IsName(string name) => name.Length > 0 && ArchiveNaming.Sanitize(name) == name;
}
