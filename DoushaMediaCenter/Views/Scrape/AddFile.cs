using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>A file to add. It can be shown and assigned while it is still being hashed.</summary>
/// <param name="path">Null when the file is recorded but not on this computer.</param>
/// <param name="recorded">Its SHA-256 once it is recorded; null when it cannot be read.</param>
internal sealed class AddFile(string name, string? path, string mime, Task<string?> recorded)
{
    public string Name { get; } = name;

    public string? Path { get; } = path;

    public string Mime { get; } = mime;

    public Task<string?> Recorded { get; } = recorded;

    public ItemKind Kind => MediaFile.KindOf(Mime);

    /// <summary>Null while it is being read, and when it cannot be.</summary>
    public string? Sha256 => Recorded.IsCompletedSuccessfully ? Recorded.Result : null;

    public bool IsUnreadable => Recorded.IsCompleted && Sha256 == null;

    /// <summary>What the name (for the season: else the folder's) says.</summary>
    public ParsedMediaName Parsed { get; } = Parse(name, path);

    public int Season { get; set; }

    public int Episode { get; set; }

    private static ParsedMediaName Parse(string name, string? path)
    {
        var parsed = MediaNameParser.Parse(name);
        if (parsed is { Episode: null, Code: null, Title.Length: <= 3 } && int.TryParse(parsed.Title, out var number))
            parsed = parsed with { Episode = number };
        if (parsed.Season == null && parsed.Code == null && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) is { Length: > 0 } folder)
        {
            // The parser takes a mark at the very start ("S02") for a name.
            parsed = parsed with { Season = MediaNameParser.Parse($"x {folder}.mkv").Season };
        }
        return parsed;
    }

    /// <summary>The media files at these places, folders with everything in them, in the order of their paths.</summary>
    public static IReadOnlyList<(string Path, string Mime)> Find(IEnumerable<string> paths)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var found = new List<(string, string)>();
        foreach (var path in paths.SelectMany(p =>
                     Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", options).Order(StringComparer.CurrentCultureIgnoreCase) : (IEnumerable<string>)[p]))
        {
            try
            {
                using var stream = File.OpenRead(path);
                var head = new byte[MimeType.HeadLength];
                var mime = MimeType.Detect(head.AsSpan(0, stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)), path);
                if (mime.StartsWith("video/") || mime.StartsWith("audio/") || mime.StartsWith("image/"))
                    found.Add((path, mime));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logging.Log.Warning("Library", $"Not readable: {path}: {e.Message}");
            }
        }
        return found;
    }

    /// <summary>The folder the search words start from: a dropped folder's own name is one.</summary>
    public static string? RootOf(IReadOnlyList<string> paths)
    {
        var parents = paths.Select(p => System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(p))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return parents.Count == 1 && paths.Any(Directory.Exists) ? parents[0] : null;
    }
}
