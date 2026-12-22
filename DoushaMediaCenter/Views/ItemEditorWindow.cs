using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Edits one item: its metadata and pictures, the sources they come from, and its source file or the order of its children,
/// including pictures and music inside a Session.
/// </summary>
public sealed class ItemEditorWindow : ChromeWindow
{
    private readonly LibraryService _service;
    private readonly ItemMetadataService _metadata;
    private readonly string _itemId;
    private readonly ItemPane _pane;
    private readonly ItemPictures _pictures;
    private readonly CancellationTokenSource _closed = new();
    private readonly StackPanel _sourceList = new() { Spacing = 14 };
    private readonly Button _update;
    private readonly ListBox _children = new() { MinHeight = 120 };
    private readonly TextBlock _source = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
    private readonly ComboBox _replaceSource = new() { MinWidth = 320, PlaceholderText = "更换为转码列表中的文件…" };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Control _body;
    private readonly Button _save, _delete;
    private ItemRecord _item;
    private List<ItemScrape> _sources = [];
    // Conflicts are shown once a source was added, not for what was settled before.
    private Dictionary<string, string>? _judged;
    private bool _sourcesChanged, _imagesChanged, _busy, _done;

    public ItemEditorWindow(LibraryService service, string itemId)
    {
        _service = service;
        _metadata = new ItemMetadataService(service);
        _itemId = itemId;
        _item = service.Store.GetItem(itemId) ?? throw new InvalidOperationException("项目不存在");
        _pictures = new ItemPictures(service, _closed.Token);
        _pane = new ItemPane(service, _pictures);
        Title = $"属性 · {_item.Name}";
        Width = 1120;
        Height = 780;
        MinWidth = 760;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        if (!_item.IsContainer)
        {
            _replaceSource.SelectionChanged += (_, _) => ReplaceSource();
            _pane.AddTab("文件", new StackPanel { Spacing = 10, Children = { _source, _replaceSource } });
            ShowSource();
        }
        else
        {
            _children.ItemTemplate = new FuncDataTemplate<ItemRecord>((child, _) => child == null ? null
                : Ui.Row(new TextBlock { Text = ItemKindNames.Of(child.Kind), Opacity = 0.6, FontSize = 12, Width = 36, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = child.Name }));
            var actions = Ui.Row(Ui.Small("上移", () => Shift(-1)), Ui.Small("下移", () => Shift(1)), Ui.Small("按名称排序", SortByName),
                Ui.Small("添加图片/音乐/视频…", () => _ = AddChildFilesAsync()), Ui.Small("编辑…", () =>
                {
                    if (_children.SelectedItem is ItemRecord child)
                        Open(_service, child.Id, this);
                }), Ui.Small("删除", () => _ = RemoveChildAsync()));
            _pane.AddTab("子项目", new StackPanel { Spacing = 10, Children = { actions, _children } });
            ShowChildren();
        }

        _update = Ui.Small("更新元数据", () => _ = UpdateAsync());
        _save = Ui.Button("保存", () => _ = SaveAndCloseAsync(), accent: true);
        _delete = new Button { Content = "删除…", Padding = new Thickness(12, 5) };
        _delete.Click += async (_, _) => await DeleteAsync();
        _body = new DockPanel
        {
            Children =
            {
                new Border
                {
                    Width = 290, BorderThickness = new Thickness(1, 0, 0, 0), [!Border.BorderBrushProperty] = Ui.Line,
                    Child = new DockPanel
                    {
                        Margin = new Thickness(14, 12),
                        Children =
                        {
                            new TextBlock { Text = "来源", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) }.Top(),
                            new Border { Padding = new Thickness(0, 10, 0, 0), Child = Ui.Row(Ui.Small("添加来源…", () => _ = AddSourceAsync()), _update) }.Bottom(),
                            new ScrollViewer { Content = _sourceList },
                        },
                    },
                }.Right(),
                _pane,
            },
        };
        Content = new DockPanel
        {
            Children =
            {
                new DockPanel { Margin = new Thickness(12, 8), HorizontalSpacing = 12, Children = { _delete.Left(), Ui.Row(Ui.Button("关闭", Close), _save).Right(), _status } }.Bottom(),
                _body,
            },
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
                _ = SaveAndCloseAsync();
            else if (e.Key == Key.Escape)
                Close();
        };
        Closing += OnClosing;
        Closed += (_, _) => _closed.Cancel();
        Load();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_done)
            return;
        e.Cancel = _sourcesChanged || _imagesChanged || _pane.FieldsChanged || _pane.ImagesChanged;
        if (e.Cancel && !_busy && await new ConfirmDialog(Title!, "放弃更改？", "放弃").ShowDialog<bool>(this))
        {
            _done = true;
            Close();
        }
    }

    /// <summary>Deletes this item (and what is under it) and their videos after asking.</summary>
    private async Task DeleteAsync()
    {
        var what = $"“{_item.Name}”" + (_item.IsContainer ? "及其子项目" : "");
        if (!await DeleteVideos.ItemsAsync(this, what, [_itemId]))
            return;
        _done = true;
        Close();
    }

    /// <summary>Shows the editor unless the item was deleted meanwhile.</summary>
    public static void Open(LibraryService service, string itemId, Window owner)
    {
        if (service.Store.GetItem(itemId) != null)
            new ItemEditorWindow(service, itemId).Show(owner);
    }

    // Metadata and pictures

    /// <summary>Everything as it is stored.</summary>
    private void Load()
    {
        _item = _service.Store.GetItem(_itemId) ?? _item;
        _sources = _service.Scrapes.ListScrapes(_itemId).ToList();
        _sourcesChanged = _imagesChanged = false;
        _judged = null;
        Show(_service.Scrapes.ListFields(_itemId), _service.Store.ListImages(_itemId).GroupBy(i => i.Type)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(i => i.Ordinal).Select(i => i.Sha256).ToList()), _service.ExtrasOf(_itemId));
    }

    private void Show(IReadOnlyDictionary<string, ItemFieldRecord> fields, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images, ImageExtras extras)
    {
        var level = MetaFields.LevelOf(_item.Kind);
        fields = _metadata.Defaults(level, _sources, fields, _item);
        if (fields.GetValueOrDefault(MetaFields.Title)?.Value == null)
            // The only source that had a name was removed.
            fields = new Dictionary<string, ItemFieldRecord>(fields) { [MetaFields.Title] = new(MetaFields.Title, _item.Name, null) };
        _pane.Load(level, _sources, fields, () => _pictures.Offer(_sources, _itemId, _item.Kind == ItemKind.Video ? _service.Store.GetSource(_itemId) : null, extras), images, _judged, extras,
            _item.Kind switch
            {
                ItemKind.Audio => ImageSizes.Square,
                ItemKind.Video when _item.ParentId is { } parent && _service.Store.GetItem(parent)?.Kind == ItemKind.Session => ImageSizes.Episode,
                _ => ImageSizes.Poster,
            });
        ShowSources();
    }

    /// <summary>The sources are others now: what follows them does, what was typed stays.</summary>
    private void SetSources(List<ItemScrape> sources)
    {
        var known = _sources.Select(s => s.SourceKey).ToHashSet();
        _imagesChanged |= _pane.ImagesChanged;
        var (fields, images, extras) = (_pane.Fields, _pane.Images, _pane.Extras);
        // Pages of new sources join a list that was edited by hand, too.
        if (fields.GetValueOrDefault(MetaFields.SourceUrls) is { Source: ScrapeStore.Manual, Removed: false } urls)
            fields = new Dictionary<string, ItemFieldRecord>(fields)
            {
                [urls.Field] = urls with { Value = MetaFields.OfList(MetaFields.ToList(urls.Value).Concat(sources.Where(s => !known.Contains(s.SourceKey))
                    .SelectMany(s => MetaFields.ToList(s.Values.GetValueOrDefault(urls.Field))))) },
            };
        // A name that is scraped goes before a typed one.
        if (fields.GetValueOrDefault(MetaFields.Title) is { Source: ScrapeStore.Manual }
            && sources.Any(s => !known.Contains(s.SourceKey) && !string.IsNullOrWhiteSpace(s.Values.GetValueOrDefault(MetaFields.Title))))
            fields = fields.Where(f => f.Key != MetaFields.Title).ToDictionary();
        _sources = sources;
        _sourcesChanged = true;
        Show(fields, images, extras);
    }

    /// <summary>Saves what was changed; false (with the reason shown) when something could not be.</summary>
    private async Task<bool> SaveAsync()
    {
        var images = _imagesChanged || _pane.ImagesChanged ? _pane.Images : null;
        // With chosen pictures too: an item with recorded fields is one the user has seen to.
        var fields = images != null || _sourcesChanged || _pane.FieldsChanged ? _pane.Fields : null;
        if (fields != null && string.IsNullOrWhiteSpace(fields.GetValueOrDefault(MetaFields.Title)?.Value))
        {
            SetStatus("名称不能为空", problem: true);
            return false;
        }
        var (sources, extras, progress) = (_sources, _pane.Extras, Progress());
        var warnings = await Task.Run(async () =>
        {
            if (fields != null)
                _metadata.Save(_itemId, sources, fields);
            return images == null ? [] : await _service.SetImagesAsync(_itemId, images, progress, CancellationToken.None, extras);
        });
        (_sourcesChanged, _imagesChanged) = (false, false);
        if (warnings.Count > 0)
            SetStatus(string.Join("；", warnings), problem: true);
        return warnings.Count == 0;
    }

    private Task SaveAndCloseAsync() => RunAsync(async () =>
    {
        if (!await SaveAsync())
            return;
        _done = true;
        Close();
    });

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy)
            return;
        _busy = true;
        _body.IsEnabled = _save.IsEnabled = _delete.IsEnabled = false;
        SetStatus("");
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Log.Error("Library", e.ToString());
            SetStatus(e.Message, problem: true);
        }
        finally
        {
            _busy = false;
            _body.IsEnabled = _save.IsEnabled = _delete.IsEnabled = true;
        }
    }

    private IProgress<string> Progress() => new Progress<string>(text =>
    {
        if (_busy)
            SetStatus(text);
    });

    private void SetStatus(string text, bool problem = false)
    {
        _status.Text = text;
        ToolTip.SetTip(_status, text.Length == 0 ? null : text);
        if (problem)
            _status.Foreground = Ui.Red;
        else
            _status[!TextBlock.ForegroundProperty] = ChoiceBox.Gray;
    }

    // Sources

    private void ShowSources()
    {
        _sourceList.Children.Clear();
        foreach (var source in _sources)
        {
            var name = new TextBlock { Text = SourceNames.Of(_service, source.Provider), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new DockPanel { Children = { Ui.Sign(Material.Icons.MaterialIconKind.Close, "移除", () => SetSources(_sources.Where(s => s.SourceKey != source.SourceKey).ToList())).Right(), name } },
                    Ui.Gray(source.ProviderId),
                },
            };
            if (source.Url is { } url && MetaFields.IsWeb(url))
            {
                var link = new TextBlock
                {
                    Text = url, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent,
                    [!TextBlock.ForegroundProperty] = Ui.Accent,
                };
                ToolTip.SetTip(link, url);
                link.Tapped += (_, _) => _ = Library.ShellOpen.OpenAsync(url);
                row.Children.Add(link);
            }
            row.Children.Add(Ui.Gray(source.FetchedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm")));
            _sourceList.Children.Add(row);
        }
        if (_sources.Count == 0)
            _sourceList.Children.Add(Ui.Gray("手动输入"));
        _update.IsEnabled = _sources.Count > 0;
    }

    private async Task AddSourceAsync()
    {
        if (await new ScrapeWindow(_service, SearchWords()).ShowDialog<ScrapeWindow.Result?>(this) is not { } result)
            return;
        var (season, episode) = SourcePart.Of(_service.Store, _item, _sources, _pane.Fields);
        var failures = result.Failures.ToList();
        var sources = _sources.ToList();
        foreach (var fetched in result.Sources)
        {
            if (SourcePart.For(fetched, _item.Kind, season, episode) is not { } part)
                failures.Add($"{SourceNames.Of(_service, fetched.Scrape.Provider)}（{fetched.Scrape.ProviderId}）：没有这一{(_item.Kind == ItemKind.Session ? "季" : "集")}");
            else if (sources.FindIndex(s => s.SourceKey == part.SourceKey) is >= 0 and var at)
                sources[at] = part;
            else
                sources.Add(part);
        }
        _judged ??= [];
        SetSources(sources);
        SetStatus(string.Join("；", failures), problem: true);
    }

    /// <summary>A season or episode is found by its series.</summary>
    private IReadOnlyList<string> SearchWords()
    {
        var number = _pane.Fields.GetValueOrDefault(MetaFields.Number)?.Value;
        var file = _service.Store.GetSource(_itemId) is { } sha ? AddMediaChooser.Recorded(_service, [sha])[0] : null;
        return new[] { number, _service.Store.Chain(_itemId)[^1].Name }.OfType<string>().Concat(file == null ? [] : NameTags.Of([file.Path ?? file.Name])).Distinct().ToList();
    }

    private Task UpdateAsync() => RunAsync(async () =>
    {
        if (!await SaveAsync())
            return;
        var progress = Progress();
        var failures = await Task.Run(() => _metadata.RefreshAsync(_itemId, progress, _closed.Token));
        Load();
        if (failures.Count > 0)
            SetStatus(string.Join("；", failures), problem: true);
        else
            SetStatus("已更新");
    });

    // Source file

    private sealed record SourceChoice(string Sha256, string Label)
    {
        public override string ToString() => Label;
    }

    private void ShowSource()
    {
        var sha = _service.Store.GetSource(_itemId);
        var jobs = App.Current.Transcode.Store.List();
        var job = jobs.FirstOrDefault(j => j.Sha256 == sha);
        var output = sha != null && App.Current.Transcode.Store.ListOutputs().Any(o => o.Sha256 == sha);
        _source.Text = sha == null ? "没有文件" :
            $"{job?.FileName ?? sha[..12]} · {(output ? "已转码，发布时包含" : job != null ? JobRow.StateName(job.State) + "，发布时跳过" : "未加入转码，发布时跳过")}";
        if (_item.Kind == ItemKind.Video)
        {
            _replaceSource.ItemsSource = jobs.DistinctBy(j => j.Sha256).Where(j => j.Sha256 != sha)
                .Select(j => new SourceChoice(j.Sha256, $"{j.FileName}（{JobRow.StateName(j.State)}）")).ToList();
        }
        _replaceSource.IsVisible = _item.Kind == ItemKind.Video;
    }

    private void ReplaceSource()
    {
        if (_replaceSource.SelectedItem is not SourceChoice choice)
            return;
        var old = _service.Store.GetSource(_itemId);
        _service.Store.SetFile(_itemId, LibraryStore.SourceRole, choice.Sha256);
        // The file that was here goes back to 未分类, as long as it is in the transcode list.
        if (old != null && App.Current.Transcode.Store.List().FirstOrDefault(j => j.Sha256 == old) is { } job)
            _service.Store.EnsureUnsorted(old, job.FileName);
        _replaceSource.SelectedItem = null;
        ShowSource();
    }

    // Children

    private void ShowChildren()
    {
        var selected = (_children.SelectedItem as ItemRecord)?.Id;
        var children = _service.Store.ListChildren(_item.LibraryId, _item.Id);
        _children.ItemsSource = children;
        _children.SelectedItem = children.FirstOrDefault(c => c.Id == selected);
    }

    private List<ItemRecord> Children => (_children.ItemsSource as IEnumerable<ItemRecord>)?.ToList() ?? [];

    private void Shift(int delta)
    {
        if (_children.SelectedItem is not ItemRecord child)
            return;
        var list = Children;
        var index = list.FindIndex(c => c.Id == child.Id);
        if (index + delta < 0 || index + delta >= list.Count)
            return;
        list.RemoveAt(index);
        list.Insert(index + delta, child);
        _service.Store.ReorderItems(list.Select(c => c.Id).ToList());
        ShowChildren();
    }

    private void SortByName()
    {
        var list = Children.OrderBy(c => c.SortName ?? c.Name, StringComparer.CurrentCulture).ToList();
        _service.Store.ReorderItems(list.Select(c => c.Id).ToList());
        ShowChildren();
    }

    private async Task AddChildFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择图片、音乐或视频", AllowMultiple = true });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        var added = 0;
        foreach (var path in paths)
        {
            SetStatus($"正在读取 {Path.GetFileName(path)}…");
            var sha = await App.Current.Files.EnsureRecordedAsync(path, requireVideo: false);
            var mime = sha != null ? _service.Files.Get(sha)?.Mime : null;
            if (sha == null || mime == null || !(mime.StartsWith("image/") || mime.StartsWith("audio/") || mime.StartsWith("video/")))
            {
                Log.Warning("Library", $"Not a readable media file: {path}");
                continue;
            }
            _service.Store.CreateItems([(ItemRecord.New(_item.LibraryId, _item.Id, MediaFile.KindOf(mime), Path.GetFileNameWithoutExtension(path))
                with { SortOrder = -1 }, sha)]);
            added++;
        }
        SetStatus($"已添加 {added} 个子项目");
        ShowChildren();
    }

    private async Task RemoveChildAsync()
    {
        if (_children.SelectedItem is not ItemRecord child)
            return;
        await DeleteVideos.ItemsAsync(this, $"“{child.Name}”", [child.Id]);
        if (_service.Store.GetItem(_itemId) == null)
            Close();  // it was the last one
        else
            ShowChildren();
    }
}
