using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views;

/// <summary>归档目录 of a media: pick, create or type a folder of the archive. True = saved as <see cref="Folder"/>.</summary>
public sealed class ArchiveFolderDialog : ChromeWindow
{
    /// <summary>Archive directory; null for object storage, which has no folders to show.</summary>
    private readonly string? _root;
    private readonly TextBox _path;
    private readonly TextBlock _error;
    private readonly TreeView? _tree;

    /// <param name="standard">The folder it has when none is chosen.</param>
    public ArchiveFolderDialog(ItemRecord media, string standard, string? root)
    {
        _root = root;
        Title = "归档目录 · " + media.Name;
        Width = 560;
        Height = root == null ? 220 : 520;
        MinWidth = 400;
        CanMinimize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var current = media.ArchiveFolder ?? standard;
        _path = new TextBox { Text = root == null ? current : Path.Combine(root, current.Replace('/', Path.DirectorySeparatorChar)) };
        _error = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#E5484D")), FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _path.TextChanged += (_, _) => _error.IsVisible = false;

        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        var reset = new Button { Content = "恢复默认", Padding = new Thickness(16, 5), IsEnabled = media.ArchiveFolder != null };
        ok.Click += (_, _) =>
        {
            if (ArchiveFolder.Parse(_root, _path.Text, out var error) is { } folder)
            {
                // The default folder stays the default, so it follows a new name.
                Folder = folder == standard ? null : folder;
                Close(true);
            }
            else
                ShowError(error!);
        };
        cancel.Click += (_, _) => Close(false);
        reset.Click += (_, _) => Close(true);

        var top = new StackPanel { Spacing = 6, Children = { _path, _error } };
        var buttons = new DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            Children =
            {
                reset,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        DockPanel.SetDock(reset, Avalonia.Controls.Dock.Left);
        var tip = new TextBlock
        {
            Text = "归档文件会移到这个目录，季文件夹和文件名自动生成", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var body = new DockPanel { Margin = new Thickness(20, 12, 20, 16) };
        DockPanel.SetDock(top, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        DockPanel.SetDock(tip, Avalonia.Controls.Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(buttons);
        body.Children.Add(tip);
        if (root != null)
        {
            _tree = BuildTree();
            body.Children.Add(new Border
            {
                Margin = new Thickness(0, 8, 0, 0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                BorderBrush = new SolidColorBrush(Color.Parse("#40808080")), Child = _tree,
            });
            var start = new FolderNode(root, root) { IsExpanded = true };
            _tree.ItemsSource = new[] { start };
            Opened += async (_, _) => await RevealAsync(start, current.Split('/'));
        }
        else
            body.Children.Add(new Panel());
        Content = body;
    }

    /// <summary>The chosen folder; null = the default one.</summary>
    public string? Folder { get; private set; }

    private void ShowError(string text)
    {
        _error.Text = text;
        _error.IsVisible = true;
    }

    private TreeView BuildTree()
    {
        var tree = new TreeView { Background = Brushes.Transparent, SelectionMode = SelectionMode.Single };
        tree.ItemTemplate = new FuncTreeDataTemplate<FolderNode>((node, _) => new TextBlock { Text = node.Name }, node => node.Children);
        tree.Styles.Add(new Style(x => x.OfType<TreeViewItem>())
        {
            Setters = { new Setter(TreeViewItem.IsExpandedProperty, new ReflectionBinding(nameof(FolderNode.IsExpanded)) { Mode = BindingMode.TwoWay }) },
        });
        tree.SelectionChanged += (_, _) =>
        {
            if (tree.SelectedItem is FolderNode { FullPath: not "" } node)
                _path.Text = node.FullPath;
        };
        var create = new MenuItem { Header = "新建文件夹…" };
        create.Click += async (_, _) => await CreateFolderAsync();
        tree.ContextMenu = new ContextMenu { Items = { create } };
        return tree;
    }

    private async Task CreateFolderAsync()
    {
        var parent = _tree!.SelectedItem as FolderNode is { FullPath: not "" } selected ? selected : ((FolderNode[])_tree.ItemsSource!)[0];
        var dialog = new NamePromptDialog("新建文件夹", "新建文件夹");
        if (!await dialog.ShowDialog<bool>(this))
            return;
        var name = dialog.NameText;
        if (!ArchiveFolder.IsName(name) || name.StartsWith('.'))
        {
            ShowError("文件夹名称无效");
            return;
        }
        var path = Path.Combine(parent.FullPath, name);
        try
        {
            await Task.Run(() => Directory.CreateDirectory(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError("新建失败：" + e.Message);
            return;
        }
        await parent.LoadAsync(again: true);
        parent.IsExpanded = true;
        _tree.SelectedItem = parent.Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Opens the tree down to the current folder, as far as it exists.</summary>
    private async Task RevealAsync(FolderNode node, string[] parts)
    {
        await node.LoadAsync();
        if (node.Error is { } error)
        {
            ShowError("无法打开归档目录：" + error);
            return;
        }
        FolderNode? found = null;
        foreach (var part in parts)
        {
            if (node.Children.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase)) is not { } child)
                break;
            node.IsExpanded = true;
            found = node = child;
            await node.LoadAsync();
        }
        // Not over something typed meanwhile; a missing folder stays in the box.
        if (found != null && _tree!.SelectedItem == null && found.FullPath.Equals(_path.Text, StringComparison.OrdinalIgnoreCase))
            _tree.SelectedItem = found;
    }

    /// <summary>A folder; its subfolders are read when it is opened, off the UI thread (the archive may be a NAS).</summary>
    private sealed class FolderNode(string name, string fullPath) : INotifyPropertyChanged
    {
        private bool _expanded;
        private Task? _loading;

        public string Name { get; } = name;

        /// <summary>Empty for the placeholder that makes an unread folder expandable.</summary>
        public string FullPath { get; } = fullPath;

        public string? Error { get; private set; }

        public ObservableCollection<FolderNode> Children { get; } = fullPath.Length == 0 ? [] : [new FolderNode("…", "")];

        public bool IsExpanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value)
                    return;
                _expanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                if (value)
                    _ = LoadAsync();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public Task LoadAsync(bool again = false) => again || _loading == null ? _loading = ReadAsync() : _loading;

        private async Task ReadAsync()
        {
            if (FullPath.Length == 0)
                return;
            var names = new List<string>();
            try
            {
                names = await Task.Run(() => new DirectoryInfo(FullPath).EnumerateDirectories()
                    .Where(d => !d.Name.StartsWith('.') && (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    .Select(d => d.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList());
                Error = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Error = e.Message;
            }
            // Folders that were shown stay the same objects: the selection and what is open survive.
            var known = Children.Where(c => c.FullPath.Length > 0).ToDictionary(c => c.Name);
            Children.Clear();
            foreach (var n in names)
                Children.Add(known.GetValueOrDefault(n) ?? new FolderNode(n, Path.Combine(FullPath, n)));
        }
    }
}
