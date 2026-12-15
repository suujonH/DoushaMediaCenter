using System.Text;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Storages;

/// <summary>
/// Computes the archive-relative path of a file purely from DB data (library tree), never from the disk.
/// </summary>
public static class ArchiveNaming
{
    private const int MaxSegment = 100;

    private static readonly Regex SeasonPattern = new(
        @"第\s*(\d+)\s*季|\bSeason\s*(\d+)\b|\bS\s*(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <param name="chain">The item using the file and its ancestors, nearest first; empty = 未分类.</param>
    /// <param name="position">1-based position of the video among the video children of its parent.</param>
    /// <param name="videoCount">Videos under the same parent; a media holding just one directly is a movie.</param>
    public static string RelativePath(string uid, string extension, IReadOnlyList<ItemRecord> chain, int position, int videoCount = 0)
    {
        var path = DefaultPath(uid, extension, chain, position, videoCount);
        // The folder chosen for the media takes the place of the one named after it.
        return chain.Count > 0 && chain[0].LibraryId != LibraryStore.UnsortedId && chain[^1].ArchiveFolder is { } folder
            ? folder + path[path.IndexOf('/')..] : path;
    }

    /// <summary>The folder of a media (an item directly in a library) inside the archive.</summary>
    public static string FolderOf(ItemRecord media) => media.ArchiveFolder ?? Title(media);

    private static string DefaultPath(string uid, string extension, IReadOnlyList<ItemRecord> chain, int position, int videoCount)
    {
        var ext = NormalizeExtension(extension);

        if (chain.Count == 0 || chain[0].LibraryId == LibraryStore.UnsortedId)
            return $"未分类/{Sanitize(uid)}{ext}";

        var video = chain[0];
        if (chain.Count == 1)
        {
            var t = Title(video);
            return $"{t}/{t}{ext}";
        }

        // media = topmost Collection; group = nearest Session above the video.
        ItemRecord? media = null, group = null;
        for (var i = chain.Count - 1; i >= 1; i--)
            if (chain[i].Kind == ItemKind.Collection) { media = chain[i]; break; }
        for (var i = 1; i < chain.Count; i++)
            if (chain[i].Kind == ItemKind.Session) { group = chain[i]; break; }

        var e = Math.Max(position, 1).ToString("00");

        if (media is null && group is null)
        {
            // Nothing to organise under: treat like a top-level video.
            var t = Title(video);
            return $"{t}/{t}{ext}";
        }

        if (media is null)
        {
            // Rule 6: the group stands in for the media.
            var g = Title(group!);
            return $"{g}/{g} - {e}{ext}";
        }

        var m = Title(media);
        // A movie: the media holds its one video directly.
        if (group is null && chain[1] == media && videoCount == 1)
            return $"{m}/{m}{ext}";
        if (group is null)
            return $"{m}/{m} - {e}{ext}";

        if (SeasonOf(group) is { } s)
        {
            var sn = s.ToString("00");
            return $"{m}/Season {sn}/{Sanitize($"{Raw(media)} - S{sn}E{e}")}{ext}";
        }

        var gn = Sanitize(group.Name);
        return $"{m}/{gn}/{Sanitize($"{Raw(media)} - {group.Name} - {e}")}{ext}";
    }

    public static string Sanitize(string segment)
    {
        var sb = new StringBuilder(segment.Length);
        foreach (var c in segment)
            sb.Append(char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c);
        // Collapse whitespace runs, then trim spaces and trailing dots.
        var s = Regex.Replace(sb.ToString(), @"\s+", " ").Trim(' ');
        if (s.Length > MaxSegment) s = s[..MaxSegment];
        s = s.TrimEnd('.', ' ').TrimStart(' ');
        return s.Length == 0 ? "_" : s;
    }

    public static int? SeasonOf(ItemRecord group)
    {
        if (group.Number is { } n) return n;
        var match = SeasonPattern.Match(group.Name);
        if (!match.Success) return null;
        for (var i = 1; i <= 3; i++)
            if (match.Groups[i].Success && int.TryParse(match.Groups[i].Value, out var v)) return v;
        return null;
    }

    // Segment text of "Name (Year)" before sanitizing.
    private static string Raw(ItemRecord item) => item.Year is { } y ? $"{item.Name} ({y})" : item.Name;

    private static string Title(ItemRecord item) => Sanitize(Raw(item));

    private static string NormalizeExtension(string extension)
    {
        var ext = extension.Trim().ToLowerInvariant();
        if (ext.Length == 0) return "";
        return ext[0] == '.' ? ext : "." + ext;
    }
}
