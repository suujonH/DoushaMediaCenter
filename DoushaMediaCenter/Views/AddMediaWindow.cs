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
/// 添加媒体 input: pick files (left), check or type the metadata (filled from <see cref="AddMediaChooser"/>'s scrape,
/// else from the first file's name), and save. Series files are matched to episodes by their SxxEyy.
/// </summary>
public sealed class AddMediaWindow : ChromeWindow
{
    private readonly LibraryService _service;
    private readonly ObservableCollection<FileRow> _files = [];
    private readonly ListBox _fileList;
    private readonly CheckBox _showAdded = new() { Content = "显示已入库的文件", FontSize = 12 };
    private readonly ComboBox _target = new() { MinWidth = 320 };
    private readonly ComboBox _shape = new() { MinWidth = 160 };
    private readonly MetadataEditor _editor = new();
    private readonly WrapPanel _images = new() { ItemSpacing = 8, LineSpacing = 8 };
    private readonly StackPanel _episodes = new() { Spacing = 4 };
    // Scraped episodes none of the chosen files is for.
    private readonly StackPanel _others = new() { Spacing = 4 };
    private readonly IReadOnlyList<ScrapedEpisode> _released;
    private readonly HashSet<string> _present = [];
    private readonly Control _episodeSection;
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.8 };
    private readonly Button _save = new() { Content = "保存", IsDefault = true, Padding = new Thickness(18, 5), Classes = { "accent" } };
    private readonly List<(ScrapedImage Image, CheckBox Use)> _imageChoices = [];
    private readonly List<(FileRow Row, NumericUpDown Season, NumericUpDown Episode, TextBlock Title)> _episodeRows = [];
    // What 刮削 fetched and from where; null when typed by hand.
    private readonly ScrapedMetadata? _scraped;
    private readonly IMetadataProvider? _provider;
    private bool _prefilled;

    /// <param name="paths">Files to add and preselect (e.g. dropped on the library panel).</param>
    /// <param name="preselect">SHA-256 of listed files to select, e.g. jobs chosen in the transcode list.</param>
    public AddMediaWindow(LibraryService service, string? libraryId, string? parentId, IReadOnlyList<string>? paths = null,
        IReadOnlyCollection<string>? preselect = null, ScrapedMetadata? scraped = null, IMetadataProvider? provider = null)
    {
        _service = service;
        _scraped = scraped;
        _provider = scraped != null ? provider : null;
        _released = scraped != null && IsSeries ? LibraryService.Released(scraped) : [];
        if (_released.Count > 0)
        {
            var sources = service.Store.ListFiles().Where(f => f.Role == LibraryStore.SourceRole).Select(f => f.ItemId).ToHashSet();
            _present = service.Store.ListAllItems().Where(i => i.Kind == ItemKind.Video && sources.Contains(i.Id))
                .SelectMany(i => i.ProviderIds.Select(p => p.Key + ":" + p.Value)).ToHashSet();
        }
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
            // Avalonia builds the row once more with null when it leaves the list.
            ItemTemplate = new FuncDataTemplate<FileRow>((row, _) => row == null ? null : FileView(row)),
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

        _shape.ItemsSource = ShapeChoice.All;
        _shape.SelectedIndex = 0;
        _shape.SelectionChanged += (_, _) => UpdateEpisodes();
        var source = _scraped != null
            ? Line(new TextBlock { Text = "来源", VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = $"{_provider?.Name} · {_scraped.Id}", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 })
            : Line(new TextBlock { Text = "保存为", VerticalAlignment = VerticalAlignment.Center }, _shape);
        _episodeSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "分集", FontWeight = FontWeight.SemiBold },
                _episodes,
                _others,
            },
        };

        var right = new StackPanel { Spacing = 10, Margin = new Thickness(12, 10, 16, 10) };
        right.Children.Add(Line(new TextBlock { Text = "添加到", VerticalAlignment = VerticalAlignment.Center }, _target));
        right.Children.Add(source);
        right.Children.Add(new TextBlock { Text = "信息", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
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
        if (_scraped != null)
        {
            _editor.Load(_scraped);
            ShowImages(_scraped.ImageList);
        }
        if (preselect is { Count: > 0 } && _service.Store.FiledFiles().Overlaps(preselect))
            _showAdded.IsChecked = true;
        LoadCandidates();
        foreach (var row in _files.Where(r => preselect?.Contains(r.File.Sha256) == true))
            _fileList.SelectedItems?.Add(row);
        UpdateEpisodes();
        if (paths is { Count: > 0 })
            Opened += async (_, _) => await AddPathsAsync(paths);
    }

    // Files

    private void LoadCandidates()
    {
        var selected = SelectedFiles().Select(f => f.File.Sha256).ToHashSet();
        var used = _service.Store.FiledFiles();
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
            // Typed by hand: start from the first file's name, and a series when it has SxxEyy.
            _prefilled = true;
            var parsed = first.Parsed;
            if (_scraped == null)
            {
                _editor.Load(new ScrapedMetadata("", parsed.Code ?? parsed.Title, Year: parsed.Year));
                if (parsed.Season != null || parsed.Episode != null)
                    _shape.SelectedItem = ShapeChoice.All.First(c => c.Series);
            }
        }
        UpdateEpisodes();
    }

    private bool IsSeries => _provider != null
        ? _provider.Kind == ScrapeKind.Series
        : (_shape.SelectedItem as ShapeChoice)?.Series == true;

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
        _episodeSection.IsVisible = IsSeries && (videos.Count > 0 || _released.Count > 0);
        if (videos.Count == 0 || !_episodeSection.IsVisible)
        {
            UpdateOthers();
            return;
        }
        // Files without SxxEyy continue after the highest detected episode.
        var next = videos.Max(v => v.Parsed.Episode ?? 0);
        foreach (var row in videos.OrderBy(v => v.Parsed.Season ?? 1).ThenBy(v => v.Parsed.Episode ?? int.MaxValue).ThenBy(v => v.File.Name))
        {
            var season = new NumericUpDown { Minimum = 0, Maximum = 999, Value = row.Parsed.Season ?? 1, Width = 100, FormatString = "0" };
            var episode = new NumericUpDown { Minimum = 0, Maximum = 9999, Value = row.Parsed.Episode ?? ++next, Width = 100, FormatString = "0" };
            var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
            void Changed()
            {
                UpdateEpisodeTitle(season, episode, title);
                UpdateOthers();
            }
            season.ValueChanged += (_, _) => Changed();
            episode.ValueChanged += (_, _) => Changed();
            UpdateEpisodeTitle(season, episode, title);
            _episodeRows.Add((row, season, episode, title));
            _episodes.Children.Add(Line(
                new TextBlock { Text = row.File.Name, Width = 260, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = "季", VerticalAlignment = VerticalAlignment.Center }, season,
                new TextBlock { Text = "集", VerticalAlignment = VerticalAlignment.Center }, episode, title));
        }
        UpdateOthers();
    }

    private void UpdateOthers()
    {
        _others.Children.Clear();
        var chosen = _episodeRows.Select(r => ((int)(r.Season.Value ?? 1), (int)(r.Episode.Value ?? 1))).ToHashSet();
        foreach (var e in _released.Where(e => !chosen.Contains((e.Season, e.Number))))
        {
            var present = e.Metadata.ProviderIdMap.Any(p => _present.Contains(p.Key + ":" + p.Value));
            _others.Children.Add(new TextBlock
            {
                Text = $"S{e.Season:00}E{e.Number:00}  {e.Metadata.Title} · {(present ? "已在库中" : "无文件")}",
                Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis,
            });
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
        // A scraped series can be added before its files.
        if (files.Count == 0 && _released.Count == 0)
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
        var target = (TargetChoice)_target.SelectedItem!;
        var series = IsSeries;
        var episodes = _episodeRows.Select(r => new EpisodeFile(r.Row.File, (int)(r.Season.Value ?? 1), (int)(r.Episode.Value ?? 1)))
            .Concat(files.Where(f => f.Kind != ItemKind.Video).Select(f => new EpisodeFile(f, 0, 0))).ToList();
        var shape = (_shape.SelectedItem as ShapeChoice)?.Shape ?? WorkShape.Auto;
        var manual = _provider == null;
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

    private sealed record ShapeChoice(WorkShape Shape, bool Series, string Name)
    {
        public static IReadOnlyList<ShapeChoice> All { get; } =
        [
            new(WorkShape.Auto, false, "自动"),
            new(WorkShape.Collection, false, "媒体"),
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
