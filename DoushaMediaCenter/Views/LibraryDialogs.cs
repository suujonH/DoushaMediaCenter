using DoushaMediaCenter.Storages;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Views;

/// <summary>Asks for a name and, for libraries, a category. Returns true on OK.</summary>
public sealed class NamePromptDialog : ChromeWindow
{
    private readonly TextBox _name;
    private readonly ComboBox? _category;

    public NamePromptDialog(string title, string name, LibraryCategory? category = null)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _name = new TextBox { Text = name, Width = 260 };
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 20) };
        panel.Children.Add(new SettingItem { Header = "名称", Content = _name });
        if (category is { } c)
        {
            _category = new ComboBox { ItemsSource = CategoryChoice.All, SelectedItem = CategoryChoice.All.First(x => x.Value == c), Width = 260 };
            panel.Children.Add(new SettingItem { Header = "类别", Content = _category });
        }
        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        ok.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_name.Text))
                Close(true);
        };
        cancel.Click += (_, _) => Close(false);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok },
        });
        Content = panel;
        Opened += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    public string NameText => _name.Text?.Trim() ?? "";

    public LibraryCategory Category => (_category?.SelectedItem as CategoryChoice)?.Value ?? LibraryCategory.Video;
}

/// <summary>属性 of a media library: name, category, cover and where its files are uploaded, and deleting it. Returns what the user chose.</summary>
public sealed class LibraryPropertiesDialog : ChromeWindow
{
    public enum Outcome
    {
        Canceled,
        Saved,
        Delete,
    }

    private readonly LibraryRecord _library;
    private readonly TextBox _name;
    private readonly ComboBox _category;
    private readonly ComboBox _streaming, _image, _audio, _subtitle;
    private readonly ComboBox _nameField, _archiveField;
    private readonly Image _cover = new() { MaxWidth = 160, MaxHeight = 90 };
    private readonly Button _removeCover = new() { Content = "移除", Padding = new Thickness(12, 5), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _error = new() { Foreground = Brush.Parse("#E5484D"), FontSize = 12, IsVisible = false };

    /// <param name="defaults">Shown for the kinds of file the library sets no location for.</param>
    /// <param name="cover">File of the cover it has now.</param>
    /// <param name="fields">To show media by and to name archived files after.</param>
    public LibraryPropertiesDialog(LibraryRecord library, bool hasItems, IReadOnlyList<StorageRecord> storages, LibraryLocations defaults, string? cover,
        IReadOnlyList<Scraping.MetaField> fields)
    {
        _library = library;
        Title = "属性";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _name = new TextBox { Text = library.Name, Width = 260 };
        _category = new ComboBox
        {
            ItemsSource = CategoryChoice.All, SelectedItem = CategoryChoice.All.First(x => x.Value == library.Category), Width = 260,
        };
        ComboBox FieldBox(string key) => new()
        {
            ItemsSource = fields, SelectedItem = fields.FirstOrDefault(f => f.Key == key), Width = 260,
            DisplayMemberBinding = new Avalonia.Data.ReflectionBinding(nameof(Scraping.MetaField.Name)),
        };
        _nameField = FieldBox(library.NameField);
        _archiveField = FieldBox(library.ArchiveField);
        _streaming = StorageChoice.Box(storages, library.StreamingStorageId, defaults.Streaming);
        _image = StorageChoice.Box(storages, library.ImageStorageId, defaults.Image);
        _audio = StorageChoice.Box(storages, library.AudioStorageId, defaults.Audio);
        _subtitle = StorageChoice.Box(storages, library.SubtitleStorageId, defaults.Subtitle);

        var choose = new Button { Content = "选择…", Padding = new Thickness(12, 5), VerticalAlignment = VerticalAlignment.Center };
        choose.Click += async (_, _) => await ChooseCoverAsync();
        _removeCover.Click += (_, _) =>
        {
            CoverChanged = true;
            ShowCover(null);
        };
        ShowCover(cover);

        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        var delete = new Button
        {
            Content = "删除", Padding = new Thickness(16, 5), IsEnabled = !hasItems,
            Resources = new ResourceDictionary
            {
                ["ButtonBackground"] = Brush.Parse("#E5484D"), ["ButtonBackgroundPointerOver"] = Brush.Parse("#EC5D5E"),
                ["ButtonBackgroundPressed"] = Brush.Parse("#CE3B3F"), ["ButtonForeground"] = Brushes.White,
                ["ButtonForegroundPointerOver"] = Brushes.White, ["ButtonForegroundPressed"] = Brushes.White,
            },
        };
        ok.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_name.Text))
                Close(Outcome.Saved);
        };
        cancel.Click += (_, _) => Close(Outcome.Canceled);
        delete.Click += (_, _) => Close(Outcome.Delete);
        var buttons = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(delete, Avalonia.Controls.Dock.Left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, ok } };
        DockPanel.SetDock(right, Avalonia.Controls.Dock.Right);
        buttons.Children.Add(delete);
        buttons.Children.Add(right);
        var rows = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new SettingItem { Header = "名称", Content = _name },
                new SettingItem { Header = "类别", Content = _category },
                new SettingItem
                {
                    Header = "封面", Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _cover, choose, _removeCover } },
                },
                _error,
                new SettingItem { Header = "显示名称", Content = _nameField },
                new SettingItem { Header = "归档文件名", Content = _archiveField },
                new TextBlock { Text = "存储位置", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) },
                new SettingItem { Header = StorageChoice.Streaming, Content = _streaming },
                new SettingItem { Header = StorageChoice.Image, Content = _image },
                new SettingItem { Header = StorageChoice.Audio, Content = _audio },
                new SettingItem { Header = StorageChoice.Subtitle, Content = _subtitle },
                buttons,
            },
        };
        buttons.Margin = new Thickness(0, 8, 0, 0);
        Content = rows;
        Opened += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    public string NameText => _name.Text?.Trim() ?? "";

    public LibraryCategory Category => (_category.SelectedItem as CategoryChoice)?.Value ?? LibraryCategory.Video;

    /// <summary>The locations as chosen; a kind left as it was keeps following the default.</summary>
    public LibraryLocations Locations => new(StorageChoice.Of(_streaming, _library.StreamingStorageId), StorageChoice.Of(_image, _library.ImageStorageId),
        StorageChoice.Of(_audio, _library.AudioStorageId), StorageChoice.Of(_subtitle, _library.SubtitleStorageId));

    public string NameField => (_nameField.SelectedItem as Scraping.MetaField)?.Key ?? _library.NameField;

    public string ArchiveField => (_archiveField.SelectedItem as Scraping.MetaField)?.Key ?? _library.ArchiveField;

    public bool CoverChanged { get; private set; }

    /// <summary>File of the new cover; null = removed.</summary>
    public string? Cover { get; private set; }

    private async Task ChooseCoverAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择封面", FileTypeFilter = [FilePickerFileTypes.ImageAll, FilePickerFileTypes.All],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await SetCoverAsync(path);
    }

    internal async Task SetCoverAsync(string path)
    {
        try
        {
            if (MediaLibrary.ImageImporter.Probe(await File.ReadAllBytesAsync(path)) == null)
                throw new InvalidDataException("不是可识别的图片");
            _error.IsVisible = false;
            CoverChanged = true;
            ShowCover(path);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _error.Text = e.Message;
            _error.IsVisible = true;
        }
    }

    private async void ShowCover(string? path)
    {
        Cover = path;
        _cover.Source = null;
        _cover.IsVisible = _removeCover.IsVisible = path != null;
        var picture = await Thumbnails.FromFileAsync(path, 320);
        if (Cover == path)
            _cover.Source = picture;
    }
}

/// <summary>A storage offered as the location of one kind of file; only those that can be used are.</summary>
public sealed record StorageChoice(string Id, string Name)
{
    public const string Streaming = "流媒体资源", Image = "图片", Audio = "音频", Subtitle = "字幕与歌词";

    /// <param name="own">The storage that is set; with none (or a deleted one) <paramref name="fallback"/> is shown as chosen.</param>
    public static ComboBox Box(IReadOnlyList<StorageRecord> storages, string? own, string? fallback = null)
    {
        var set = storages.FirstOrDefault(s => s.Id == own) ?? storages.FirstOrDefault(s => s.Id == fallback);
        var choices = storages.Where(s => s.CanStream).Select(s => new StorageChoice(s.Id, s.Name)).ToList();
        var chosen = choices.FirstOrDefault(c => c.Id == set?.Id);
        return new ComboBox
        {
            ItemsSource = choices, SelectedItem = chosen, Tag = chosen, Width = 260,
            PlaceholderText = set == null ? "未设置" : set.Name + "（未开启外部访问）",
        };
    }

    /// <summary>The storage chosen in the box; <paramref name="own"/> when the choice was not changed.</summary>
    public static string? Of(ComboBox box, string? own) => Equals(box.SelectedItem, box.Tag) ? own : (box.SelectedItem as StorageChoice)?.Id;

    public override string ToString() => Name;
}

public sealed record CategoryChoice(LibraryCategory Value, string Name)
{
    public static IReadOnlyList<CategoryChoice> All { get; } =
    [
        new(LibraryCategory.Video, "视频"),
        new(LibraryCategory.Music, "音乐"),
        new(LibraryCategory.Photo, "图片"),
        new(LibraryCategory.Mixed, "混合"),
    ];

    public override string ToString() => Name;
}

/// <summary>Yes/no question.</summary>
public sealed class ConfirmDialog : ChromeWindow
{
    public ConfirmDialog(string title, string message, string confirm = "删除")
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var ok = new Button { Content = confirm, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Padding = new Thickness(16, 5) };
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        Content = new StackPanel
        {
            Spacing = 16,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 380 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
    }
}

public static class ItemKindNames
{
    public static string Of(ItemKind kind) => kind switch
    {
        ItemKind.Collection => "媒体",
        ItemKind.Session => "分组",
        ItemKind.Video => "视频",
        ItemKind.Image => "图片",
        ItemKind.Audio => "音频",
        _ => kind.ToString(),
    };

    public static string Of(ImageType type) => type switch
    {
        ImageType.Primary => "封面",
        ImageType.Backdrop => "背景",
        ImageType.Thumb => "缩略图",
        ImageType.Logo => "标志",
        ImageType.Banner => "横幅",
        _ => type.ToString(),
    };
}
