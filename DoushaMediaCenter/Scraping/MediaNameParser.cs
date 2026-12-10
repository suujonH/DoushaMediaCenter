using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Scraping;

/// <summary>What could be read from a media file name; every part but Title may be missing.</summary>
public sealed record ParsedMediaName(string Title, int? Year, int? Season, int? Episode, string? Code);

/// <summary>Guesses title, year, season/episode and JAV-style product code from a file name or path.</summary>
public static partial class MediaNameParser
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string Num = "([0-9]+|[一二三四五六七八九十百零两]+)";

    [GeneratedRegex(@"^\s*(?:\[[^\]]*\]|【[^】]*】)\s*")]
    private static partial Regex LeadingGroup();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S(\d{1,2})\s?E(\d{1,4})(?!\d)", Opts)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(\d{1,2})x(\d{2,3})(?![A-Za-z0-9])", Opts)]
    private static partial Regex CrossEpisode();

    [GeneratedRegex("第\\s*" + Num + "\\s*[集话話回]")]
    private static partial Regex ChineseEpisode();

    [GeneratedRegex("第\\s*" + Num + "\\s*季")]
    private static partial Regex ChineseSeason();

    [GeneratedRegex(@"(?<![A-Za-z0-9])Season\s*(\d{1,2})(?![A-Za-z0-9])", Opts)]
    private static partial Regex EnglishSeason();

    [GeneratedRegex(@"(?<![A-Za-z0-9])S(\d{1,2})(?![A-Za-z0-9])", Opts)]
    private static partial Regex ShortSeason();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:EP\s?|E)(\d{1,4})(?![A-Za-z0-9])", Opts)]
    private static partial Regex ShortEpisode();

    [GeneratedRegex(@"(?<=\s)-\s+(\d{1,3})(?:v\d)?(?![A-Za-z0-9])", Opts)]
    private static partial Regex AnimeEpisode();

    [GeneratedRegex(@"\[(\d{1,3})(?:v\d)?\]", Opts)]
    private static partial Regex BracketEpisode();

    [GeneratedRegex(@"[\(\[（【]\s*((?:19|20)\d{2})\s*[\)\]）】]")]
    private static partial Regex BracketYear();

    [GeneratedRegex(@"(?<![A-Za-z0-9])((?:19|20)\d{2})(?![A-Za-z0-9])")]
    private static partial Regex YearToken();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(FC2[- ]?PPV[- ]?\d{6,8}|[A-Za-z]{2,6}-\d{2,7})(?![A-Za-z0-9])", Opts)]
    private static partial Regex ProductCode();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:\d{3,4}[pi]|4K|UHD|FHD|HD|x264|x265|H\s?26[45]|HEVC|AVC|AV1|VP9|10bit|8bit|Hi10P|HDR10\+?|HDR|DV|DoVi|SDR"
        + @"|Blu-?ray|BDRip|BRRip|BD|WEB-?DL|WEBRip|WEB|HDTV|DVDRip|DVD|Remux"
        + @"|AAC|AC3|EAC3|DDP?|DTS(?:-HD)?|TrueHD|Atmos|FLAC|(?:(?:DDP?|AAC|AC3|EAC3|FLAC|DTS|TrueHD)\s?)?[1257] [01]"
        + @"|REPACK|PROPER|EXTENDED|UNRATED|iNTERNAL|NF|AMZN|DSNP|HMAX)(?![A-Za-z0-9])", Opts)]
    private static partial Regex ReleaseTag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static readonly HashSet<string> NotCodePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "WEB", "AAC", "DDP", "DD", "DTS", "HDR", "MP", "EP", "CD", "DVD", "BD", "AC", "EAC", "FLAC", "HD", "UHD", "HEVC",
        "AVC", "SDR", "DV", "NF", "TOP", "PART", "DISC", "DISK", "VOL",
    };

    public static ParsedMediaName Parse(string fileNameOrPath)
    {
        var name = fileNameOrPath ?? "";
        var slash = name.TrimEnd('/', '\\').LastIndexOfAny(['/', '\\']);
        name = name.TrimEnd('/', '\\');
        if (slash >= 0)
            name = name[(slash + 1)..];
        name = StripExtension(name);

        while (true)
        {
            var lead = LeadingGroup().Match(name);
            if (!lead.Success || lead.Length == 0)
                break;
            name = name[lead.Length..];
        }

        var text = name.Replace('.', ' ').Replace('_', ' ');
        var cuts = new List<int>();

        int? season = null, episode = null;
        var se = SeasonEpisode().Match(text);
        var cross = CrossEpisode().Match(text);
        if (se.Success)
        {
            season = int.Parse(se.Groups[1].Value);
            episode = int.Parse(se.Groups[2].Value);
            AddCut(cuts, se.Index);
        }
        else if (cross.Success)
        {
            season = int.Parse(cross.Groups[1].Value);
            episode = int.Parse(cross.Groups[2].Value);
            AddCut(cuts, cross.Index);
        }
        else
        {
            var ce = ChineseEpisode().Match(text);
            if (ce.Success)
            {
                episode = ParseNumber(ce.Groups[1].Value);
                AddCut(cuts, ce.Index);
            }
            else
            {
                var ee = AnimeEpisode().Match(text);
                if (!ee.Success)
                    ee = ShortEpisode().Match(text);
                if (ee.Success && ee.Index > 0)
                {
                    episode = int.Parse(ee.Groups[1].Value);
                    AddCut(cuts, ee.Index);
                }
                else
                {
                    var be = BracketEpisode().Match(text);
                    if (be.Success && be.Index > 0)
                    {
                        episode = int.Parse(be.Groups[1].Value);
                        AddCut(cuts, be.Index);
                    }
                }
            }

            var cs = ChineseSeason().Match(text);
            if (cs.Success)
            {
                season = ParseNumber(cs.Groups[1].Value);
                AddCut(cuts, cs.Index);
            }
            else
            {
                var es = EnglishSeason().Match(text);
                if (!es.Success)
                    es = ShortSeason().Match(text);
                if (es.Success && es.Index > 0)
                {
                    season = int.Parse(es.Groups[1].Value);
                    AddCut(cuts, es.Index);
                }
            }
        }

        // A product code only counts when the name is not an episode.
        string? code = null;
        var codeSpan = (Start: -1, End: -1);
        if (season is null && episode is null)
        {
            foreach (Match m in ProductCode().Matches(text))
            {
                var prefix = m.Value.Split('-', ' ')[0];
                if (NotCodePrefixes.Contains(prefix) && !prefix.Equals("FC2", StringComparison.OrdinalIgnoreCase))
                    continue;
                code = NormalizeCode(m.Value);
                codeSpan = (m.Index, m.Index + m.Length);
                AddCut(cuts, m.Index == 0 ? m.Index + m.Length : m.Index, allowZero: false);
                break;
            }
        }

        int? year = null;
        var by = BracketYear().Match(text);
        if (by.Success && by.Index > 0)
        {
            year = int.Parse(by.Groups[1].Value);
            AddCut(cuts, by.Index);
        }
        else
        {
            Match? last = null;
            foreach (Match m in YearToken().Matches(text))
            {
                if (m.Index == 0 || (m.Index >= codeSpan.Start && m.Index < codeSpan.End))
                    continue;
                last = m;
            }

            if (last is not null)
            {
                year = int.Parse(last.Groups[1].Value);
                AddCut(cuts, last.Index);
            }
        }

        var tag = ReleaseTag().Match(text);
        if (tag.Success)
            AddCut(cuts, tag.Index);

        foreach (var open in new[] { '[', '(', '【', '（' })
            AddCut(cuts, text.IndexOf(open));

        var cut = cuts.Count > 0 ? cuts.Min() : text.Length;
        var title = Clean(text[..cut]);
        if (code is not null && title.Equals(code, StringComparison.OrdinalIgnoreCase))
            title = code;
        if (title.Length == 0)
            title = code ?? Clean(text);
        if (title.Length == 0)
            title = Clean(name);
        return new ParsedMediaName(title, year, season, episode, code);
    }

    private static void AddCut(List<int> cuts, int index, bool allowZero = false)
    {
        if (index > 0 || (allowZero && index == 0))
            cuts.Add(index);
    }

    private static string NormalizeCode(string raw)
    {
        var upper = raw.ToUpperInvariant().Replace(' ', '-');
        if (upper.StartsWith("FC2", StringComparison.Ordinal))
            upper = Regex.Replace(upper, @"^FC2-?PPV-?", "FC2-PPV-");
        return upper;
    }

    private static string StripExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1)
            return name;
        var ext = name[(dot + 1)..];
        var plausible = ext.Length is >= 2 and <= 4 && ext.All(char.IsAsciiLetterOrDigit) && ext.Any(char.IsAsciiLetter);
        return plausible ? name[..dot] : name;
    }

    private static string Clean(string s)
    {
        s = Spaces().Replace(s, " ").Trim();
        return s.Trim(' ', '-', '–', '—', ':', ',', ';', '|', '·', '[', ']', '(', ')', '【', '】', '（', '）');
    }

    private static int ParseNumber(string s)
    {
        if (int.TryParse(s, out var n))
            return n;
        // Chinese numerals up to 999: 二, 十, 十二, 二十, 二十三, 一百零五
        var total = 0;
        var current = 0;
        foreach (var c in s)
        {
            switch (c)
            {
                case '百':
                    total += (current == 0 ? 1 : current) * 100;
                    current = 0;
                    break;
                case '十':
                    total += (current == 0 ? 1 : current) * 10;
                    current = 0;
                    break;
                case '零':
                    break;
                default:
                    current = "一二三四五六七八九".IndexOf(c) + 1;
                    if (c == '两')
                        current = 2;
                    break;
            }
        }

        return total + current;
    }
}
