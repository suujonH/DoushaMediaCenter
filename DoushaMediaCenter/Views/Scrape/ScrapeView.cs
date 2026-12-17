using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>
/// 刮削: the search page, then a wall of everything found, from which the sources to record are chosen; at the end their
/// complete data is fetched.
/// </summary>
internal sealed class ScrapeView : UserControl
{
    private const double CardWidth = 160, PosterWidth = 138, PosterHeight = 202;
    private const int MaxTags = 30;

    private readonly ScrapeSearcher _searcher;
    // As they were left the last time, until the program ends.
    private static bool _useTmdb = true, _useMetaTube = true;

    private readonly CheckBox _tmdb = new() { Content = "TMDB", IsChecked = _useTmdb }, _metaTube = new() { Content = "MetaTube", IsChecked = _useMetaTube };
    private readonly TextBox _query = new() { PlaceholderText = "名称或番号" };
    private readonly WrapPanel _tags = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _form;
    private readonly StackPanel _searching;
    private readonly TextBlock _progress = Ui.Gray();
    private readonly TextBlock _searchProblem = new() { Foreground = Ui.Red, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _toChosen;
    private readonly Control _searchPage, _resultPage;

    private readonly TextBlock _found = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _problem = new() { Foreground = Ui.Red, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _groupBar = new() { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(4, 0, 0, 8) };
    private readonly WrapPanel _wall = new() { ItemSpacing = 10, LineSpacing = 10, Margin = new Thickness(4) };
    private readonly ScrollViewer _wallScroll;
    private readonly StackPanel _chosenList = new() { Spacing = 8 };
    private readonly ObservableCollection<SourceHit> _chosen = [];
    private readonly Dictionary<(string, string), (Button Card, Control Mark, SourceHit Hit)> _cards = [];
    private readonly Dictionary<(string, string), FetchedSource> _fetched = [];
    private readonly Button _next;
    private readonly ProgressBar _fetching = new() { IsIndeterminate = true, Width = 120, MinWidth = 0, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private CancellationTokenSource? _busy;
    // The choice is the one made by itself, which the next search may replace.
    private bool _suggested = true;
    private bool _choosing;

    /// <param name="tags">The likeliest first; it is in the box from the start.</param>
    /// <param name="next">Text of the button that takes the chosen sources.</param>
    public ScrapeView(LibraryService service, IReadOnlyList<string> tags, string next)
    {
        _searcher = new ScrapeSearcher(service);
        _next = Ui.Button(next, () => _ = FetchAsync(), accent: true);
        _toChosen = Ui.Small("", () => Show(_resultPage!));
        _toChosen.IsVisible = false;
        _searching = new StackPanel
        {
            Spacing = 8, IsVisible = false,
            Children =
            {
                new ProgressBar { IsIndeterminate = true },
                new DockPanel { Children = { Ui.Small("取消", () => _busy?.Cancel()).Right(), _progress } },
            },
        };

        _tmdb.IsCheckedChanged += (_, _) => _useTmdb = _tmdb.IsChecked == true;
        _metaTube.IsCheckedChanged += (_, _) => _useMetaTube = _metaTube.IsChecked == true;
        // Typing something else lets go of the tag.
        _query.TextChanged += (_, _) =>
        {
            foreach (var other in _tags.Children.OfType<ToggleButton>())
                if (other.IsChecked == true && (string?)other.Tag != _query.Text)
                    other.IsChecked = false;
        };
        foreach (var tag in tags.Take(MaxTags))
            _tags.Children.Add(TagButton(tag));
        _tags.IsVisible = tags.Count > 0;
        if (tags.Count > 0)
            ((ToggleButton)_tags.Children[0]).IsChecked = true;

        _form = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Ui.Row(_tmdb, _metaTube), _tags,
                new DockPanel { HorizontalSpacing = 8, Children = { Ui.Button("搜索", () => _ = SearchAsync(), accent: true).Right(), _query } },
            },
        };
        _searchPage = new DockPanel
        {
            Children =
            {
                new StackPanel { Margin = new Thickness(16, 10), HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Button("取消", () => Canceled?.Invoke()) } }.Bottom(),
                new ScrollViewer
                {
                    Content = new StackPanel { Spacing = 14, MaxWidth = 720, Margin = new Thickness(24, 48, 24, 24), Children = { _form, _searching, _searchProblem, _toChosen } },
                },
            },
        };

        _wallScroll = new ScrollViewer { Content = _wall };
        _resultPage = new DockPanel
        {
            Margin = new Thickness(16, 10),
            Children =
            {
                new DockPanel { HorizontalSpacing = 12, Margin = new Thickness(0, 0, 0, 10), Children = { Ui.Small("返回搜索", () => Show(_searchPage)).Left(), _found } }.Top(),
                _groupBar.Top(),
                new DockPanel
                {
                    HorizontalSpacing = 12, Margin = new Thickness(0, 10, 0, 0),
                    Children = { Ui.Row(Ui.Button("取消", CancelFetchOrClose), _next).Right(), _fetching.Left(), _problem },
                }.Bottom(),
                new Border
                {
                    BorderThickness = new Thickness(1, 0, 0, 0), [!Border.BorderBrushProperty] = Ui.Line,
                    Child = new DockPanel
                    {
                        Margin = new Thickness(14, 0, 0, 0), Width = 340,
                        Children = { new TextBlock { Text = "来源", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 10) }.Top(), new ScrollViewer { Content = _chosenList } },
                    },
                }.Right(),
                _wallScroll,
            },
        };
        Content = _searchPage;
        _chosen.CollectionChanged += (_, _) => ShowChosen();
        ShowChosen();
        DetachedFromVisualTree += (_, _) => _busy?.Cancel();
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(FocusPage, DispatcherPriority.Loaded);
    }

    /// <summary>The complete sources as they were chosen, whether they are series, and one line per source that failed.</summary>
    public event Action<IReadOnlyList<FetchedSource>, bool, IReadOnlyList<string>>? Fetched;

    public event Action? Canceled;

    /// <summary>Enter.</summary>
    public void Accept() => _ = Content == _searchPage ? SearchAsync() : FetchAsync();

    /// <summary>Esc: stops what is running, else goes back to the search; false when there is nothing to go back to.</summary>
    public bool Back()
    {
        if (_busy != null)
            _busy.Cancel();
        else if (Content == _resultPage)
            Show(_searchPage);
        else
            return false;
        return true;
    }

    private void CancelFetchOrClose()
    {
        if (_busy != null)
            _busy.Cancel();
        else
            Canceled?.Invoke();
    }

    private void Show(Control page)
    {
        Content = page;
        _toChosen.IsVisible = _chosen.Count > 0;
        _toChosen.Content = $"已选 {_chosen.Count} 个来源";
        _searchProblem.Text = "";
        Dispatcher.UIThread.Post(FocusPage, DispatcherPriority.Loaded);
    }

    private void FocusPage()
    {
        if (Content != _searchPage)
        {
            _wallScroll.Focus();
            return;
        }
        _query.Focus();
        _query.SelectAll();
    }

    private ToggleButton TagButton(string tag)
    {
        var button = new ToggleButton
        {
            Content = new TextBlock { Text = tag, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis }, Tag = tag, FontSize = 12, Padding = new Thickness(12, 4),
            CornerRadius = new CornerRadius(14),
        };
        button.IsCheckedChanged += (_, _) =>
        {
            if (button.IsChecked == true)
                _query.Text = tag;
        };
        return button;
    }

    // Search

    private async Task SearchAsync()
    {
        var query = _query.Text?.Trim() ?? "";
        if (_busy != null || query.Length == 0)
            return;
        if (_tmdb.IsChecked != true && _metaTube.IsChecked != true)
        {
            _searchProblem.Text = "请选择刮削器";
            return;
        }
        using var busy = _busy = new CancellationTokenSource();
        _searchProblem.Text = "";
        _progress.Text = "正在搜索…";
        _searching.IsVisible = true;
        _form.IsEnabled = _toChosen.IsEnabled = false;
        try
        {
            var found = await _searcher.SearchAsync(query, _tmdb.IsChecked == true, _metaTube.IsChecked == true, new Progress<string>(text => _progress.Text = text), busy.Token);
            if (found.Hits.Count == 0)
            {
                _searchProblem.Text = string.Join("\n", found.Failures.Prepend("没有结果"));
                return;
            }
            ShowWall(query, found);
            Show(_resultPage);
        }
        catch (OperationCanceledException) when (busy.IsCancellationRequested)
        {
        }
        finally
        {
            _busy = null;
            _searching.IsVisible = false;
            _form.IsEnabled = _toChosen.IsEnabled = true;
            if (Content == _searchPage)
                FocusPage();
        }
    }

    // Results

    private void ShowWall(string query, SearchOutcome found)
    {
        _found.Text = $"“{query}” · {found.Hits.Count} 个结果";
        ShowProblem(found.Failures);
        _cards.Clear();
        _wall.Children.Clear();
        foreach (var hit in found.Hits)
            _wall.Children.Add(Card(hit));
        _wallScroll.Offset = default;

        var groups = HitGroups.Of(found.Hits);
        _groupBar.Children.Clear();
        var kinds = found.Hits.GroupBy(h => h.Kind).ToList();
        foreach (var kind in kinds)
            // Films and series cannot be chosen together.
            _groupBar.Children.Add(GroupButton("全部" + (kinds.Count == 1 ? "" : kind.Key == ScrapeKind.Series ? "剧集" : "电影"), kind.ToList()));
        foreach (var group in groups)
            _groupBar.Children.Add(GroupButton(group.Name, group.Hits));
        if (_suggested)
            Choose(groups.Count > 0 ? groups[0].Hits : []);
        MarkCards();
    }

    private ToggleButton GroupButton(string name, IReadOnlyList<SourceHit> hits)
    {
        var button = new ToggleButton
        {
            Content = new TextBlock { Text = $"{name} · {hits.Count}", MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis }, Tag = hits, FontSize = 12,
            Padding = new Thickness(12, 4), CornerRadius = new CornerRadius(14),
        };
        button.Click += (_, _) =>
        {
            if (_busy == null)
            {
                ShowProblem([]);
                _suggested = false;
                Choose(hits);
            }
            MarkCards();
        };
        return button;
    }

    /// <summary>Exactly these and nothing else.</summary>
    private void Choose(IReadOnlyList<SourceHit> hits)
    {
        _choosing = true;
        _chosen.Clear();
        foreach (var hit in hits)
            _chosen.Add(hit);
        _choosing = false;
        ShowChosen();
    }

    private void ShowProblem(IReadOnlyList<string> lines)
    {
        _problem.Foreground = Ui.Red;
        _problem.Text = string.Join("；", lines);
        ToolTip.SetTip(_problem, lines.Count == 0 ? null : string.Join("\n", lines));
    }

    private static (string Provider, string Id) KeyOf(SourceHit hit) => (hit.Provider, hit.Result.Id);

    private Control Card(SourceHit hit)
    {
        var mark = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6), IsVisible = false, [!Border.BackgroundProperty] = Ui.Accent,
            Child = new PathIcon { Width = 12, Height = 12, Foreground = Brushes.White, Data = Geometry.Parse(Ui.CheckPath) },
        };
        var card = new Button
        {
            Padding = new Thickness(5), BorderThickness = new Thickness(2), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Top,
            Content = new StackPanel
            {
                Width = CardWidth, Spacing = 4,
                Children =
                {
                    new Panel { HorizontalAlignment = HorizontalAlignment.Center, Children = { Poster(hit, PosterWidth, PosterHeight), mark } },
                    new DockPanel
                    {
                        HorizontalSpacing = 4,
                        Children =
                        {
                            Ui.OpenPage(hit.Result.Url).Right(),
                            new StackPanel
                            {
                                Spacing = 4,
                                Children =
                                {
                                    new TextBlock { Text = hit.Result.Title, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 },
                                    Ui.Gray(string.Join(" · ", new[] { hit.Result.Year?.ToString(), hit.ProviderName }.OfType<string>())),
                                },
                            },
                        },
                    },
                },
            },
        };
        ToolTip.SetTip(card, new TextBlock
        {
            Text = string.Join("\n", new[] { hit.Result.Title, hit.Result.OriginalTitle, hit.Result.Overview }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()),
            TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
        });
        card.Click += (_, _) => Toggle(hit);
        _cards[KeyOf(hit)] = (card, mark, hit);
        return card;
    }

    private static Control Poster(SourceHit hit, double width, double height)
    {
        var none = Ui.Gray(width < 100 ? "" : "无封面");
        none.HorizontalAlignment = HorizontalAlignment.Center;
        none.IsVisible = hit.PosterPath == null;
        var image = new Image { Stretch = Stretch.Uniform };
        _ = LoadAsync();
        return new Border
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(4), ClipToBounds = true,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("SystemControlBackgroundBaseLowBrush"), Child = new Panel { Children = { none, image } },
        };

        async Task LoadAsync()
        {
            image.Source = await Thumbnails.FromFileAsync(hit.PosterPath, 300);
            none.IsVisible = image.Source == null;
        }
    }

    private void Toggle(SourceHit hit)
    {
        if (_busy != null)
            return;
        ShowProblem([]);
        _suggested = false;
        if (_chosen.FirstOrDefault(c => KeyOf(c) == KeyOf(hit)) is { } there)
            _chosen.Remove(there);
        else if (_chosen.Count > 0 && _chosen[0].Kind != hit.Kind)
            ShowProblem(["电影和剧集不能一起选"]);
        else
            _chosen.Add(hit);
    }

    private void MarkCards()
    {
        foreach (var (key, (card, mark, hit)) in _cards)
        {
            mark.IsVisible = _chosen.Any(c => KeyOf(c) == key);
            if (mark.IsVisible)
                card[!BorderBrushProperty] = Ui.Accent;
            else
                card.BorderBrush = Brushes.Transparent;
            card.Opacity = _chosen.Count > 0 && _chosen[0].Kind != hit.Kind ? 0.4 : 1;
        }
        var chosen = _chosen.Select(KeyOf).ToHashSet();
        foreach (var button in _groupBar.Children.OfType<ToggleButton>())
            button.IsChecked = chosen.SetEquals(((IReadOnlyList<SourceHit>)button.Tag!).Select(KeyOf));
    }

    private void ShowChosen()
    {
        if (_choosing)
            return;
        _chosenList.Children.Clear();
        foreach (var hit in _chosen)
        {
            _chosenList.Children.Add(new DockPanel
            {
                HorizontalSpacing = 10,
                Children =
                {
                    Poster(hit, 48, 70).Left(),
                    new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.OpenPage(hit.Result.Url), Ui.Sign(Ui.CrossPath, "移除", () => Toggle(hit)) } }.Right(),
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center, Spacing = 2,
                        Children =
                        {
                            new TextBlock { Text = hit.Result.Title, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis },
                            Ui.Gray(hit.ProviderName),
                        },
                    },
                },
            });
        }
        _next.IsEnabled = _chosen.Count > 0;
        MarkCards();
    }

    // Fetch

    private async Task FetchAsync()
    {
        if (_busy != null || _chosen.Count == 0)
            return;
        using var busy = _busy = new CancellationTokenSource();
        var chosen = _chosen.ToList();
        var failures = new List<string>();
        _fetching.IsVisible = true;
        _next.IsEnabled = _chosenList.IsEnabled = false;
        ShowProblem([]);
        _problem[!TextBlock.ForegroundProperty] = ChoiceBox.Gray;
        try
        {
            // Each by itself: a source fetched before is not asked again.
            await Task.WhenAll(chosen.Where(h => !_fetched.ContainsKey(KeyOf(h))).Select(async hit =>
            {
                var progress = new Progress<string>(text =>
                {
                    if (_busy == busy)
                        _problem.Text = text;
                });
                var (sources, failed) = await _searcher.FetchAsync([KeyOf(hit)], progress, busy.Token);
                failures.AddRange(failed);
                if (sources.Count > 0)
                    _fetched[KeyOf(hit)] = sources[0];
            }));
        }
        catch (OperationCanceledException) when (busy.IsCancellationRequested)
        {
        }
        finally
        {
            _busy = null;
            _fetching.IsVisible = false;
            _next.IsEnabled = _chosenList.IsEnabled = true;
            ShowProblem(failures);
        }
        if (busy.IsCancellationRequested)
            return;
        var fetched = chosen.Select(h => _fetched.GetValueOrDefault(KeyOf(h))).OfType<FetchedSource>().DistinctBy(s => s.Scrape.SourceKey).ToList();
        if (fetched.Count > 0)
            Fetched?.Invoke(fetched, chosen[0].Kind == ScrapeKind.Series, failures);
    }
}
