using System.Text;
using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Scraping;

/// <summary>Search words taken from where files are: their names and folders, whole and in parts, the likeliest first.</summary>
public static partial class NameTags
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>Folders above each file that count when several files are added, or when the root is not known.</summary>
    private const int MaxFolders = 2;

    /// <summary>FC2-PPV-1234567, 050422-001, 071319_870, SSIS-001, 300MIUM-123, T28-567.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:(?<fc2>FC2[-_ ]?(?:PPV[-_ ]?)?)(?<n>\d{5,8})|\d{6}[-_]\d{2,4}"
        + @"|(?<!-)(?:T28-\d{3}|(?:\d{3})?(?<prefix>[A-Za-z]{2,10})-(?!\d{6}[-_]\d)\d{2,7}))(?![A-Za-z0-9])", Opts)]
    private static partial Regex Code();

    /// <summary>Words before "-12" that make no code.</summary>
    private static readonly HashSet<string> NotCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "WEB", "AAC", "DDP", "DD", "DTS", "HDR", "MP", "EP", "CD", "DVD", "BD", "AC", "EAC", "FLAC", "HD", "UHD", "HEVC",
        "AVC", "SDR", "DV", "NF", "TOP", "PART", "DISC", "DISK", "VOL", "SEASON", "EPISODE",
    };

    // Dots and underscores are spaces by the time the next two are used.

    /// <summary>Picture, sound and release words; at the end of a name with the release group behind them.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:\d{3,4}[pi]|\d{3,4}x\d{3,4}|\d{2,3}\s?fps|[248]K|UHD|FHD|HD|x\s?26[45]|H\s?26[45]|HEVC|AVC|AV1|VP9"
        + @"|(?:8|10|12)\s?-?bits?|Hi10P|HDR10\+?|HDR|DV|DoVi|SDR"
        + @"|Blu-?ray|BDRip|BRRip|BDMV|BD|WEB-?DL|WEB-?Rip|WEB|HDTV|DVDRip|DVD|Remux|CHS|CHT"
        + @"|(?:DDP?|AAC|E?AC3|FLAC|DTS(?:-HD)?(?:\s?MA)?|TrueHD|Atmos)(?:\s?[1257]\s[01])?"
        + @"|REPACK|PROPER|UNRATED|iNTERNAL|AMZN|DSNP|HMAX)(?:-[A-Za-z0-9]+\s*$)?(?![A-Za-z0-9])"
        + "|全高清|超高清|超清|高清|蓝光|藍光|原盘|中文字幕|中字", Opts)]
    private static partial Regex Release();

    /// <summary>Season, episode and disc marks: they tell files of one work apart and find nothing.</summary>
    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:S\d{1,2}\s?E\d{1,4}(?:\s?-?\s?E\d{1,4})?|S\d{1,2}|(?:EP?|Episode|Season)\s?\d{1,4}|\d{1,2}x\d{2,3}"
        + @"|(?:CD|DISC|DISK|PT|PART)\d{1,2}|\d{1,3}v\d)(?![A-Za-z0-9])"
        + @"|第\s*(?:\d+|[一二三四五六七八九十百零两]+)\s*[集话話回季期]", Opts)]
    private static partial Regex Marks();

    /// <summary>A year alone finds nothing, however often it occurs; a film may be called one.</summary>
    [GeneratedRegex(@"^(?:19|20)\d{2}$")]
    private static partial Regex Year();

    private static readonly char[] Separators =
        [' ', '　', '[', ']', '(', ')', '{', '}', '【', '】', '（', '）', '「', '」', '『', '』', '《', '》', '〈', '〉', '〔', '〕', '［', '］', '｜', '@', '+', ',', '，', '、', ';', '；'];

    private static readonly char[] Edges = ['-', '–', '—', '~', '～', ':', '：', '·', '#', '!', '！', '\''];

    /// <param name="paths">The files to add; one alone brings every folder below <paramref name="root"/>, several bring up to two each.</param>
    /// <param name="root">The folder that was dropped or chosen; its own name does not count.</param>
    /// <returns>Without repeats: what occurs most first, then what is in a file's own name; years last.</returns>
    public static IReadOnlyList<string> Of(IReadOnlyList<string> paths, string? root = null)
    {
        var tags = new Dictionary<string, Tag>();
        var fallback = new List<string>();
        foreach (var path in paths)
        {
            var (name, folders) = Split(path, root, paths.Count == 1);
            Add(name, fromFile: true);
            foreach (var folder in folders)
                Add(folder, fromFile: false);
        }
        var ranked = tags.Values.OrderBy(t => t.Rank > 1 && Year().IsMatch(t.Text)).ThenByDescending(t => t.Count).ThenByDescending(t => t.FromFile).ThenBy(t => t.Rank).ThenBy(t => t.Order)
            .Select(t => t.Text).ToList();
        return ranked.Count > 0 ? ranked : fallback.Distinct().ToList();

        // A tag counts once for every file or folder name it is in.
        void Add(string name, bool fromFile)
        {
            if (name.Length == 0)
                return;
            var seen = new HashSet<string>();
            foreach (var (text, rank) in TagsOf(name))
            {
                var key = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
                if (!seen.Add(key))
                    continue;
                if (!tags.TryGetValue(key, out var tag))
                    tags[key] = tag = new Tag(text, tags.Count);
                tag.Count++;
                tag.FromFile |= fromFile;
                tag.Rank = Math.Min(tag.Rank, rank);
            }
            // "01.mp4" alone: better than no tag at all.
            if (seen.Count == 0)
                fallback.Add(name);
        }
    }

    private sealed class Tag(string text, int order)
    {
        public string Text { get; } = text;
        public int Order { get; } = order;
        public int Count { get; set; }
        public bool FromFile { get; set; }
        public int Rank { get; set; } = int.MaxValue;
    }

    /// <summary>A name's tags with their rank: codes, the guessed title, the whole name, its parts.</summary>
    private static IEnumerable<(string Text, int Rank)> TagsOf(string name)
    {
        var codes = new List<string>();
        var rest = Code().Replace(name, m =>
        {
            if (m.Groups["prefix"] is { Success: true } prefix && NotCodes.Contains(prefix.Value))
                return m.Value;
            codes.Add(m.Groups["fc2"].Success
                ? (m.Groups["fc2"].Value.Contains("PPV", StringComparison.OrdinalIgnoreCase) ? "FC2-PPV-" : "FC2-") + m.Groups["n"].Value
                : m.Value.ToUpperInvariant());
            return " ";
        });
        var parts = Parts(rest);
        if (codes.Count == 0 && parts.Count == 0)
            yield break;
        foreach (var code in codes)
            yield return (code, 0);
        if (codes.Count == 0)
        {
            // The parser takes what is behind the last dot for an extension.
            var title = MediaNameParser.Parse(name + ".mkv").Title;
            if (Parts(title).Count > 0)
                yield return (title, 1);
        }
        yield return (name, 2);
        foreach (var part in parts)
            yield return (part, 3);
    }

    private static List<string> Parts(string text)
    {
        text = text.Replace('.', ' ').Replace('_', ' ');
        text = Marks().Replace(Release().Replace(text, " "), " ");
        return text.Split(Separators, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim(Edges)).Where(p => !IsNoise(p)).ToList();
    }

    /// <summary>Single letters and signs, and counters ("01", "012").</summary>
    private static bool IsNoise(string part) => part.Length switch
    {
        0 => true,
        1 => char.IsAscii(part[0]) || !char.IsLetter(part[0]),
        2 => part.All(char.IsDigit),
        3 => part[0] == '0' && part.All(char.IsDigit),
        _ => false,
    };

    private static (string Name, IReadOnlyList<string> Folders) Split(string path, string? root, bool single)
    {
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return ("", []);
        var top = root?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        var below = top.Length > 0 && top.Length < parts.Length
                    && top.Zip(parts).All(p => p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase));
        // Without a root: neither the drive nor the server and share are names of anything.
        var skip = below ? top.Length : path.StartsWith(@"\\", StringComparison.Ordinal) ? 2 : parts[0].EndsWith(':') ? 1 : 0;
        var folders = parts[..^1].Skip(skip);
        if (!single || !below)
            folders = folders.TakeLast(MaxFolders);
        return (Path.GetFileNameWithoutExtension(parts[^1]).Trim(), folders.Select(f => f.Trim()).Reverse().ToList());
    }
}
