using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Editable metadata fields (name, year, overview, genres, people…), shared by 添加媒体 and the item editor. Rarely
/// edited fields sit in a collapsed "更多" section. Images and seasons of the loaded metadata pass through unchanged.
/// </summary>
public sealed class MetadataEditor : UserControl
{
    private readonly TextBox _name = Box();
    private readonly TextBox _sortName = Box("留空则按名称排序");
    private readonly TextBox _year = Box(width: 90);
    private readonly TextBox _premiere = Box("yyyy-MM-dd", 130);
    private readonly TextBox _rating = Box("如 PG-13", 130);
    private readonly TextBox _community = Box("0–10", 90);
    private readonly TextBox _genres = Box("用逗号分隔");
    private readonly TextBox _studios = Box("用逗号分隔");
    private readonly TextBox _people = new()
    {
        AcceptsReturn = true, Height = 110, TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
        PlaceholderText = "每行一人：姓名 | 角色 | 类型（Actor/Director/Writer）",
    };
    private readonly TextBox _overview = new() { AcceptsReturn = true, Height = 110, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBox _providerIds = Box("如 Tmdb=603, Imdb=tt0133093");
    private readonly TextBlock _original = new() { Opacity = 0.6, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private ScrapedMetadata _loaded = new("", "");

    public MetadataEditor()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Row("名称", _name));
        panel.Children.Add(_original);
        panel.Children.Add(Row("年份", SettingsRow(_year, new TextBlock { Text = "首映", VerticalAlignment = VerticalAlignment.Center }, _premiere)));
        panel.Children.Add(Row("类型", _genres));
        panel.Children.Add(Row("简介", _overview));
        var more = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        more.Children.Add(Row("排序名", _sortName));
        more.Children.Add(Row("分级", SettingsRow(_rating, new TextBlock { Text = "评分", VerticalAlignment = VerticalAlignment.Center }, _community)));
        more.Children.Add(Row("制作公司", _studios));
        more.Children.Add(Row("演职员", _people));
        more.Children.Add(Row("来源 ID", _providerIds));
        panel.Children.Add(new Expander { Header = "更多", Content = more, HorizontalAlignment = HorizontalAlignment.Stretch });
        Content = panel;
    }

    /// <summary>Fills the fields; the metadata's images and seasons are kept for <see cref="Read"/>.</summary>
    public void Load(ScrapedMetadata m)
    {
        _loaded = m;
        _name.Text = m.Title;
        _original.Text = !string.IsNullOrWhiteSpace(m.OriginalTitle) && m.OriginalTitle != m.Title ? "原名：" + m.OriginalTitle : "";
        _original.IsVisible = _original.Text.Length > 0;
        _year.Text = (m.Year ?? m.PremiereDate?.Year)?.ToString() ?? "";
        _premiere.Text = m.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        _rating.Text = m.OfficialRating ?? "";
        _community.Text = m.CommunityRating?.ToString("0.#", CultureInfo.InvariantCulture) ?? "";
        _genres.Text = string.Join(", ", m.GenreList);
        _studios.Text = string.Join(", ", m.StudioList);
        _people.Text = string.Join("\n", m.PeopleList.Select(p => $"{p.Name} | {p.Role} | {p.Type}"));
        _overview.Text = m.Overview ?? "";
        _providerIds.Text = string.Join(", ", m.ProviderIdMap.Select(p => $"{p.Key}={p.Value}"));
    }

    /// <summary>Sort name (not part of scraped metadata); null when empty.</summary>
    public string? SortName
    {
        get => string.IsNullOrWhiteSpace(_sortName.Text) ? null : _sortName.Text.Trim();
        set => _sortName.Text = value ?? "";
    }

    public string NameText => _name.Text?.Trim() ?? "";

    /// <summary>The edited metadata. Invalid numbers and dates are dropped rather than rejected.</summary>
    public ScrapedMetadata Read()
    {
        DateOnly? premiere = DateOnly.TryParse(_premiere.Text, CultureInfo.InvariantCulture, out var d) ? d : null;
        int? year = int.TryParse(_year.Text, out var y) && y is > 1800 and < 3000 ? y : premiere?.Year;
        double? community = double.TryParse(_community.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? Math.Clamp(c, 0, 10) : null;
        var people = (_people.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Where(parts => parts[0].Length > 0)
            .Select(parts => new PersonInfo(parts[0], parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null,
                parts.Length > 2 && parts[2].Length > 0 ? parts[2] : "Actor"))
            .ToList();
        var ids = new Dictionary<string, string>();
        foreach (var pair in List(_providerIds.Text))
        {
            var i = pair.IndexOf('=');
            if (i > 0 && i < pair.Length - 1)
                ids[pair[..i].Trim()] = pair[(i + 1)..].Trim();
        }
        return _loaded with
        {
            Title = NameText,
            Year = year,
            PremiereDate = premiere,
            OfficialRating = Blank(_rating.Text),
            CommunityRating = community,
            Genres = List(_genres.Text),
            Studios = List(_studios.Text),
            People = people,
            Overview = Blank(_overview.Text),
            ProviderIds = ids,
        };
    }

    private static List<string> List(string? text) =>
        (text ?? "").Split([',', '，', '、', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static TextBox Box(string? watermark = null, double width = double.NaN) =>
        new() { PlaceholderText = watermark, Width = width, HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };

    private static Control SettingsRow(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.AddRange(children);
        return panel;
    }

    private static Control Row(string label, Control editor)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("76,*") };
        var text = new TextBlock { Text = label, VerticalAlignment = editor is TextBox { AcceptsReturn: true } ? VerticalAlignment.Top : VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        grid.Children.Add(text);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }
}
