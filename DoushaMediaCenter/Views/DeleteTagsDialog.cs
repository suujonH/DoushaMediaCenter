using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 删除属性和个人信息: lists the tags that will go, and on 删除 shows the rewrite's progress until it is done.
/// Closes with true once the file was saved.
/// </summary>
public sealed class DeleteTagsDialog : ChromeWindow
{
    private readonly Func<IProgress<(double Done, string Text)>, Task> _work;
    private bool _running;

    private DeleteTagsDialog(string fileName, IReadOnlyList<(string Name, string Value)> tags,
        Func<IProgress<(double Done, string Text)>, Task> work)
    {
        _work = work;
        Title = "删除属性和个人信息";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var list = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, RowSpacing = 6 };
        foreach (var (name, value) in tags)
        {
            list.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = name, Opacity = 0.7 };
            var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
            Grid.SetRow(label, list.RowDefinitions.Count - 1);
            Grid.SetRow(text, list.RowDefinitions.Count - 1);
            Grid.SetColumn(text, 1);
            list.Children.Add(label);
            list.Children.Add(text);
        }

        var delete = new Button { Content = "删除", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        delete.Click += (_, _) => _ = RunAsync();
        cancel.Click += (_, _) => Close(false);
        Content = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(24, 16, 24, 20), MinWidth = 380, MaxWidth = 520,
            Children =
            {
                new TextBlock
                {
                    Text = $"将从 {fileName} 中删除以下数据，并保存到归档目录和本地文件：", FontSize = 15, TextWrapping = TextWrapping.Wrap,
                },
                new ScrollViewer { Content = list, MaxHeight = 360 },
                Buttons(delete, cancel),
            },
        };
        Opened += (_, _) => cancel.Focus();
        // The file is being rewritten: the window stays until that is over.
        Closing += (_, e) => e.Cancel |= _running;
    }

    private static StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.AddRange(buttons);
        return panel;
    }

    private async Task RunAsync()
    {
        var status = new TextBlock { Text = "正在准备", FontSize = 15 };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, MinWidth = 380 };
        var percent = new TextBlock { Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Right };
        Content = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(24, 20, 24, 24), Width = 420,
            Children = { status, bar, percent },
        };
        _running = true;
        try
        {
            await _work(new Progress<(double Done, string Text)>(p =>
            {
                status.Text = p.Text;
                bar.Value = p.Done;
                percent.Text = $"{p.Done:P0}";
            }));
            _running = false;
            Close(true);
        }
        catch (Exception e)
        {
            _running = false;
            var close = new Button { Content = "关闭", IsDefault = true, IsCancel = true, Padding = new Thickness(16, 5) };
            close.Click += (_, _) => Close(false);
            Content = new StackPanel
            {
                Spacing = 16, Margin = new Thickness(24, 16, 24, 20), Width = 420,
                Children =
                {
                    new TextBlock { Text = "删除失败", FontSize = 15 },
                    new TextBlock { Text = e.Message, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                    Buttons(close),
                },
            };
            close.Focus();
        }
    }

    public static Task<bool> ShowAsync(Window owner, string fileName, IReadOnlyList<(string Name, string Value)> tags,
        Func<IProgress<(double Done, string Text)>, Task> work) =>
        new DeleteTagsDialog(fileName, tags, work).ShowDialog<bool>(owner);
}
