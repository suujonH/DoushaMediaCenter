using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views;

public enum SaveChoice { Cancel, Save, Discard }

/// <summary>"Save changes to X?" with 保存 / 不保存 / 取消, like VS Code.</summary>
public sealed class SaveChangesDialog : ChromeWindow
{
    private SaveChangesDialog(string name)
    {
        Title = "未保存的修改";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var discard = new Button { Content = "不保存", Padding = new Thickness(16, 5) };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        save.Click += (_, _) => Close(SaveChoice.Save);
        discard.Click += (_, _) => Close(SaveChoice.Discard);
        cancel.Click += (_, _) => Close(SaveChoice.Cancel);
        Content = new StackPanel
        {
            Spacing = 16, Margin = new Thickness(24, 16, 24, 20), MaxWidth = 460,
            Children =
            {
                new TextBlock { Text = $"是否保存对 {name} 的修改？", FontSize = 15, TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { save, discard, cancel },
                },
            },
        };
        Opened += (_, _) => save.Focus();
    }

    public static Task<SaveChoice> AskAsync(Window owner, string name) =>
        new SaveChangesDialog(name).ShowDialog<SaveChoice>(owner);
}
