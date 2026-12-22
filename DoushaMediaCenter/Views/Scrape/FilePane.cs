using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>
/// Left side of 添加媒体: where it goes, the files with their season and episode, and the episodes without a file. In the
/// step of the videos the selected row is the one being edited.
/// </summary>
internal sealed class FilePane : UserControl
{
    private readonly LibraryService _service;
    private readonly AddPlan _plan;
    private readonly ObservableCollection<AddNode> _rows = [];
    private readonly Dictionary<AddNode, Action> _shown = [];
    private readonly ListBox _list;
    private readonly CheckBox _grouped = new() { Content = "分组", FontSize = 12, MinHeight = 0 };
    private readonly TextBlock _place = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private bool _syncing;

    /// <param name="chooseTarget">No place was chosen yet.</param>
    public FilePane(LibraryService service, AddPlan plan, bool chooseTarget)
    {
        (_service, _plan) = (service, plan);
        Control place = _place;
        if (chooseTarget)
        {
            var targets = Targets();
            var box = new ComboBox { ItemsSource = targets, HorizontalAlignment = HorizontalAlignment.Stretch, SelectedItem = targets.First(t => t.LibraryId == plan.LibraryId) };
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedItem is Target target)
                    Change(() => _plan.SetTarget(target.LibraryId, target.ParentId));
            };
            place = box;
        }

        _grouped.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing)
                Change(() => _plan.SetGrouped(_grouped.IsChecked == true));
        };
        _list = new ListBox
        {
            ItemsSource = _rows, Background = Brushes.Transparent,
            ItemTemplate = new FuncDataTemplate<AddNode>((node, _) => node == null ? null : Row(node)),
        };
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(8, 5)), new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) },
        });
        _list.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _list.SelectedItem is AddNode node)
                Selected?.Invoke(node);
        };
        Content = new DockPanel
        {
            Margin = new Thickness(12, 10),
            Children =
            {
                new DockPanel { HorizontalSpacing = 10, MinHeight = 32, Children = { Ui.Gray("添加到").Left(), place } }.Top(),
                new DockPanel
                {
                    Margin = new Thickness(0, 10, 0, 6), HorizontalSpacing = 8,
                    Children =
                    {
                        Ui.Row(Ui.Small("添加文件…", () => _ = PickAsync()), Ui.Small("已有文件…", () => _ = PickRecordedAsync())).Left(), _grouped.Right(), new Panel(),
                    },
                }.Top(),
                _list,
            },
        };
        Background = Brushes.Transparent;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (e.DataTransfer.TryGetFiles() is { } items)
                await AddPathsAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
        });
    }

    /// <summary>Before and after the plan changes here.</summary>
    public event Action? Changing;

    public event Action? Changed;

    /// <summary>These files were added.</summary>
    public event Action<IReadOnlyList<AddFile>>? Reading;

    /// <summary>The user selected a video.</summary>
    public event Action<AddNode>? Selected;

    private void Change(Action change)
    {
        Changing?.Invoke();
        change();
        Changed?.Invoke();
    }

    /// <summary>Shows the plan as it is now. Rows that are there already stay where they are.</summary>
    /// <param name="selected">The video being edited; null in the other steps.</param>
    public void Sync(AddNode? selected)
    {
        _syncing = true;
        _place.Text = string.Join(" › ", new[]
        {
            _service.Store.GetLibrary(_plan.LibraryId)?.Name, _plan.Media?.Name, _plan.Parent is { } parent && parent.Id != _plan.Media?.Id ? parent.Name : null,
        }.OfType<string>());
        ToolTip.SetTip(_place, _place.Text);
        _grouped.IsVisible = _plan is { IsScraped: false, CanGroup: true, Add: null };
        _grouped.IsChecked = _plan.IsGrouped;

        var wanted = _plan.Videos.ToHashSet();
        for (var i = _rows.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_rows[i]))
                _rows.RemoveAt(i);
        var there = _rows.ToHashSet();
        var files = _rows.Count(r => r.File != null);
        foreach (var node in _plan.Videos.Where(v => v.File != null && !there.Contains(v)))
            _rows.Insert(files++, node);
        var open = _plan.Videos.Where(v => v.File == null).ToList();
        for (var i = 0; i < open.Count; i++)
            if (files + i >= _rows.Count || _rows[files + i] != open[i])
                _rows.Insert(files + i, open[i]);
        _list.SelectedItem = selected;
        if (selected != null)
            _list.ScrollIntoView(selected);
        _syncing = false;
        foreach (var show in _shown.Values.ToList())
            show();
    }

    private Control Row(AddNode node)
    {
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (node.File is not { } file)
        {
            name.Opacity = 0.6;
            return Track(new DockPanel { HorizontalSpacing = 8, Children = { Ui.Gray($"S{node.Season:00}E{node.Episode:00}").Left(), Ui.Gray("无文件").Right(), name } },
                () => name.Text = node.Title);
        }
        name.Text = file.Name;
        ToolTip.SetTip(name, file.Path ?? file.Name);
        var (season, episode) = (Number(file.Season, 999), Number(file.Episode, 9999));
        var numbers = Ui.Row(Ui.Gray("季"), season, Ui.Gray("集"), episode);
        var detail = Ui.Gray();
        var line = new DockPanel { HorizontalSpacing = 8, Children = { numbers.Left(), detail } };
        foreach (var box in new[] { season, episode })
            box.ValueChanged += (_, _) =>
            {
                if (season.Value is { } s && episode.Value is { } e && ((int)s, (int)e) != (file.Season, file.Episode))
                    Change(() => _plan.Assign(file, (int)s, (int)e));
            };
        if (!file.Recorded.IsCompleted)
            _ = file.Recorded.ContinueWith(_ => _shown.GetValueOrDefault(node)?.Invoke(), TaskScheduler.FromCurrentSynchronizationContext());
        return Track(new StackPanel
        {
            Spacing = 4,
            Children = { new DockPanel { HorizontalSpacing = 6, Children = { Ui.Sign(Material.Icons.MaterialIconKind.Close, "移除", () => Change(() => _plan.Remove(file))).Right(), name } }, line },
        }, () =>
        {
            numbers.IsVisible = _plan.HasEpisodes && file.Kind == ItemKind.Video;
            detail.Text = !file.Recorded.IsCompleted ? "正在读取…" : file.IsUnreadable ? "无法读取" : file.Kind != ItemKind.Video ? ItemKindNames.Of(file.Kind)
                : !numbers.IsVisible || !_plan.IsScraped ? "" : node.Sources.Count == 0 ? "来源中没有" : node.Title;
            line.IsVisible = numbers.IsVisible || detail.Text.Length > 0;
        });

        // Rows are only there while they are in view.
        Control Track(Control view, Action show)
        {
            view.AttachedToVisualTree += (_, _) =>
            {
                _shown[node] = show;
                show();
            };
            view.DetachedFromVisualTree += (_, _) =>
            {
                if (_shown.GetValueOrDefault(node) == show)
                    _shown.Remove(node);
            };
            return view;
        }
    }

    private static NumericUpDown Number(int value, int maximum) => new NumericUpDown
    {
        Minimum = 0, Maximum = maximum, Value = value, FormatString = "0", ShowButtonSpinner = false, Width = 48, MinWidth = 0, MinHeight = 26,
        Padding = new Thickness(6, 4, 6, 3), FontSize = 12,
        // The text box inside has the theme's heights, whatever this one is told.
        Resources = { ["TextControlThemeMinHeight"] = 24.0, ["TextControlThemeMinWidth"] = 0.0 },
    }.CapWhileTyping();

    // Files

    private async Task PickAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择视频、图片或音乐", AllowMultiple = true });
        await AddPathsAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    private async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        var files = await AddMediaChooser.OpenAsync(paths);
        if (files.Count == 0)
            return;
        Change(() => _plan.AddFiles(files));
        Reading?.Invoke(files);
    }

    private async Task PickRecordedAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        var chosen = await new RecordedFilesDialog(_service, _plan.Files.Select(f => f.Sha256).OfType<string>().ToHashSet()).ShowDialog<IReadOnlyList<string>?>(owner);
        if (chosen is { Count: > 0 })
            Change(() => _plan.AddFiles(AddMediaChooser.Recorded(_service, chosen)));
    }

    // Place

    private sealed record Target(string LibraryId, string? ParentId, string Label)
    {
        public override string ToString() => Label;
    }

    private List<Target> Targets()
    {
        var targets = new List<Target>();
        foreach (var library in _service.Store.ListLibraries().OrderBy(l => l.Id == LibraryStore.UnsortedId))
        {
            targets.Add(new Target(library.Id, null, library.Name));
            var containers = _service.Store.ListItems(library.Id).Where(i => i.IsContainer).ToLookup(i => i.ParentId);
            Add(null, library.Name);

            void Add(string? parent, string path)
            {
                foreach (var item in containers[parent])
                {
                    targets.Add(new Target(library.Id, item.Id, $"{path} › {item.Name}"));
                    Add(item.Id, $"{path} › {item.Name}");
                }
            }
        }
        return targets;
    }
}
