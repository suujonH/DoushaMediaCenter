using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Scraping;

/// <summary>Makes the title of a MetaTube work, from a template like "{番号} {标题}".</summary>
public static partial class TitleTemplate
{
    public const string Default = "{番号} {标题}";

    public const string NumberName = "番号", TitleName = "标题";

    /// <summary>What can be in braces; anything else stays as it is written.</summary>
    public static IReadOnlyList<string> Names { get; } = [NumberName, TitleName, "制作公司", "厂牌", "系列", "导演", "演员", "年份", "日期", "网站"];

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\(\s*\)|\[\s*\]|（\s*）|【\s*】|「\s*」|《\s*》")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    /// <summary>The title; null when nothing of it is known. The number is not said twice when the site's title has it already.</summary>
    public static string? Format(string? template, IReadOnlyDictionary<string, string?> values)
    {
        if (string.IsNullOrWhiteSpace(template))
            template = Default;
        var used = Placeholder().Matches(template).Select(m => m.Groups[1].Value).ToHashSet();
        var (number, title) = (values.GetValueOrDefault(NumberName)?.Trim() ?? "", values.GetValueOrDefault(TitleName)?.Trim() ?? "");
        if (number.Length > 0 && used.Contains(NumberName) && used.Contains(TitleName))
        {
            if (title.StartsWith(number, StringComparison.OrdinalIgnoreCase))
                title = title[number.Length..].Trim();
            else if (title.Contains(number, StringComparison.OrdinalIgnoreCase))
                number = "";
        }
        var (missing, found) = (false, false);
        var text = Placeholder().Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            if (!Names.Contains(name))
                return m.Value;
            var value = name switch { NumberName => number, TitleName => title, _ => values.GetValueOrDefault(name)?.Trim() ?? "" };
            (missing, found) = (missing || value.Length == 0, found || value.Length > 0);
            return value;
        });
        if (!found)
            return null;
        if (missing)
            // What stood around it goes too.
            text = EmptyBrackets().Replace(text, "").Trim(' ', '-', '_', '·', '|', ',', '，', '/');
        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? null : text;
    }
}
