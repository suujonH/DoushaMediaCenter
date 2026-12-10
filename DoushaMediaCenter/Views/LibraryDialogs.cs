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
        ItemKind.Collection => "合集",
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
