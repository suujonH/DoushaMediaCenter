using DoushaMediaCenter.Storages;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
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

/// <summary>属性 of a media library: name and category, and deleting it. Returns what the user chose.</summary>
public sealed class LibraryPropertiesDialog : ChromeWindow
{
    public enum Outcome
    {
        Canceled,
        Saved,
        Delete,
    }

    private readonly TextBox _name;
    private readonly ComboBox _category;
    private readonly ComboBox _streaming;

    public LibraryPropertiesDialog(LibraryRecord library, int itemCount, IReadOnlyList<StorageRecord> storages)
    {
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
        var choices = StreamingChoice.For(library.StreamingStorageId, storages);
        _streaming = new ComboBox { ItemsSource = choices, SelectedItem = choices.First(c => c.IsCurrent), Width = 260 };
        // 未分类 only has a streaming location; it cannot be renamed or deleted.
        var unsorted = library.Id == LibraryStore.UnsortedId;
        _name.IsEnabled = _category.IsEnabled = !unsorted;
        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        var delete = new Button { Content = "删除媒体库…", Padding = new Thickness(12, 5), IsVisible = !unsorted };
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
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new SettingItem { Header = "名称", Content = _name },
                new SettingItem { Header = "类别", Content = _category },
                new SettingItem { Header = "流媒体位置", Content = _streaming },
                new SettingItem { Header = "项目", Content = new TextBlock { Text = itemCount.ToString(), VerticalAlignment = VerticalAlignment.Center } },
                buttons,
            },
        };
        Opened += (_, _) =>
        {
            _name.Focus();
            _name.SelectAll();
        };
    }

    public string NameText => _name.Text?.Trim() ?? "";

    public LibraryCategory Category => (_category.SelectedItem as CategoryChoice)?.Value ?? LibraryCategory.Video;

    public string? StreamingStorageId => (_streaming.SelectedItem as StreamingChoice)?.Id;
}

/// <summary>A streaming location offered for a library: "not set" (which uses the only usable storage) or one storage.</summary>
public sealed record StreamingChoice(string? Id, string Name, bool IsCurrent)
{
    public static IReadOnlyList<StreamingChoice> For(string? current, IReadOnlyList<StorageRecord> storages)
    {
        // A deleted storage counts as not set.
        var set = storages.FirstOrDefault(s => s.Id == current);
        var list = new List<StreamingChoice>
        {
            new(null, StreamingTarget.Automatic(storages) is { } only ? $"自动（{only.Name}）" : "未设置", set == null),
        };
        list.AddRange(storages.Where(s => s.CanStream).Select(s => new StreamingChoice(s.Id, s.Name, s.Id == set?.Id)));
        if (set is { CanStream: false })
            list.Add(new(set.Id, set.Name + "（未开启外部访问）", true));
        return list;
    }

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
