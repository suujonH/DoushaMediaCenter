using DoushaMediaCenter.Storages;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 媒体库 panel: Library › Collection › Session › items as a tree. Drag to reorder or move; double-click edits.
/// </summary>
public sealed class LibraryPanel : UserControl
{
    private static readonly DataFormat<string> NodeFormat = DataFormat.CreateInProcessFormat<string>("dousha-library-node");

    private readonly LibraryService _service;
    private readonly TreeView _tree;
    private readonly TextBlock _empty;
    private readonly TextBlock _summary;
    private readonly ObservableCollection<LibraryNode> _roots = [];
    private readonly HashSet<string> _expanded = [];
    // Libraries seen before; a library shown for the first time starts expanded.
    private readonly HashSet<string> _knownLibraries = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private string _summaryText = "";
    /// <summary>What the tree was built from.</summary>
    private string _shown = "";
    private PointerPressedEventArgs? _pressed;
    private Point _pressedAt;
    private LibraryNode? _pressedNode;

    public LibraryPanel() : this(App.Current.Libraries)
    {
    }

    public LibraryPanel(LibraryService service)
    {
        _service = service;
        _tree = new TreeView { ItemsSource = _roots, Background = Brushes.Transparent, SelectionMode = SelectionMode.Multiple };
        // Rows are as wide as the panel, so the tags can wrap.
        ScrollViewer.SetHorizontalScrollBarVisibility(_tree, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _tree.ItemTemplate = new FuncTreeDataTemplate<LibraryNode>((node, _) => NodeView(node), node => node.Children);
        _tree.Styles.Add(new Style(x => x.OfType<TreeViewItem>())
        {
            Setters = { new Setter(TreeViewItem.IsExpandedProperty, new ReflectionBinding(nameof(LibraryNode.IsExpanded)) { Mode = BindingMode.TwoWay }) },
        });
        _tree.DoubleTapped += (_, e) =>
        {
            if (NodeAt(e.Source) is { Item: not null } node)
                Edit(node);
        };
        _tree.ContextMenu = BuildContextMenu();
        _tree.SelectionChanged += (_, _) =>
        {
            if (_reloading || _revealing)
                return;
            // Several nodes are added and removed one by one: the list follows once, when all of it is done.
            if (!_severalChosen && SelectedNodes().Count <= 1)
                ChooseSelected();
            else if (!_choosing)
            {
                _choosing = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_choosing)
                        ChooseSelected();
                });
            }
        };
        // A node selected from the list is chosen when it is clicked: the selection itself does not change then.
        _tree.Tapped += (_, e) =>
        {
            if (_revealed && NodeAt(e.Source) is { } node && node == Selected && e.KeyModifiers == KeyModifiers.None
                && (e.Source as Visual)?.FindAncestorOfType<Avalonia.Controls.Primitives.ToggleButton>(includeSelf: true) == null)
                Choose(node);
        };
        DragDrop.SetAllowDrop(_tree, true);
        _tree.AddHandler(PointerPressedEvent, OnPointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _tree.AddHandler(PointerMovedEvent, OnPointerMoved, handledEventsToo: true);
        _tree.AddHandler(PointerReleasedEvent, (_, _) => _pressed = null, handledEventsToo: true);
        _tree.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        _tree.AddHandler(DragDrop.DropEvent, OnDrop);

        _empty = new TextBlock
        {
            Text = "还没有媒体库。右键添加媒体库。", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.6,
        };
        _summary = new TextBlock { Margin = new Thickness(10, 4), FontSize = 11, Opacity = 0.7 };

        var root = new DockPanel();
        DockPanel.SetDock(_summary, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(_summary);
        root.Children.Add(new Panel { Children = { _empty, _tree } });
        Content = root;

        // Files dropped from Explorer open 添加媒体 at the drop target.
        _refresh.Tick += async (_, _) =>
        {
            // Rebuilding the tree would close the menu: wait until it is closed.
            if (_reading || _tree.ContextMenu is { IsOpen: true })
                return;
            _refresh.Stop();
            _reading = true;
            // Not on the UI thread: a read waits while something is being saved.
            var content = await Task.Run(Read);
            _reading = false;
            if (_tree.ContextMenu is { IsOpen: true })
                _refresh.Start();
            else
                Show(content);
        };
        service.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        App.Current.Transcode.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        App.Current.Adoptions.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        Action onStatus = () => Dispatcher.UIThread.Post(() => SetSummary(_summaryText));
        AttachedToVisualTree += (_, _) =>
        {
            App.Current.Publishing.StatusChanged += onStatus;
            SetSummary(_summaryText);
        };
        DetachedFromVisualTree += (_, _) => App.Current.Publishing.StatusChanged -= onStatus;
        Show(Read());
    }

    /// <summary>Sets the summary line; the publishing status is always appended.</summary>
    private void SetSummary(string text)
    {
        _summaryText = text;
        var status = App.Current.Publishing.Status;
        _summary.Text = string.IsNullOrEmpty(status) ? text : $"{text} · {status}";
    }

    /// <summary>The only node selected; null when there is none or more than one.</summary>
    private LibraryNode? Selected => SelectedNodes() is [var node] ? node : null;

    private List<LibraryNode> SelectedNodes() => _tree.SelectedItems.OfType<LibraryNode>().ToList();

    /// <summary>
    /// What the transcode list shows: the files of the chosen library or item and everything under it, null = all. With a
    /// video chosen, the files around it, and as second value the video's own file ("" when it has none). Raised for a
    /// new choice and when the tree changed under the same one.
    /// </summary>
    public event Action<LibraryScope?, string?>? ScopeChanged;

    /// <summary>The user chose a node here, after <see cref="ScopeChanged"/>: what kind it is, and a video's own file.</summary>
    public event Action<LayoutKind, string?>? Chosen;

    private bool _reloading, _reading;
    // The selection is being set from the list, which must keep showing what it shows.
    private bool _revealing;
    // The list showed another video since the last click here.
    private bool _revealed;
    private bool _raising;
    // The nodes whose files the list shows: not always the selected ones.
    private IReadOnlyList<string> _listKeys = [];
    // The library they are in when several were chosen: shown when all of them are gone.
    private string? _listLibrary;
    private bool _severalChosen, _choosing;

    private List<LibraryNode> ListNodes() => Flatten(_roots).Where(n => _listKeys.Contains(n.Key)).ToList();

    private void ChooseSelected()
    {
        _choosing = false;
        var nodes = SelectedNodes();
        _severalChosen = nodes.Count > 1;
        if (!_severalChosen)
        {
            Choose(nodes.FirstOrDefault());
            return;
        }
        _revealed = false;
        _listKeys = nodes.Select(n => n.Key).ToList();
        _listLibrary = LibraryNode.PathTo(_roots, n => n == nodes[0]).FirstOrDefault()?.Key;
        RaiseScope();
        var kinds = nodes.Select(n => n.Kind).Distinct().ToList();
        Chosen?.Invoke(kinds.Count == 1 ? kinds[0] : LayoutKind.Media, null);
    }

    /// <summary>The user chose a node (null = nothing): the list follows.</summary>
    private void Choose(LibraryNode? node)
    {
        _revealed = false;
        _listLibrary = null;
        _listKeys = node == null ? [] : [LibraryNode.ListLevel(LibraryNode.PathTo(_roots, n => n == node)).Key];
        RaiseScope(node is { Item.IsContainer: false } ? node.File ?? "" : null);
        if (node != null)
            Chosen?.Invoke(node.Kind, node.File);
    }

    /// <summary>Selects the video with this file and opens the way to it; the list keeps what it shows.</summary>
    public void Reveal(string sha256)
    {
        // The list selects a file as part of following a choice made here.
        if (_raising || SelectedNodes().Any(n => n.File == sha256))
            return;
        _revealed = true;
        IReadOnlyList<LibraryNode> path = [];
        if (Flatten(ListNodes()).FirstOrDefault(n => n.File == sha256) is { } near)
            path = LibraryNode.PathTo(_roots, n => n == near);
        if (path.Count == 0)
            path = LibraryNode.PathTo(_roots, n => n.File == sha256);
        if (path.Count == 0)
            return;
        foreach (var parent in path.SkipLast(1))
            parent.IsExpanded = true;
        _revealing = true;
        try
        {
            _tree.SelectedItem = path[^1];
            _severalChosen = false;
        }
        finally
        {
            _revealing = false;
        }
        // Once the opened branches are laid out.
        Dispatcher.UIThread.Post(() => _tree.TreeContainerFromItem(path[^1])?.BringIntoView(), DispatcherPriority.Background);
    }

    private void RaiseScope(string? file = null)
    {
        if (_reloading)
            return;
        _raising = true;
        try
        {
            RaiseScopeCore(file);
        }
        finally
        {
            _raising = false;
        }
    }

    private void RaiseScopeCore(string? file)
    {
        var nodes = ListNodes();
        if (nodes.Count == 0 && _listLibrary is { } library)
        {
            (_listKeys, _listLibrary) = ([library], null);
            nodes = ListNodes();
        }
        if (nodes.Count == 0)
        {
            _listKeys = [];
            ScopeChanged?.Invoke(null, file);
            return;
        }
        LibraryScope scope;
        try
        {
            scope = LibraryScope.Of(_service.Store, nodes is [{ Kind: LayoutKind.Unsorted }],
                Flatten(nodes).Where(n => n.Item != null).Select(n => n.Item!.Id).ToHashSet());
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Log.Error("Library", e.Message);
            return;
        }
        ScopeChanged?.Invoke(scope, file);
    }

    /// <summary>The choice when the program opens.</summary>
    public void SelectUnsorted() => _tree.SelectedItem = _roots.FirstOrDefault(n => n.Item == null && n.Library?.Id == LibraryStore.UnsortedId);

    /// <summary>Selects nothing, which shows the files of all libraries.</summary>
    public void ClearSelection()
    {
        if (_tree.SelectedItem != null)
        {
            _tree.SelectedItem = null;
            if (_choosing)
                ChooseSelected();
        }
        else if (_listKeys.Count > 0)
            Choose(null);
    }

    internal static readonly IBrush LocalBrush = Brush.Parse("#C8C8C8"), GpuBrush = Brush.Parse("#D8C8F5"), CpuBrush = Brush.Parse("#A8DDB5"), StreamText = Brush.Parse("#202020");

    private static Control NodeView(LibraryNode node)
    {
        // As wide as its text; in a narrow panel the title is cut, not the detail.
        var line = new DockPanel { HorizontalSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        var tag = new Border
        {
            Padding = new Thickness(4, 0), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = node.Tag, FontSize = 10 },
        };
        tag.Bind(Border.BackgroundProperty, tag.GetResourceObservable("SystemControlBackgroundBaseLowBrush"));
        line.Children.Add(tag);
        if (node.Lacks is { } field)
        {
            var sign = Controls.Icons.Of(Material.Icons.MaterialIconKind.AlertCircle, 16, Brush.Parse("#E5484D"));
            sign.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(sign, $"没有{field}，归档以名称命名");
            line.Children.Add(sign);
        }
        if (node.Detail != null)
        {
            var detail = new TextBlock { Text = node.Detail, Opacity = 0.55, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(detail, Avalonia.Controls.Dock.Right);
            line.Children.Add(detail);
        }
        var title = new TextBlock
        {
            Text = node.Title, FontWeight = node.Library != null ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(title, node.Item?.Name ?? node.Title);
        line.Children.Add(title);
        if (node.Streams.Count == 0)
            return line;

        // Second line: the current stream, as in the transcode list (purple = GPU, green = CPU, gray = not uploaded yet).
        var streams = new WrapPanel { ItemSpacing = 4, LineSpacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var stream in node.Streams)
        {
            var border = QualityTag(stream.Text, stream.Local ? LocalBrush : stream.Gpu ? GpuBrush : CpuBrush);
            ToolTip.SetTip(border, stream.Encoder);
            streams.Children.Add(border);
        }
        return new StackPanel { Margin = new Thickness(0, 4), Children = { line, streams } };
    }

    internal static Border QualityTag(string text, IBrush background) => new()
    {
        Background = background, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 1),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = StreamText },
    };

    /// <param name="Text">Everything the tree shows, to tell whether something changed.</param>
    private sealed record TreeContent(IReadOnlyList<LibraryRecord> Libraries, IReadOnlyList<ItemRecord> Items, Dictionary<string, string> Sources,
        HashSet<string> Transcoded, IReadOnlyDictionary<string, (string? OutputId, IReadOnlyList<StreamTag> Tags)> Streams,
        IReadOnlyDictionary<string, string> Lacking, IReadOnlyDictionary<string, string> Shown, string Text, string? Problem = null);

    private TreeContent Read()
    {
        IReadOnlyList<LibraryRecord> libraries;
        IReadOnlyList<ItemRecord> items;
        Dictionary<string, string> sources;
        HashSet<string> transcoded;
        IReadOnlyDictionary<string, (string? OutputId, IReadOnlyList<StreamTag> Tags)> streams;
        IReadOnlyDictionary<string, string> lacking, shown;
        try
        {
            libraries = _service.Store.ListLibraries();
            items = _service.Store.ListAllItems();
            sources = _service.Store.ListFiles().Where(f => f.Role == LibraryStore.SourceRole).ToDictionary(f => f.ItemId, f => f.Sha256);
            transcoded = App.Current.Transcode.Store.ListOutputs().Select(o => o.Sha256).ToHashSet();
            streams = App.Current.Transcode.Store.ListStreams();
            lacking = Storages.ArchiveFields.Missing(libraries, items, _service.Scrapes);
            shown = Storages.ArchiveFields.Shown(libraries, items, _service.Scrapes);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            return new TreeContent([], [], [], [], new Dictionary<string, (string?, IReadOnlyList<StreamTag>)>(), new Dictionary<string, string>(),
                new Dictionary<string, string>(), "", e.Message);
        }

        var text = JsonSerializer.Serialize(libraries) + string.Join('\n', items.Select(i => JsonSerializer.Serialize(new object?[]
        {
            i.Id, i.LibraryId, i.ParentId, i.Kind, i.Name, i.SortName, i.SortOrder, i.Number, i.StreamingStorageId, i.ArchiveFolder, i.DateModified,
            sources.GetValueOrDefault(i.Id), sources.TryGetValue(i.Id, out var file) && transcoded.Contains(file),
            file != null && streams.TryGetValue(file, out var stream) ? stream.Tags : null, lacking.GetValueOrDefault(i.Id), shown.GetValueOrDefault(i.Id),
        })));
        return new TreeContent(libraries, items, sources, transcoded, streams, lacking, shown, text);
    }

    /// <summary>Rebuilds the tree, keeping expanded nodes and the selection.</summary>
    private void Show(TreeContent content)
    {
        if (content.Problem is { } problem)
        {
            SetSummary("读取媒体库失败：" + problem);
            return;
        }
        // Encoding reports progress all the time: an unchanged tree is left alone, with its selection, drag and menu.
        if (content.Text == _shown)
            return;
        _shown = content.Text;
        var (libraries, items, sources, transcoded, streams, _, _, _, _) = content;

        var selectedKeys = SelectedNodes().Select(n => n.Key).ToHashSet();
        foreach (var node in Flatten(_roots))
        {
            if (node.IsExpanded)
                _expanded.Add(node.Key);
            else
                _expanded.Remove(node.Key);
        }
        var byParent = items.ToLookup(i => (i.LibraryId, i.ParentId));
        // Rebuilding drops and restores the selection; only a different result counts as a new choice.
        _reloading = true;
        _roots.Clear();
        // 未分类 always comes first.
        foreach (var library in libraries.OrderBy(l => l.Id == LibraryStore.UnsortedId ? 0 : 1))
        {
            var isNew = _knownLibraries.Add(library.Id);
            var node = new LibraryNode(library, null, null) { IsExpanded = _expanded.Contains(library.Id) || isNew };
            AddChildren(node, library.Id, null, byParent, content);
            _roots.Add(node);
        }
        _empty.IsVisible = _roots.Count == 0;
        var videos = items.Count(i => i.Kind == ItemKind.Video);
        var missing = items.Count(i => i.Kind == ItemKind.Video && !sources.ContainsKey(i.Id));
        var pending = items.Count(i => i.Kind == ItemKind.Video && sources.TryGetValue(i.Id, out var s) && !transcoded.Contains(s));
        SetSummary($"{libraries.Count} 个库 · {items.Count} 个项目 · {videos - missing} 个视频" + (missing > 0 ? $" · {missing} 个无文件" : "") + (pending > 0 ? $"（{pending} 个未转码，发布时跳过）" : ""));
        foreach (var again in Flatten(_roots).Where(n => selectedKeys.Contains(n.Key)).ToList())
            _tree.SelectedItems.Add(again);
        _severalChosen = SelectedNodes().Count > 1;
        _reloading = false;
        RaiseScope();
    }

    private void AddChildren(LibraryNode parent, string libraryId, string? parentId, ILookup<(string, string?), ItemRecord> byParent,
        TreeContent content)
    {
        var (sources, streams) = (content.Sources, content.Streams);
        foreach (var item in byParent[(libraryId, parentId)])
        {
            var detail = item.Kind is ItemKind.Video or ItemKind.Audio && !sources.ContainsKey(item.Id) ? "无文件" : null;
            var node = new LibraryNode(null, item, detail)
            {
                IsExpanded = _expanded.Contains(item.Id),
                File = sources.GetValueOrDefault(item.Id),
                Lacks = content.Lacking.GetValueOrDefault(item.Id),
                Shown = content.Shown.GetValueOrDefault(item.Id),
                Streams = sources.TryGetValue(item.Id, out var source) && streams.TryGetValue(source, out var stream) ? stream.Tags : [],
            };
            AddChildren(node, libraryId, item.Id, byParent, content);
            parent.Children.Add(node);
        }
    }

    private static IEnumerable<LibraryNode> Flatten(IEnumerable<LibraryNode> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(Flatten(n.Children)));

    private LibraryNode? NodeAt(object? source) =>
        (source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext as LibraryNode;

    // Commands

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action<LibraryNode?> action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action(Selected);
            menu.Items.Add(item);
            return item;
        }
        Separator Line()
        {
            var line = new Separator();
            menu.Items.Add(line);
            return line;
        }
        // Empty space.
        var newLibrary = Item("添加媒体库…", n => _ = NewLibraryAsync());
        var blankLine = Line();
        var publish = Item("立即发布", n => _ = PublishAsync());
        // A library.
        var addToLibrary = Item("添加媒体…", n => AddMedia(n, null));
        var properties = Item("属性…", n => _ = PropertiesAsync(n));
        // An item.
        var addSession = Item("添加分组…", n => AddMedia(n, null, add: ItemKind.Session));
        var addVideo = Item("添加视频…", n => AddMedia(n, null, add: ItemKind.Video));
        var file = Item("添加媒体…", n => AddMedia(null, null, FilesOf(n!)));
        var bitrate = Item("设置码率…", async _ => await SetBitrateAsync(SelectedNodes()));
        var streaming = new MenuItem { Header = "流媒体存储" };
        menu.Items.Add(streaming);
        var episodes = Item("更新分集", n => _ = UpdateEpisodesAsync(n));
        var archive = Item("归档目录…", n => _ = ArchiveFolderAsync(n));
        var itemLine1 = Line();
        var edit = Item("属性…", n =>
        {
            if (n != null)
                Edit(n);
        });
        var delete = Item("删除…", async _ => await DeleteAsync(SelectedNodes()));
        Control[] blankItems = [newLibrary, blankLine, publish];
        Control[] libraryItems = [addToLibrary, properties];
        Control[] itemItems = [addSession, addVideo, file, bitrate, episodes, streaming, archive, itemLine1, edit, delete];
        menu.Opening += (_, e) =>
        {
            var several = SelectedNodes();
            if (several.Count > 1)
            {
                // Only what can be done to all of them.
                foreach (var c in blankItems.Concat(libraryItems).Concat(itemItems))
                    c.IsVisible = c == bitrate || c == itemLine1 || c == delete;
                bitrate.IsEnabled = VideosOf(several).Count > 0;
                delete.IsEnabled = several.All(s => s.Item != null);
                return;
            }
            delete.IsEnabled = true;
            var n = Selected;
            if (n is { Kind: LayoutKind.Unsorted })
            {
                e.Cancel = true;
                return;
            }
            foreach (var c in blankItems)
                c.IsVisible = n == null;
            foreach (var c in libraryItems)
                c.IsVisible = n?.Library != null;
            foreach (var c in itemItems)
                c.IsVisible = n?.Item != null;
            if (n?.Item == null)
                return;
            var unsorted = IsUnsorted(n);
            addSession.IsVisible = n.Item.Kind == ItemKind.Collection && !unsorted;
            addVideo.IsVisible = n.Item.IsContainer;
            // Its videos are filed.
            file.IsVisible = unsorted;
            file.IsEnabled = FilesOf(n).Count > 0;
            bitrate.IsEnabled = VideosOf([n]).Count > 0;
            streaming.IsVisible = !unsorted;
            // Streaming storage applies to a media (Collection) or a top-level Video.
            streaming.IsEnabled = n.Item.Kind == ItemKind.Collection || n.Item is { Kind: ItemKind.Video, ParentId: null };
            // A movie's media has a TMDb id too, but holds its video directly. 未分类 has no 分组 for the seasons.
            episodes.IsVisible = !unsorted && n.Item.Kind == ItemKind.Collection && n.Item.ProviderIds.ContainsKey("Tmdb")
                                 && n.Children.All(c => c.Item?.Kind != ItemKind.Video);
            episodes.IsEnabled = !_updatingEpisodes && !string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey);
            archive.IsEnabled = n.Item.ParentId == null && !unsorted && App.Current.Storages.Archive != null;
            if (streaming.IsEnabled)
                FillStreamingMenu(streaming, n.Item);
        };
        return menu;
    }

    private async Task PublishAsync()
    {
        try
        {
            SetSummary(await App.Current.Publishing.PublishNowAsync());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            SetSummary("发布失败：" + e.Message);
            Log.Error("Library", e.Message);
        }
    }

    /// <summary>属性 of a library: name, category, cover and locations; deleting an empty one is offered there too.</summary>
    private async Task PropertiesAsync(LibraryNode? node)
    {
        if (node?.Library is not { } library || IsUnsorted(node) || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var cover = _service.Store.GetLibraryImage(library.Id);
        var dialog = new LibraryPropertiesDialog(library, node.Children.Count > 0, App.Current.Storages.List(), App.Current.Storages.Defaults(),
            cover == null ? null : _service.Images.PathOf(cover), Storages.ArchiveFields.Choices(library, _service.Store.ListAllItems(), _service.Scrapes));
        switch (await dialog.ShowDialog<LibraryPropertiesDialog.Outcome>(owner))
        {
            case LibraryPropertiesDialog.Outcome.Saved:
                Run(() =>
                {
                    if (dialog.NameText != library.Name || dialog.Category != library.Category)
                        _service.Store.UpdateLibrary(library.Id, dialog.NameText, dialog.Category);
                    var locations = dialog.Locations;
                    if (locations != library.Locations)
                        SetStreaming(() => _service.Store.SetLocations(library.Id, locations));
                    if (dialog.NameField != library.NameField)
                        _service.Store.SetNameField(library.Id, dialog.NameField);
                    if (dialog.ArchiveField != library.ArchiveField)
                        _service.Store.SetArchiveField(library.Id, dialog.ArchiveField);
                });
                if (dialog.CoverChanged)
                    await SetCoverAsync(library.Id, dialog.Cover);
                break;
            case LibraryPropertiesDialog.Outcome.Delete:
                if (await new ConfirmDialog("删除", $"删除媒体库“{library.Name}”？").ShowDialog<bool>(owner))
                    Run(() => _service.Store.DeleteLibrary(library.Id));
                break;
        }
    }

    private async Task SetCoverAsync(string libraryId, string? file)
    {
        try
        {
            _service.Store.SetLibraryImage(libraryId, file == null ? null : await _service.Images.ImportFileAsync(file));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            SetSummary("设置封面失败：" + e.Message);
            Log.Error("Library", e.Message);
        }
    }

    private bool _updatingEpisodes;

    /// <summary>更新分集: lists every released episode of a series, also those without a file.</summary>
    private async Task UpdateEpisodesAsync(LibraryNode? node)
    {
        if (node?.Item is not { } series || _updatingEpisodes)
            return;
        _updatingEpisodes = true;
        try
        {
            var progress = new Progress<string>(text =>
            {
                if (_updatingEpisodes)
                    SetSummary(text);
            });
            var result = await Task.Run(() => _service.UpdateEpisodesAsync(series, progress));
            foreach (var warning in result.Warnings)
                Log.Warning("Library", warning);
            var added = result.Created.Count(i => i.Kind == ItemKind.Video);
            Log.Info("Library", $"Updated the episodes of {series.Name}: {added} added");
            _updatingEpisodes = false;
            SetSummary(added > 0 ? $"已补上 {added} 集" : "分集已是最新");
        }
        catch (Exception e)
        {
            _updatingEpisodes = false;
            SetSummary("更新分集失败：" + e.Message);
            Log.Error("Library", e.Message);
        }
    }

    /// <summary>归档目录 of a media; the organizer then moves its archived files there.</summary>
    private async Task ArchiveFolderAsync(LibraryNode? node)
    {
        if (node?.Item is not { } item || App.Current.Storages.Archive is not { } archive || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var videos = _service.Store.ListChildren(item.LibraryId, item.Id).Where(i => i.Kind == ItemKind.Video).ToList();
        var standard = Storages.ArchiveNaming.FolderOf(item with { ArchiveFolder = null }, videos.Count == 1 ? videos[0] : null,
            Storages.ArchiveFields.Names(_service.Store, _service.Scrapes));
        var dialog = new ArchiveFolderDialog(item, standard, archive.IsObject ? null : archive.Path);
        if (await dialog.ShowDialog<bool>(owner))
            Run(() => _service.Store.SetArchiveFolder(item.Id, dialog.Folder));
    }

    private void FillStreamingMenu(MenuItem parent, ItemRecord item)
    {
        parent.Items.Clear();
        MenuItem Choice(string header, string? storageId)
        {
            var choice = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = item.StreamingStorageId == storageId };
            choice.Click += (_, _) => Run(() => SetStreaming(() => _service.Store.SetStreamingStorage(item.Id, storageId)));
            return choice;
        }
        var storages = App.Current.Storages.List();
        var inherited = StreamingTarget.ForLibrary(App.Current.Storages, _service.Store.GetLibrary(item.LibraryId), l => l.Streaming);
        parent.Items.Add(Choice($"跟随媒体库（{inherited?.Name ?? "未设置"}）", null));
        foreach (var storage in storages.Where(s => s.CanStream))
            parent.Items.Add(Choice(storage.Name, storage.Id));
    }

    /// <summary>Saves a streaming location, then starts uploads that were waiting for one.</summary>
    private static void SetStreaming(Action save)
    {
        save();
        _ = Task.Run(App.Current.Transcode.StartPendingWork);
    }

    private static bool IsUnsorted(LibraryNode node) =>
        (node.Library?.Id ?? node.Item!.LibraryId) == LibraryStore.UnsortedId;

    private async Task NewLibraryAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var dialog = new NamePromptDialog("新建媒体库", "新媒体库", LibraryCategory.Video);
        if (!await dialog.ShowDialog<bool>(owner))
            return;
        Run(() =>
        {
            var library = _service.Store.CreateLibrary(dialog.NameText, dialog.Category);
            _expanded.Add(library.Id);
        });
    }

    private async Task DeleteAsync(IReadOnlyList<LibraryNode> chosen)
    {
        // What is under another chosen one goes with it.
        var nodes = LibraryNode.Topmost(chosen);
        if (nodes.Count == 0 || nodes.Any(n => n.Item == null) || TopLevel.GetTopLevel(this) is not Window owner)
            return;
        await DeleteVideos.ItemsAsync(owner, (nodes.Count == 1 ? $"“{nodes[0].Title}”" : $"选中的 {nodes.Count} 个条目")
            + (nodes.Any(n => n.Children.Count > 0) ? "及其子项目" : ""), nodes.Select(n => n.Key).ToList());
    }

    private IList<LibraryNode> SiblingsOf(LibraryNode node) =>
        node.Library != null ? _roots : Flatten(_roots).FirstOrDefault(p => p.Children.Contains(node))?.Children ?? (IList<LibraryNode>)[];

    /// <summary>Library and parent item that new children of <paramref name="node"/> go to.</summary>
    private static (string LibraryId, string? ParentId) Location(LibraryNode node) =>
        node.Library is { } library ? (library.Id, null) : (node.Item!.LibraryId, node.Item.Id);

    /// <summary>The files of the node and of everything under it.</summary>
    private static List<string> FilesOf(LibraryNode node) => Flatten([node]).Select(n => n.File).OfType<string>().Distinct().ToList();

    private static List<string> VideosOf(IEnumerable<LibraryNode> nodes) =>
        Flatten(nodes).Where(n => n.Item?.Kind == ItemKind.Video).Select(n => n.File).OfType<string>().Distinct().ToList();

    /// <summary>The videos' files on this computer or in the archive, to be tested and encoded like dropped ones.</summary>
    public event Action<IReadOnlyList<string>>? BitrateWanted;

    private async Task SetBitrateAsync(IReadOnlyList<LibraryNode> nodes)
    {
        var videos = VideosOf(nodes);
        var paths = await Task.Run(() => videos.Select(App.Current.Transcode.LocateSource).Where(File.Exists).OfType<string>().ToList());
        if (paths.Count < videos.Count)
            SetSummary($"{videos.Count - paths.Count} 个视频在本机和归档目录中都没有文件");
        if (paths.Count > 0)
            BitrateWanted?.Invoke(paths);
    }

    // Also covers the file-drop path in OnDrop, which calls this.
    private async void AddMedia(LibraryNode? at, IReadOnlyList<string>? paths, IReadOnlyList<string>? files = null, ItemKind? add = null)
    {
        if (!await StorageRequiredDialog.CheckAsync(this))
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        // Media goes into the selected container, or next to the selected item.
        string? libraryId = null, parentId = null;
        if (at != null)
        {
            if (at.Library != null || at.Item!.IsContainer)
                (libraryId, parentId) = Location(at);
            else
                (libraryId, parentId) = (at.Item.LibraryId, at.Item.ParentId);
        }
        // Nothing is meant for the top of 未分类: the window asks where to.
        if (libraryId == LibraryStore.UnsortedId && parentId == null)
            libraryId = null;
        await AddMediaChooser.StartAsync(owner, _service, libraryId, parentId, paths, files, add);
    }

    private void Edit(LibraryNode node)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        if (node.Library != null)
        {
            _ = PropertiesAsync(node);
            return;
        }
        ItemEditorWindow.Open(_service, node.Item!.Id, owner);
    }

    /// <summary>Runs a store write, reporting errors in the status line.</summary>
    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            SetSummary(e.Message);
            Log.Error("Library", e.Message);
        }
    }

    // Drag and drop

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_tree).Properties;
        // Right click on empty space: the menu is about the whole panel (添加媒体库), not the last selection.
        if (point.IsRightButtonPressed && NodeAt(e.Source) == null)
            _tree.SelectedItem = null;
        if (!point.IsLeftButtonPressed)
            return;
        if (NodeAt(e.Source) == null && (e.Source as Visual)?.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>(includeSelf: true) == null)
            ClearSelection();
        _pressed = e;
        _pressedAt = e.GetPosition(_tree);
        _pressedNode = NodeAt(e.Source);
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed == null || _pressedNode == null || !e.GetCurrentPoint(_tree).Properties.IsLeftButtonPressed)
            return;
        var delta = e.GetPosition(_tree) - _pressedAt;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 8)
            return;
        var pressed = _pressed;
        _pressed = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, _pressedNode.Key));
        await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Move);
    }

    private enum DropPlace
    {
        Before,
        Into,
        After,
    }

    /// <summary>Where a drop at this point would go; null if not allowed.</summary>
    private (LibraryNode Target, DropPlace Place)? DropTarget(DragEventArgs e, LibraryNode dragged)
    {
        if (NodeAt(e.Source) is not { } target || target == dragged)
            return null;
        var container = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true);
        var header = container?.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == "PART_Header") ?? (Control?)container;
        var y = header != null ? e.GetPosition(header).Y / Math.Max(1, header.Bounds.Height) : 0.5;
        if (dragged.Library != null)
            return target.Library != null && !IsUnsorted(dragged) && !IsUnsorted(target) ? (target, y < 0.5 ? DropPlace.Before : DropPlace.After) : null;
        // Never into its own subtree.
        if (Flatten([dragged]).Contains(target))
            return null;
        var canHold = target.Library != null || target.Item!.IsContainer;
        if (IsUnsorted(target))
        {
            // Videos, and 媒体 without 分组, which stay at its top.
            var media = dragged.Item!.Kind == ItemKind.Collection;
            if (!media && dragged.Item.Kind != ItemKind.Video || dragged.Children.Any(c => c.Item!.IsContainer))
                return null;
            if (media && target.Item?.ParentId != null)
                return (_roots.First(IsUnsorted), DropPlace.Into);
            canHold = target.Library != null || target.Item!.IsContainer && !media;
        }
        if (canHold && (target.Library != null || y is > 0.25 and < 0.75))
            return (target, DropPlace.Into);
        return (target, y < 0.5 ? DropPlace.Before : DropPlace.After);
    }

    private LibraryNode? Dragged(DragEventArgs e) =>
        e.DataTransfer.TryGetValue(NodeFormat) is { } key ? Flatten(_roots).FirstOrDefault(n => n.Key == key) : null;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = NodeAt(e.Source) != null || _roots.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
            return;
        }
        e.DragEffects = Dragged(e) is { } dragged && DropTarget(e, dragged) != null ? DragDropEffects.Move : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is { } files)
        {
            var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count > 0)
                AddMedia(NodeAt(e.Source) ?? Selected, paths);
            return;
        }
        if (Dragged(e) is not { } dragged || DropTarget(e, dragged) is not var (target, place))
            return;
        if (dragged.Library != null)
        {
            var ids = _roots.Where(r => r != dragged).Select(r => r.Key).ToList();
            var at = ids.IndexOf(target.Key) + (place == DropPlace.After ? 1 : 0);
            ids.Insert(at, dragged.Key);
            Run(() => _service.Store.ReorderLibraries(ids));
            return;
        }
        if (place == DropPlace.Into)
        {
            var (libraryId, parentId) = Location(target);
            target.IsExpanded = true;
            Run(() => _service.Store.MoveItem(dragged.Key, libraryId, parentId, int.MaxValue));
            return;
        }
        var siblings = SiblingsOf(target).Where(s => s != dragged).ToList();
        var index = siblings.IndexOf(target) + (place == DropPlace.After ? 1 : 0);
        var item = target.Item!;
        Run(() => _service.Store.MoveItem(dragged.Key, item.LibraryId, item.ParentId, index));
    }
}

/// <summary>A library or item in the tree.</summary>
public sealed class LibraryNode(LibraryRecord? library, ItemRecord? item, string? detail) : INotifyPropertyChanged
{
    private bool _isExpanded;

    public event PropertyChangedEventHandler? PropertyChanged;

    public LibraryRecord? Library { get; } = library;
    public ItemRecord? Item { get; } = item;
    public string Key => Library?.Id ?? Item!.Id;
    public string Title => Library?.Name ?? Shown ?? Item!.Name;
    /// <summary>The value of the field the library shows its media by; null: the name.</summary>
    public string? Shown { get; init; }
    public LayoutKind Kind => Library?.Id == LibraryStore.UnsortedId ? LayoutKind.Unsorted
        : Library != null || Item!.IsContainer ? LayoutKind.Media : LayoutKind.Video;
    public string? Detail { get; } = detail;
    /// <summary>Hash of the file the item was made from; null when it has none.</summary>
    public string? File { get; init; }
    /// <summary>The name of the field the library names its archive after, when the item has none.</summary>
    public string? Lacks { get; init; }
    /// <summary>What the file's current stream offers.</summary>
    public IReadOnlyList<StreamTag> Streams { get; init; } = [];
    public string Tag => Library?.Id == LibraryStore.UnsortedId ? "未分类" : Library != null ? CategoryChoice.All.First(c => c.Value == Library.Category).Name + "库" : ItemKindNames.Of(Item!.Kind);
    public ObservableCollection<LibraryNode> Children { get; } = [];

    /// <summary>From a root down to the first node that fits; empty when there is none.</summary>
    public static IReadOnlyList<LibraryNode> PathTo(IEnumerable<LibraryNode> nodes, Func<LibraryNode, bool> fits)
    {
        foreach (var node in nodes)
        {
            if (fits(node))
                return [node];
            if (PathTo(node.Children, fits) is { Count: > 0 } below)
                return [node, .. below];
        }
        return [];
    }

    /// <summary>Those that are not under another one of them.</summary>
    public static IReadOnlyList<LibraryNode> Topmost(IReadOnlyList<LibraryNode> nodes) =>
        nodes.Where(n => !nodes.Any(other => other != n && PathTo(other.Children, c => c == n).Count > 0)).ToList();

    /// <summary>
    /// The node whose files are listed when the last one of <paramref name="path"/> is chosen: a library, 媒体 or 分组
    /// itself; for a video the nearest level above it that holds more than this one file, else its library.
    /// </summary>
    public static LibraryNode ListLevel(IReadOnlyList<LibraryNode> path) =>
        path[^1] is { Item.IsContainer: false }
            ? path.SkipLast(1).LastOrDefault(n => n.Files() > 1) ?? path[0]
            : path[^1];

    private int Files() => (File == null ? 0 : 1) + Children.Sum(c => c.Files());

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
        }
    }
}
