using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 添加媒体: pick files (left), then scrape (自动: site + search pre-filled from the file name, or an id) or type the
/// metadata (手动), check the preview, and save. Series files are matched to episodes by their SxxEyy.
/// </summary>
public sealed class AddMediaWindow : ChromeWindow
{
    private readonly LibraryService _service;
    private readonly ObservableCollection<FileRow> _files = [];
    private readonly ListBox _fileList;
    private readonly CheckBox _showAdded = new() { Content = "显示已入库的文件", FontSize = 12 };
    private readonly ComboBox _target = new() { MinWidth = 320 };
    private readonly RadioButton _auto = new() { Content = "自动", GroupName = "mode", IsChecked = true };
    private readonly RadioButton _manual = new() { Content = "手动", GroupName = "mode" };
    private readonly ComboBox _site = new() { MinWidth = 180 };
    private readonly TextBox _query = new() { PlaceholderText = "搜索名称", MinWidth = 220 };
    private readonly TextBox _year = new() { PlaceholderText = "年份", Width = 70 };
    private readonly TextBox _id = new() { PlaceholderText = "或输入 ID / 网址", Width = 160 };
    private readonly ComboBox _shape = new() { MinWidth = 160 };
    private readonly ListBox _results = new() { Height = 190 };
    private readonly MetadataEditor _editor = new();
    private readonly WrapPanel _images = new() { ItemSpacing = 8, LineSpacing = 8 };
    private readonly StackPanel _episodes = new() { Spacing = 4 };
    private readonly Control _episodeSection;
    private readonly Control _autoSection;
    private readonly Control _manualSection;
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.8 };
    private readonly Button _save = new() { Content = "保存", IsDefault = true, Padding = new Thickness(18, 5), Classes = { "accent" } };
    private readonly List<(ScrapedImage Image, CheckBox Use)> _imageChoices = [];
    private readonly List<(FileRow Row, NumericUpDown Season, NumericUpDown Episode, TextBlock Title)> _episodeRows = [];
    private ScrapedMetadata? _scraped;
    private CancellationTokenSource? _busy;
    private bool _prefilled;
    private bool _loadingSites;
    private bool _siteChosen;

    /// <param name="paths">Files to add and preselect (e.g. dropped on the library panel).</param>
    /// <param name="preselect">SHA-256 of listed files to select, e.g. jobs chosen in the transcode list.</param>
    public AddMediaWindow(LibraryService service, string? libraryId, string? parentId, IReadOnlyList<string>? paths = null,
        IReadOnlyCollection<string>? preselect = null)
    {
        _service = service;
        Title = "添加媒体";
        Width = 1180;
        Height = 760;
        MinWidth = 820;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _fileList = new ListBox
        {
            ItemsSource = _files,
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
            ItemTemplate = new FuncDataTemplate<FileRow>((row, _) => FileView(row)),
            Background = Brushes.Transparent,
        };
        _fileList.SelectionChanged += (_, _) => OnFilesChanged();
        _showAdded.IsCheckedChanged += (_, _) => LoadCandidates();
        var pick = new Button { Content = "添加文件…", Padding = new Thickness(10, 3), FontSize = 12 };
        pick.Click += async (_, _) => await PickFilesAsync();
        var left = new DockPanel { Margin = new Thickness(10) };
        var leftHeader = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        leftHeader.Children.Add(new TextBlock { Text = "文件（可多选，也可以拖入）", FontWeight = FontWeight.SemiBold });
        leftHeader.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pick, _showAdded } });
        DockPanel.SetDock(leftHeader, Avalonia.Controls.Dock.Top);
        left.Children.Add(leftHeader);
        left.Children.Add(_fileList);
        DragDrop.SetAllowDrop(left, true);
        left.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        left.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (e.DataTransfer.TryGetFiles() is { } items)
                await AddPathsAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
        });

        // Right: target, mode, search, results, editor.
        _auto.IsCheckedChanged += (_, _) => UpdateMode();
        _site.SelectionChanged += (_, _) => OnSiteChanged();
        _site.DropDownClosed += (_, _) => _siteChosen = true;
        _shape.ItemsSource = ShapeChoice.All;
        _shape.SelectedIndex = 0;
        _shape.SelectionChanged += (_, _) => UpdateEpisodes();
        var search = new Button { Content = "搜索", Padding = new Thickness(12, 4) };
        search.Click += async (_, _) => await SearchAsync();
        _query.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SearchAsync();
            }
        };
        var fetch = new Button { Content = "获取", Padding = new Thickness(12, 4) };
        fetch.Click += async (_, _) => await FetchAsync(_id.Text?.Trim());
        _id.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await FetchAsync(_id.Text?.Trim());
            }
        };
        _results.ItemTemplate = new FuncDataTemplate<ScrapeSearchResult>((r, _) => ResultView(r));
        _results.SelectionChanged += async (_, _) =>
        {
            if (_results.SelectedItem is ScrapeSearchResult r)
                await FetchAsync(r.Id);
        };

        _autoSection = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Line(new TextBlock { Text = "站点", VerticalAlignment = VerticalAlignment.Center, Width = 40 }, _site, _id, fetch),
                Line(new TextBlock { Text = "搜索", VerticalAlignment = VerticalAlignment.Center, Width = 40 }, _query, _year, search),
                _results,
            },
        };
        _manualSection = Line(new TextBlock { Text = "保存为", VerticalAlignment = VerticalAlignment.Center }, _shape);
        _episodeSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "分集对应（按文件名中的 SxxEyy 自动匹配，可修改）", FontWeight = FontWeight.SemiBold },
                _episodes,
            },
        };

        var right = new StackPanel { Spacing = 10, Margin = new Thickness(12, 10, 16, 10) };
        right.Children.Add(Line(new TextBlock { Text = "添加到", VerticalAlignment = VerticalAlignment.Center }, _target));
        right.Children.Add(Line(_auto, _manual));
        right.Children.Add(_autoSection);
        right.Children.Add(_manualSection);
        right.Children.Add(new TextBlock { Text = "信息（可在保存前修改）", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        right.Children.Add(_editor);
        right.Children.Add(_images);
        right.Children.Add(_episodeSection);

        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        cancel.Click += (_, _) => Close();
        _save.Click += async (_, _) => await SaveAsync();
        var bottom = new DockPanel { Margin = new Thickness(12, 8) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, _save } };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_status);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("340,Auto,*"), RowDefinitions = new RowDefinitions("*,Auto") };
        grid.Children.Add(left);
        var splitter = new GridSplitter { Width = 1, Background = Brushes.Gray, Opacity = 0.3 };
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);
        var scroll = new ScrollViewer { Content = right };
        Grid.SetColumn(scroll, 2);
        grid.Children.Add(scroll);
        Grid.SetRow(bottom, 1);
        Grid.SetColumnSpan(bottom, 3);
        grid.Children.Add(bottom);
        Content = grid;

        LoadTargets(libraryId, parentId);
        LoadSites();
        if (preselect is { Count: > 0 })
            _showAdded.IsChecked = true;
        LoadCandidates();
        foreach (var row in _files.Where(r => preselect?.Contains(r.File.Sha256) == true))
            _fileList.SelectedItems?.Add(row);
        UpdateMode();
        Closed += (_, _) => _busy?.Cancel();
        if (paths is { Count: > 0 })
            Opened += async (_, _) => await AddPathsAsync(paths);
        _ = LoadMetaTubeSitesAsync();
    }

    // Files

    private void LoadCandidates()
    {
        var selected = SelectedFiles().Select(f => f.File.Sha256).ToHashSet();
        var used = _service.Store.ListFiles().Select(f => f.Sha256).ToHashSet();
        var rows = new List<FileRow>();
        var seen = new HashSet<string>();
        foreach (var job in App.Current.Transcode.Store.List())
        {
            if (!seen.Add(job.Sha256) || (used.Contains(job.Sha256) && _showAdded.IsChecked != true && !selected.Contains(job.Sha256)))
                continue;
            var mime = _service.Files.Get(job.Sha256)?.Mime ?? "video/unknown";
            rows.Add(new FileRow(new MediaFile(job.Sha256, job.FileName, mime), JobRow.StateName(job.State), used.Contains(job.Sha256)));
        }
        // Files added by hand stay at the top.
        foreach (var row in _files.Where(r => r.AddedByHand).Reverse())
        {
            if (seen.Add(row.File.Sha256))
                rows.Insert(0, row);
        }
        _files.Clear();
        foreach (var row in rows)
            _files.Add(row);
        foreach (var row in _files.Where(r => selected.Contains(r.File.Sha256)))
            _fileList.SelectedItems?.Add(row);
    }

    private async Task PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择视频、图片或音乐", AllowMultiple = true });
        await AddPathsAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    /// <summary>Records the files (hash, probe) if needed, adds them to the list and selects them.</summary>
    private async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var files = paths.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", options) : [p])
            .Where(File.Exists).ToList();
        var done = 0;
        foreach (var path in files)
        {
            _status.Text = $"正在读取文件信息 {++done}/{files.Count}：{Path.GetFileName(path)}";
            var sha = await App.Current.Files.EnsureRecordedAsync(path, requireVideo: false);
            if (sha == null)
            {
                Log.Warning("Library", $"Not a readable media file: {path}");
                continue;
            }
            var mime = _service.Files.Get(sha)?.Mime ?? "application/octet-stream";
            if (!mime.StartsWith("video/") && !mime.StartsWith("audio/") && !mime.StartsWith("image/"))
                continue;
            var row = _files.FirstOrDefault(r => r.File.Sha256 == sha);
            if (row == null)
            {
                row = new FileRow(new MediaFile(sha, Path.GetFileName(path), mime), "本地文件", false) { AddedByHand = true };
                _files.Insert(0, row);
            }
            _fileList.SelectedItems?.Add(row);
        }
        // Keep a hint set while files were selected (search started, site not set up).
        var added = done > 0 ? $"已加入 {done} 个文件" : "";
        _status.Text = string.IsNullOrEmpty(_status.Text) || _status.Text.StartsWith("已加入") || added.Length == 0 ? added : $"{added}；{_status.Text}";
    }

    private List<FileRow> SelectedFiles() => _fileList.SelectedItems?.OfType<FileRow>().ToList() ?? [];

    private void OnFilesChanged()
    {
        var first = SelectedFiles().FirstOrDefault(f => f.File.Kind == ItemKind.Video) ?? SelectedFiles().FirstOrDefault();
        if (first != null && !_prefilled)
        {
            // Infer from the first file: search text, year, and whether it is a series or has a product code.
            _prefilled = true;
            var parsed = first.Parsed;
            _query.Text = parsed.Code ?? parsed.Title;
            _year.Text = parsed.Year?.ToString() ?? "";
            if (_scraped == null)
                _editor.Load(new ScrapedMetadata("", parsed.Code ?? parsed.Title, Year: parsed.Year));
            if (parsed.Season != null || parsed.Episode != null)
                SelectSite("TmdbSeries");
            else if (parsed.Code != null && _site.ItemsSource is IEnumerable<SiteChoice> sites && sites.FirstOrDefault(s => s.Key.StartsWith("MetaTube:")) is { } mt)
                SelectSite(_service.Settings.LastProvider?.StartsWith("MetaTube:") == true ? _service.Settings.LastProvider : mt.Key);
            if (_auto.IsChecked == true && CanSearch())
                _ = SearchAsync();
            else if (_auto.IsChecked == true && string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey) && string.IsNullOrWhiteSpace(_service.Settings.MetaTubeUrl))
            {
                // No site can be searched: start in manual mode instead of an empty result list.
                _manual.IsChecked = true;
                _status.Text = "未设置刮削站点（设置 › 刮削），已改为手动填写";
            }
            else if (_auto.IsChecked == true)
                _status.Text = "该站点未设置 API Key（设置 › 刮削）";
        }
        UpdateEpisodes();
    }

    // Sites

    private sealed record SiteChoice(string Key, string Name)
    {
        public override string ToString() => Name;
    }

    private void LoadSites()
    {
        var current = (_site.SelectedItem as SiteChoice)?.Key;
        // Until the user picks a site, the last used one wins once it is available (MetaTube loads later).
        var wanted = _siteChosen ? current : _service.Settings.LastProvider ?? current;
        var sites = _service.Providers.Select(p => new SiteChoice(p.Key, p.Name)).ToList();
        var next = sites.FirstOrDefault(s => s.Key == wanted) ?? sites.FirstOrDefault(s => s.Key == current) ?? sites.FirstOrDefault();
        _loadingSites = true;
        try
        {
            _site.ItemsSource = sites;
            _site.SelectedItem = next;
        }
        finally
        {
            _loadingSites = false;
        }
        if (next?.Key != current)
            OnSiteChanged();
    }

    private async Task LoadMetaTubeSitesAsync()
    {
        await _service.LoadProvidersAsync();
        LoadSites();
    }

    private void SelectSite(string key)
    {
        if (_site.ItemsSource is IEnumerable<SiteChoice> sites && sites.FirstOrDefault(s => s.Key == key) is { } site)
            _site.SelectedItem = site;
    }

    private IMetadataProvider? Provider => _site.SelectedItem is SiteChoice s ? _service.FindProvider(s.Key) : null;

    private bool IsSeries => _auto.IsChecked == true
        ? Provider?.Kind == ScrapeKind.Series
        : (_shape.SelectedItem as ShapeChoice)?.Series == true;

    private bool CanSearch() => Provider is { } p && (!p.Key.StartsWith("Tmdb") || !string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey));

    private void OnSiteChanged()
    {
        if (_loadingSites)
            return;
        _results.ItemsSource = null;
        UpdateEpisodes();
        if (Provider is { } p && p.Key.StartsWith("MetaTube:") && SelectedFiles().FirstOrDefault()?.Parsed.Code is { } code)
            _query.Text = code;
    }

    private void UpdateMode()
    {
        var auto = _auto.IsChecked == true;
        _autoSection.IsVisible = auto;
        _manualSection.IsVisible = !auto;
        if (!auto)
        {
            _scraped = null;
            ShowImages([]);
            var parsed = SelectedFiles().FirstOrDefault()?.Parsed;
            _editor.Load(new ScrapedMetadata("", parsed?.Code ?? parsed?.Title ?? "", Year: parsed?.Year));
        }
        UpdateEpisodes();
    }

    // Search and fetch

    private async Task SearchAsync()
    {
        if (Provider is not { } provider || string.IsNullOrWhiteSpace(_query.Text))
            return;
        var token = Restart();
        _status.Text = $"正在搜索 {provider.Name}…";
        try
        {
            int? year = int.TryParse(_year.Text, out var y) ? y : null;
            var results = await provider.SearchAsync(_query.Text.Trim(), year, token);
            if (token.IsCancellationRequested)
                return;
            _results.ItemsSource = results;
            _status.Text = results.Count == 0 ? "没有找到结果，可修改搜索词，或输入 ID，或改用手动" : $"找到 {results.Count} 个结果";
            if (results.Count > 0)
                _results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _status.Text = "搜索失败：" + e.Message;
        }
    }

    private async Task FetchAsync(string? id)
    {
        if (Provider is not { } provider || string.IsNullOrWhiteSpace(id))
            return;
        var token = Restart();
        _status.Text = "正在获取信息…";
        try
        {
            var metadata = await provider.GetByIdAsync(id, token);
            if (token.IsCancellationRequested)
                return;
            _scraped = metadata;
            _editor.Load(metadata);
            ShowImages(metadata.ImageList);
            UpdateEpisodes();
            _status.Text = $"{provider.Name}：{metadata.Title}" + (metadata.Seasons is { Count: > 0 } s ? $"（{s.Count} 季）" : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _status.Text = "获取失败：" + e.Message;
        }
    }

    private CancellationToken Restart()
    {
        _busy?.Cancel();
        _busy = new CancellationTokenSource();
        return _busy.Token;
    }

    private void ShowImages(IReadOnlyList<ScrapedImage> images)
    {
        _images.Children.Clear();
        _imageChoices.Clear();
        // A few per type is plenty for a preview; all are listed.
        foreach (var image in images)
        {
            var picture = new Image { Height = 120, Stretch = Stretch.Uniform };
            _ = LoadInto(picture, image.Url);
            var use = new CheckBox { Content = ItemKindNames.Of(image.Type), IsChecked = true, FontSize = 12 };
            _imageChoices.Add((image, use));
            _images.Children.Add(new StackPanel { Spacing = 2, Children = { picture, use } });
        }
    }

    private static async Task LoadInto(Image target, string url) => target.Source = await Thumbnails.FromUrlAsync(url, 240);

    // Episodes

    private void UpdateEpisodes()
    {
        _episodes.Children.Clear();
        _episodeRows.Clear();
        var videos = SelectedFiles().Where(f => f.File.Kind == ItemKind.Video).ToList();
        _episodeSection.IsVisible = IsSeries && videos.Count > 0;
        if (!_episodeSection.IsVisible)
            return;
        // Files without SxxEyy continue after the highest detected episode.
        var next = videos.Max(v => v.Parsed.Episode ?? 0);
        foreach (var row in videos.OrderBy(v => v.Parsed.Season ?? 1).ThenBy(v => v.Parsed.Episode ?? int.MaxValue).ThenBy(v => v.File.Name))
        {
            var season = new NumericUpDown { Minimum = 0, Maximum = 999, Value = row.Parsed.Season ?? 1, Width = 100, FormatString = "0" };
            var episode = new NumericUpDown { Minimum = 0, Maximum = 9999, Value = row.Parsed.Episode ?? ++next, Width = 100, FormatString = "0" };
            var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
            season.ValueChanged += (_, _) => UpdateEpisodeTitle(season, episode, title);
            episode.ValueChanged += (_, _) => UpdateEpisodeTitle(season, episode, title);
            UpdateEpisodeTitle(season, episode, title);
            _episodeRows.Add((row, season, episode, title));
            _episodes.Children.Add(Line(
                new TextBlock { Text = row.File.Name, Width = 260, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = "季", VerticalAlignment = VerticalAlignment.Center }, season,
                new TextBlock { Text = "集", VerticalAlignment = VerticalAlignment.Center }, episode, title));
        }
    }

    private void UpdateEpisodeTitle(NumericUpDown season, NumericUpDown episode, TextBlock title)
    {
        var s = (int)(season.Value ?? 1);
        var e = (int)(episode.Value ?? 1);
        var match = _scraped?.Seasons?.FirstOrDefault(x => x.Number == s)?.Episodes.FirstOrDefault(x => x.Number == e);
        title.Text = match?.Metadata.Title ?? (_scraped?.Seasons != null ? "（未找到该集）" : "");
    }

    // Target

    private sealed record TargetChoice(string LibraryId, string? ParentId, string Label)
    {
        public override string ToString() => Label;
    }

    private void LoadTargets(string? libraryId, string? parentId)
    {
        var choices = new List<TargetChoice>();
        foreach (var library in _service.Store.ListLibraries())
        {
            choices.Add(new TargetChoice(library.Id, null, library.Name));
            var items = _service.Store.ListItems(library.Id).Where(i => i.IsContainer).ToList();
            var byParent = items.ToLookup(i => i.ParentId);
            void Add(string? parent, string prefix)
            {
                foreach (var item in byParent[parent])
                {
                    var label = $"{prefix} › {item.Name}";
                    choices.Add(new TargetChoice(library.Id, item.Id, label));
                    Add(item.Id, label);
                }
            }
            Add(null, library.Name);
        }
        if (choices.Count == 0)
            choices.Add(new TargetChoice("", null, "（自动新建媒体库）"));
        _target.ItemsSource = choices;
        _target.SelectedItem = choices.FirstOrDefault(c => c.LibraryId == libraryId && c.ParentId == parentId)
                               ?? choices.FirstOrDefault(c => c.LibraryId == libraryId) ?? choices[0];
    }

    // Save

    private async Task SaveAsync()
    {
        var files = SelectedFiles().Select(f => f.File).ToList();
        if (files.Count == 0)
        {
            _status.Text = "请先在左侧选择文件";
            return;
        }
        var metadata = _editor.Read();
        if (string.IsNullOrWhiteSpace(metadata.Title))
        {
            _status.Text = "请填写名称";
            return;
        }
        metadata = metadata with { Images = _imageChoices.Where(c => c.Use.IsChecked == true).Select(c => c.Image).ToList() };
        if (_auto.IsChecked == true && Provider is { } provider)
        {
            _service.Settings.LastProvider = provider.Key;
            App.Current.Pipeline.Save();
        }
        var target = (TargetChoice)_target.SelectedItem!;
        var series = IsSeries;
        var episodes = _episodeRows.Select(r => new EpisodeFile(r.Row.File, (int)(r.Season.Value ?? 1), (int)(r.Episode.Value ?? 1)))
            .Concat(files.Where(f => f.Kind != ItemKind.Video).Select(f => new EpisodeFile(f, 0, 0))).ToList();
        var shape = (_shape.SelectedItem as ShapeChoice)?.Shape ?? WorkShape.Auto;
        var manual = _manual.IsChecked == true;
        var sortName = _editor.SortName;

        _save.IsEnabled = false;
        var progress = new Progress<string>(text => _status.Text = text);
        try
        {
            var result = await Task.Run(async () =>
            {
                var libraryId = target.LibraryId;
                if (libraryId.Length == 0)
                    libraryId = _service.Store.CreateLibrary(series ? "剧集" : "电影", LibraryCategory.Video).Id;
                var added = series
                    ? await _service.AddSeriesAsync(libraryId, target.ParentId, metadata, episodes, progress)
                    : await _service.AddWorkAsync(libraryId, target.ParentId, metadata, files, manual ? shape : WorkShape.Auto, progress);
                if (sortName != null)
                    _service.Store.UpdateItem(added.Root with { SortName = sortName });
                return added;
            });
            foreach (var warning in result.Warnings)
                Log.Warning("Library", warning);
            Log.Info("Library", $"Added {result.Created.Count} item(s) under {result.Root.Name}");
            Close();
        }
        catch (Exception e)
        {
            _status.Text = "保存失败：" + e.Message;
            Log.Error("Library", e.ToString());
            _save.IsEnabled = true;
        }
    }

    // Views

    private static StackPanel Line(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.AddRange(children);
        return panel;
    }

    private static Control FileView(FileRow row)
    {
        var name = new TextBlock { Text = row.File.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        var parts = new List<string> { ItemKindNames.Of(row.File.Kind), row.Status };
        if (row.InLibrary)
            parts.Add("已在库中");
        if (row.Parsed.Season != null || row.Parsed.Episode != null)
            parts.Add($"S{row.Parsed.Season ?? 1:00}E{row.Parsed.Episode ?? 0:00}");
        var detail = new TextBlock { Text = string.Join(" · ", parts), FontSize = 11, Opacity = 0.6 };
        return new StackPanel { Margin = new Thickness(0, 2), Children = { name, detail } };
    }

    private static Control ResultView(ScrapeSearchResult result)
    {
        var poster = new Image { Width = 46, Height = 69, Stretch = Stretch.UniformToFill };
        _ = LoadInto(poster, result.PosterUrl ?? "");
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = result.Year is { } y ? $"{result.Title}（{y}）" : result.Title, FontWeight = FontWeight.SemiBold });
        if (!string.IsNullOrWhiteSpace(result.OriginalTitle) && result.OriginalTitle != result.Title)
            text.Children.Add(new TextBlock { Text = result.OriginalTitle, FontSize = 12, Opacity = 0.7 });
        if (!string.IsNullOrWhiteSpace(result.Overview))
            text.Children.Add(new TextBlock { Text = result.Overview, FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 560 });
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Children = { new Border { CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = poster }, text },
        };
    }

    private sealed record ShapeChoice(WorkShape Shape, bool Series, string Name)
    {
        public static IReadOnlyList<ShapeChoice> All { get; } =
        [
            new(WorkShape.Auto, false, "自动（多个文件放进合集）"),
            new(WorkShape.Collection, false, "合集"),
            new(WorkShape.Session, false, "分组（如相册、专辑）"),
            new(WorkShape.Auto, true, "剧集（按季分组）"),
        ];

        public override string ToString() => Name;
    }
}

/// <summary>A candidate file in 添加媒体.</summary>
public sealed class FileRow(MediaFile file, string status, bool inLibrary)
{
    public MediaFile File { get; } = file;
    public string Status { get; } = status;
    public bool InLibrary { get; } = inLibrary;
    public bool AddedByHand { get; init; }
    public ParsedMediaName Parsed { get; } = MediaNameParser.Parse(file.Name);
}
