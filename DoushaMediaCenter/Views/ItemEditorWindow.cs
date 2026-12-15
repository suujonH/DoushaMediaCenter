using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Edits one item: metadata, images (replace, upload, remove), its source file, and the order of its children,
/// including pictures and music inside a Session.
/// </summary>
public sealed class ItemEditorWindow : ChromeWindow
{
    private static readonly IReadOnlyList<ImageType> ImageTypes = Enum.GetValues<ImageType>();

    private readonly LibraryService _service;
    private readonly string _itemId;
    private readonly MetadataEditor _editor = new();
    private readonly WrapPanel _images = new() { ItemSpacing = 10, LineSpacing = 10 };
    private readonly ComboBox _newImageType = new() { ItemsSource = ImageTypes.Select(ItemKindNames.Of).ToList(), SelectedIndex = 0, MinWidth = 100 };
    private readonly ListBox _children = new() { MinHeight = 120, MaxHeight = 320 };
    private readonly TextBlock _source = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
    private readonly ComboBox _replaceSource = new() { MinWidth = 320, PlaceholderText = "更换为转码列表中的文件…" };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 };
    private ItemRecord _item;

    public ItemEditorWindow(LibraryService service, string itemId)
    {
        _service = service;
        _itemId = itemId;
        _item = service.Store.GetItem(itemId) ?? throw new InvalidOperationException("项目不存在");
        Title = $"属性 · {_item.Name}";
        Width = 820;
        Height = 760;
        MinWidth = 600;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(16, 10) };
        panel.Children.Add(Header($"{ItemKindNames.Of(_item.Kind)}信息"));
        panel.Children.Add(_editor);
        _editor.Load(LibraryService.ToMetadata(_item));
        _editor.SortName = _item.SortName;

        panel.Children.Add(Header("图片"));
        var upload = new Button { Content = "上传图片…", Padding = new Thickness(10, 3) };
        upload.Click += async (_, _) => await UploadAsync(ImageTypes[Math.Max(0, _newImageType.SelectedIndex)], null);
        var fromVideo = new Button { Content = "使用视频内图片…", Padding = new Thickness(10, 3) };
        fromVideo.Click += (_, _) => ShowVideoPictures(fromVideo);
        fromVideo.IsVisible = !_item.IsContainer && _service.VideoPictures(_itemId).Count > 0;
        panel.Children.Add(Line(new TextBlock { Text = "类型", VerticalAlignment = VerticalAlignment.Center }, _newImageType, upload, fromVideo));
        panel.Children.Add(_images);

        if (!_item.IsContainer)
        {
            panel.Children.Add(Header("文件"));
            panel.Children.Add(_source);
            _replaceSource.SelectionChanged += (_, _) => ReplaceSource();
            panel.Children.Add(_replaceSource);
        }
        else
        {
            panel.Children.Add(Header("子项目（视频、图片、音乐的顺序）"));
            _children.ItemTemplate = new FuncDataTemplate<ItemRecord>((child, _) => child == null ? null : new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new TextBlock { Text = ItemKindNames.Of(child.Kind), Opacity = 0.6, FontSize = 12, Width = 36, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = child.Name },
                },
            });
            var up = Small("上移", () => Shift(-1));
            var down = Small("下移", () => Shift(1));
            var byName = Small("按名称排序", SortByName);
            var addFiles = Small("添加图片/音乐/视频…", () => _ = AddChildFilesAsync());
            var remove = Small("移除", () => _ = RemoveChildAsync());
            var edit = Small("编辑…", () =>
            {
                if (_children.SelectedItem is ItemRecord child)
                    Open(_service, child.Id, this);
            });
            panel.Children.Add(Line(up, down, byName, addFiles, edit, remove));
            panel.Children.Add(_children);
        }

        var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(18, 5), Classes = { "accent" } };
        save.Click += (_, _) => Save(close: true);
        var cancel = new Button { Content = "关闭", IsCancel = true, Padding = new Thickness(16, 5) };
        cancel.Click += (_, _) => Close();
        var bottom = new DockPanel { Margin = new Thickness(12, 8) };
        var buttons = Line(cancel, save);
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        bottom.Children.Add(buttons);
        var delete = new Button { Content = "删除…", Padding = new Thickness(12, 5), Margin = new Thickness(0, 0, 12, 0) };
        delete.Click += async (_, _) => await DeleteAsync();
        DockPanel.SetDock(delete, Avalonia.Controls.Dock.Left);
        bottom.Children.Add(delete);
        bottom.Children.Add(_status);
        var root = new DockPanel();
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(new ScrollViewer { Content = panel });
        Content = root;

        Reload();
    }

    /// <summary>Deletes this item (and what is under it) after asking; files and transcodes stay.</summary>
    private async Task DeleteAsync()
    {
        var what = $"“{_item.Name}”" + (_item.IsContainer ? "及其子项目" : "");
        if (!await new ConfirmDialog("删除", $"删除{what}？文件本身和转码结果不会被删除。").ShowDialog<bool>(this))
            return;
        try
        {
            _service.Store.DeleteItem(_itemId);
            Close();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _status.Text = "删除失败：" + e.Message;
        }
    }

    /// <summary>Shows the editor unless the item was deleted meanwhile.</summary>
    public static void Open(LibraryService service, string itemId, Window owner)
    {
        if (service.Store.GetItem(itemId) != null)
            new ItemEditorWindow(service, itemId).Show(owner);
    }

    private void Reload()
    {
        _item = _service.Store.GetItem(_itemId) ?? _item;
        ShowImages();
        if (_item.IsContainer)
        {
            var selected = (_children.SelectedItem as ItemRecord)?.Id;
            var children = _service.Store.ListChildren(_item.LibraryId, _item.Id);
            _children.ItemsSource = children;
            _children.SelectedItem = children.FirstOrDefault(c => c.Id == selected);
        }
        else
        {
            ShowSource();
        }
    }

    // Metadata

    private void Save(bool close)
    {
        var m = _editor.Read();
        if (string.IsNullOrWhiteSpace(m.Title))
        {
            _status.Text = "名称不能为空";
            return;
        }
        try
        {
            _service.Store.UpdateItem(LibraryService.Apply(_item, m) with { SortName = _editor.SortName });
            if (close)
                Close();
            else
                _status.Text = "已保存";
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            _status.Text = "保存失败：" + e.Message;
        }
    }

    // Images

    private void ShowImages()
    {
        _images.Children.Clear();
        var images = _service.Store.ListImages(_itemId);
        if (images.Count == 0)
            _images.Children.Add(new TextBlock { Text = "没有图片", Opacity = 0.6 });
        foreach (var image in images)
        {
            var picture = new Image { Height = 140, MaxWidth = 260, Stretch = Stretch.Uniform };
            _ = LoadAsync(picture, _service.Images.PathOf(image.Sha256));
            var size = new MediaInfoStore(App.Current.Database).GetImageSize(image.Sha256);
            var label = $"{ItemKindNames.Of(image.Type)}{(image.Ordinal > 0 ? $" {image.Ordinal + 1}" : "")}" + (size is { } s ? $" · {s.Width}×{s.Height}" : "");
            var replace = Small("替换…", () => _ = UploadAsync(image.Type, image.Ordinal));
            var remove = Small("删除", () =>
            {
                _service.Store.RemoveImage(_itemId, image.Type, image.Ordinal);
                Reload();
            });
            _images.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children = { picture, new TextBlock { Text = label, FontSize = 12 }, Line(replace, remove) },
            });
        }
    }

    private static async Task LoadAsync(Image target, string? path) => target.Source = await Thumbnails.FromFileAsync(path, 320);

    /// <summary>Picks a picture file; replaces the image at <paramref name="ordinal"/> or adds one of the type.</summary>
    private async Task UploadAsync(ImageType type, int? ordinal)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"选择{ItemKindNames.Of(type)}图片",
            AllowMultiple = ordinal == null,
            FileTypeFilter = [FilePickerFileTypes.ImageAll, FilePickerFileTypes.All],
        });
        foreach (var path in files.Select(f => f.TryGetLocalPath()).OfType<string>())
        {
            try
            {
                var sha = await _service.Images.ImportFileAsync(path);
                if (ordinal is { } at)
                    _service.Store.SetImage(_itemId, type, at, sha);
                else
                    _service.Store.AddImage(_itemId, type, sha);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _status.Text = $"{Path.GetFileName(path)}：{e.Message}";
            }
        }
        Reload();
    }

    /// <summary>Lists the video's embedded pictures; picking one references it as an image of the chosen type.</summary>
    private void ShowVideoPictures(Control anchor)
    {
        var type = ImageTypes[Math.Max(0, _newImageType.SelectedIndex)];
        var pictures = _service.VideoPictures(_itemId);
        var list = new WrapPanel { MaxWidth = 560 };
        var flyout = new Flyout { Content = list, Placement = PlacementMode.BottomEdgeAlignedLeft };
        var media = new MediaInfoStore(App.Current.Database);
        for (var i = 0; i < pictures.Count; i++)
        {
            var sha = pictures[i];
            var picture = new Image { Height = 120, MaxWidth = 200, Stretch = Stretch.Uniform };
            _ = LoadAsync(picture, _service.Images.PathOf(sha));
            var size = media.GetImageSize(sha) is { } s ? $" · {s.Width}×{s.Height}" : "";
            var button = new Button
            {
                Margin = new Thickness(4),
                Content = new StackPanel { Spacing = 4, Children = { picture, new TextBlock { Text = (i == 0 ? "封面" : $"图片 {i + 1}") + size, FontSize = 12 } } },
            };
            button.Click += (_, _) =>
            {
                flyout.Hide();
                if (type == ImageType.Primary && _service.Store.ListImages(_itemId).Any(im => im.Type == ImageType.Primary))
                    _service.Store.SetImage(_itemId, type, 0, sha);
                else
                    _service.Store.AddImage(_itemId, type, sha);
                Reload();
            };
            list.Children.Add(button);
        }
        flyout.ShowAt(anchor);
    }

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
        _service.Store.SetFile(_itemId, LibraryStore.SourceRole, choice.Sha256);
        _replaceSource.SelectedItem = null;
        Reload();
    }

    // Children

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
        Reload();
    }

    private void SortByName()
    {
        var list = Children.OrderBy(c => c.SortName ?? c.Name, StringComparer.CurrentCulture).ToList();
        _service.Store.ReorderItems(list.Select(c => c.Id).ToList());
        Reload();
    }

    private async Task AddChildFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择图片、音乐或视频", AllowMultiple = true });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        var added = 0;
        foreach (var path in paths)
        {
            _status.Text = $"正在读取 {Path.GetFileName(path)}…";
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
        _status.Text = $"已添加 {added} 个子项目";
        Reload();
    }

    private async Task RemoveChildAsync()
    {
        if (_children.SelectedItem is not ItemRecord child)
            return;
        if (!await new ConfirmDialog("移除", $"从{ItemKindNames.Of(_item.Kind)}中移除“{child.Name}”？文件本身保留。", "移除").ShowDialog<bool>(this))
            return;
        _service.Store.DeleteItem(child.Id);
        Reload();
    }

    // Helpers

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) };

    private static Button Small(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 3), FontSize = 12 };
        button.Click += (_, _) => click();
        return button;
    }

    private static StackPanel Line(params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.AddRange(children);
        return panel;
    }
}
