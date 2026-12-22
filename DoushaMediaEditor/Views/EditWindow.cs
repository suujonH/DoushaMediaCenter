using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Edit;
using DoushaMediaEditor;

namespace DoushaMediaCenter.Views;

/// <summary>
/// The editor's window: the opened files on the left; on the right the home page (choose a function) or a function's page for the
/// selected file: 剪辑 (<see cref="CutPage"/>), 修复 (<see cref="FixPage"/>), 音视轨 (<see cref="TracksPage"/>). Selecting another
/// file keeps the function. One-shot: nothing is saved or restored, and the session directories are deleted on close.
/// </summary>
public sealed class EditWindow : ChromeWindow
{
    private enum PageKind { Home, Cut, Fix, Tracks, Merge }

    private sealed class FileEntry(string path)
    {
        public string Path { get; } = path;
        public string Name { get; } = System.IO.Path.GetFileName(path);

        /// <summary>Session keys used so far; the key changes when 音视轨 rewrites the file.</summary>
        public HashSet<string> Keys { get; } = [];
        public CutPage? Cut { get; set; }
        public FixPage? Fix { get; set; }
        public TracksPage? Tracks { get; set; }
        public IEnumerable<IEditPage> Pages => new IEditPage?[] { Cut, Fix, Tracks }.OfType<IEditPage>();
    }

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".mov", ".webm", ".ts", ".m2ts", ".mts", ".avi", ".wmv", ".flv", ".mpg", ".mpeg", ".vob", ".ogv", ".rmvb", ".3gp",
    };

    private readonly CancellationTokenSource _lifetime = new();
    private readonly ObservableCollection<FileEntry> _entries = [];
    private readonly ListBox _files = new();
    private readonly Control _side;
    private readonly Button _cutChoice = Choice("剪辑", "删除选定的时间段");
    private readonly Button _fixChoice = Choice("修复", "去除台标、文字等画面区域");
    private readonly Button _tracksChoice = Choice("音视轨", "删除章节、封面和音轨");
    private readonly Button _mergeChoice = Choice("合并", "把多个视频接成一个");
    /// <summary>One for the window, not per file: clicking a file adds it there.</summary>
    private readonly MergePage _merge = new() { IsVisible = false };
    private readonly Button _openButton = new() { Content = "打开视频…", Classes = { "accent" }, Padding = new Thickness(16, 5), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _choiceStatus = new() { Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Control _home;
    private readonly TextBlock _message = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7,
        TextWrapping = TextWrapping.Wrap, IsVisible = false,
    };
    private readonly DockPanel _header = new() { IsVisible = false, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock _headerText = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.7 };
    // Live pages stay in here hidden: taking a video view out of the window would restart its picture.
    private readonly Panel _pages = new();
    private PageKind _kind = PageKind.Home;
    private (FileEntry Entry, IEditPage Page)? _current;
    private int _turn;
    private bool _closed;

    private static EditService Svc => App.Current.Edit;

    private FileEntry? Selected => _files.SelectedItem as FileEntry;

    public EditWindow(IReadOnlyList<string> paths)
    {
        Title = "编辑器";
        Width = 1440;
        Height = 820;
        MinWidth = 1180;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TitleBarContent = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { Bar("打开…", OpenPickerAsync), Bar("设置", ShowSettingsAsync) },
        };

        _files.ItemsSource = _entries;
        _files.ItemTemplate = new FuncDataTemplate<FileEntry>((entry, _) => entry == null ? null : Row(entry));
        _files.SelectionChanged += (_, _) => _ = ShowAsync();
        _files.Tapped += (_, e) =>
        {
            // Also for the file that is selected already; not for its ✕.
            if (_kind == PageKind.Merge && e.Source is Visual v && v.FindAncestorOfType<Button>(includeSelf: true) == null
                && v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is FileEntry clicked)
                _merge.Add(clicked.Path);
        };
        _files.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete || Selected is not { } entry)
                return;
            Remove(entry);
            e.Handled = true;
        };
        var title = new TextBlock { Text = "文件", FontWeight = FontWeight.SemiBold, Margin = new Thickness(2, 8, 0, 6) };
        DockPanel.SetDock(title, Avalonia.Controls.Dock.Top);
        _side = new DockPanel { Width = 220, IsVisible = false, Children = { title, _files } };

        _cutChoice.Click += (_, _) => Go(PageKind.Cut);
        _fixChoice.Click += (_, _) => Go(PageKind.Fix);
        _tracksChoice.Click += (_, _) => Go(PageKind.Tracks);
        _mergeChoice.Click += (_, _) => Go(PageKind.Merge);
        _openButton.Click += (_, _) => _ = OpenPickerAsync();
        _home = new StackPanel
        {
            Spacing = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Children = { _cutChoice, _fixChoice, _tracksChoice, _mergeChoice } },
                _openButton,
                _choiceStatus,
            },
        };

        var back = new Button { Content = "返回", Padding = new Thickness(16, 5), Focusable = false };
        back.Click += (_, _) => Go(PageKind.Home);
        DockPanel.SetDock(back, Avalonia.Controls.Dock.Right);
        _header.Children.Add(back);
        _header.Children.Add(_headerText);

        var right = new DockPanel();
        DockPanel.SetDock(_header, Avalonia.Controls.Dock.Top);
        right.Children.Add(_header);
        right.Children.Add(new Panel { Children = { _home, _message, _pages, _merge } });
        var root = new DockPanel { Margin = new Thickness(12, 4, 12, 12) };
        DockPanel.SetDock(_side, Avalonia.Controls.Dock.Left);
        root.Children.Add(_side);
        root.Children.Add(right);
        Content = root;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.DataTransfer.TryGetFiles() is { } items)
                Add(items.Select(f => f.TryGetLocalPath()).OfType<string>());
        });
        Closing += OnClosing;
        _ = ShowAsync();
        Add(paths);
    }

    // ---- layout ----

    private static Button Bar(string text, Func<Task> click)
    {
        var button = new Button
        {
            Content = text, Background = Brushes.Transparent, Padding = new Thickness(10, 4), Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => _ = click();
        return button;
    }

    private static Button Choice(string title, string hint) => new()
    {
        Width = 210, Height = 140,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = hint, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            },
        },
    };

    private Control Row(FileEntry entry)
    {
        var name = new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button
        {
            Content = Icons.Of(Material.Icons.MaterialIconKind.Close, 16), Padding = new Thickness(2), MinHeight = 0, MinWidth = 0, Focusable = false,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, _) => Remove(entry);
        Grid.SetColumn(close, 1);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent, Children = { name, close } };
        ToolTip.SetTip(row, entry.Path);
        return row;
    }

    // ---- files ----

    private async Task OpenPickerAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "打开视频", AllowMultiple = true });
        Add(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    /// <summary>Adds the files and selects the first of them; other files dropped along with videos are left out.</summary>
    private void Add(IEnumerable<string> paths)
    {
        var files = paths.Where(File.Exists).Select(Path.GetFullPath).ToList();
        if (files.Any(IsVideo))
            files = files.Where(IsVideo).ToList();
        FileEntry? first = null;
        foreach (var path in files)
        {
            var entry = _entries.FirstOrDefault(e => EditorOutput.SamePath(e.Path, path));
            if (entry == null)
                _entries.Add(entry = new FileEntry(path));
            first ??= entry;
        }
        _side.IsVisible = _entries.Count > 0;
        if (first != null)
            _files.SelectedItem = first;

        static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));
    }

    private void Remove(FileEntry entry)
    {
        var index = _entries.IndexOf(entry);
        if (index < 0)
            return;
        var selected = Selected == entry;
        if (_current?.Entry == entry)
            _current = null;
        Close(entry);
        _entries.RemoveAt(index);
        _merge.Remove(entry.Path);
        _side.IsVisible = _entries.Count > 0;
        if (selected && _entries.Count > 0)
            _files.SelectedIndex = Math.Min(index, _entries.Count - 1);
        else if (selected)
            _ = ShowAsync();
    }

    private void Drop(IEditPage page)
    {
        _pages.Children.Remove((Control)page);
        page.Shutdown();
    }

    private void Close(FileEntry entry)
    {
        foreach (var page in entry.Pages.ToList())
            Drop(page);
        entry.Cut = null;
        entry.Fix = null;
        entry.Tracks = null;
        // Trial files, models and scans of this one-shot edit go away.
        var keys = entry.Keys.ToList();
        var svc = Svc;
        if (keys.Count > 0)
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                foreach (var key in keys)
                {
                    try
                    {
                        svc.Sessions.Delete(key);
                    }
                    catch (Exception e)
                    {
                        Log.Warning("Edit", $"删除编辑会话失败：{e.Message}");
                    }
                }
            });
    }

    // ---- pages ----

    private void Go(PageKind kind)
    {
        _kind = kind;
        _ = ShowAsync();
    }

    /// <summary>Shows the current function for the selected file. A page nothing was done on is thrown away when it is left.</summary>
    private async Task ShowAsync()
    {
        var turn = ++_turn;
        var entry = Selected;
        if (entry == null && !(_kind == PageKind.Merge && _merge.Running))
            _kind = PageKind.Home;
        Leave();
        Title = entry == null ? "编辑器" : $"编辑器 · {entry.Name}";
        _home.IsVisible = _kind == PageKind.Home;
        _header.IsVisible = _kind != PageKind.Home;
        _message.IsVisible = false;
        _merge.IsVisible = _kind == PageKind.Merge;
        _headerText.Text = _kind == PageKind.Merge ? "合并" : entry?.Name;
        _cutChoice.IsEnabled = _fixChoice.IsEnabled = _tracksChoice.IsEnabled = _mergeChoice.IsEnabled = entry != null;
        _openButton.IsVisible = entry == null;
        _choiceStatus.Text = entry?.Name ?? "打开或拖入视频文件";
        if (entry == null || _kind is PageKind.Home or PageKind.Merge)
            return;

        if (_kind == PageKind.Tracks)
        {
            Show(entry, entry.Tracks ??= NewTracks(entry));
            return;
        }
        if (entry.Tracks is { Running: true })
        {
            // Shown again by the Saved event.
            ShowMessage("正在保存音视轨");
            return;
        }
        if (_kind == PageKind.Cut && entry.Cut != null)
        {
            Show(entry, entry.Cut);
            return;
        }
        if (_kind == PageKind.Fix && entry.Fix != null)
        {
            Show(entry, entry.Fix);
            return;
        }
        ShowMessage("正在读取");
        try
        {
            var key = EditorPaths.SessionKey(entry.Path);
            var geometry = await Svc.InfoAsync(entry.Path, _lifetime.Token);
            if (_closed || turn != _turn)
                return;
            entry.Keys.Add(key);
            _message.IsVisible = false;
            if (_kind == PageKind.Cut)
                Show(entry, entry.Cut = new CutPage(entry.Path, key, geometry));
            else
                Show(entry, entry.Fix = new FixPage(entry.Path, key, geometry));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"打开 {entry.Name} 失败：{e.Message}");
            if (!_closed && turn == _turn)
                ShowMessage($"打开失败：{e.Message}");
        }
    }

    private void ShowMessage(string text)
    {
        _message.Text = text;
        _message.IsVisible = true;
    }

    private void Show(FileEntry entry, IEditPage page)
    {
        var control = (Control)page;
        if (!_pages.Children.Contains(control))
            _pages.Children.Add(control);
        control.IsVisible = true;
        _current = (entry, page);
    }

    private void Leave()
    {
        if (_current is not { } current)
            return;
        _current = null;
        var (entry, page) = current;
        page.Leave();
        if (page.HasWork)
        {
            ((Control)page).IsVisible = false;
            return;
        }
        Drop(page);
        if (entry.Cut == page)
            entry.Cut = null;
        else if (entry.Fix == page)
            entry.Fix = null;
        else if (entry.Tracks == page)
            entry.Tracks = null;
    }

    private TracksPage NewTracks(FileEntry entry)
    {
        var page = new TracksPage(entry.Path)
        {
            Blocked = () => entry.Cut is { Running: true } || entry.Fix is { Running: true } ? "这个文件正在处理，完成后再保存" : null,
        };
        page.Replacing += () =>
        {
            entry.Cut?.Suspend();
            entry.Fix?.Suspend();
        };
        page.Saved += replaced =>
        {
            if (entry.Cut is { } cut)
            {
                if (replaced)
                {
                    // Where audio and video can be cut together depends on the audio tracks: marked ranges move to a new page.
                    var removed = cut.Removed;
                    Drop(cut);
                    entry.Cut = null;
                    if (removed.Count > 0)
                        _ = RenewCutAsync(entry, removed);
                }
                else
                    cut.Resume();
            }
            entry.Fix?.Resume();
            if (Selected == entry && _kind is PageKind.Cut or PageKind.Fix)
                _ = ShowAsync();
        };
        return page;
    }

    private async Task RenewCutAsync(FileEntry entry, IReadOnlyList<(double Start, double End)> removed)
    {
        try
        {
            var key = EditorPaths.SessionKey(entry.Path);
            var geometry = await Svc.InfoAsync(entry.Path, _lifetime.Token);
            if (_closed || !_entries.Contains(entry) || entry.Cut != null)
                return;
            entry.Keys.Add(key);
            var page = new CutPage(entry.Path, key, geometry, removed) { IsVisible = false };
            entry.Cut = page;
            _pages.Children.Add(page);
        }
        catch (Exception e)
        {
            Log.Warning("Edit", $"重新打开 {entry.Name} 失败：{e.Message}");
        }
    }

    private async Task ShowSettingsAsync()
    {
        await new EditorSettingsWindow().ShowDialog(this);
        if (_closed)
            return;
        foreach (var entry in _entries)
            entry.Fix?.SettingsChanged();
    }

    // ---- closing ----

    /// <summary>A running 音视轨 save or merge is stopped first, so that its unfinished file next to the original is gone before the process is.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        var saving = _entries.Select(x => x.Tracks).OfType<TracksPage>().Where(t => t.Running).ToList();
        if (saving.Count == 0 && !_merge.Running)
            return;
        e.Cancel = true;
        foreach (var page in saving)
            page.Shutdown();
        _merge.Shutdown();
        await Task.WhenAll(saving.Select(p => p.Saving).Append(_merge.Saving));
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        _lifetime.Cancel();
        _merge.Shutdown();
        foreach (var entry in _entries)
            Close(entry);
    }
}
