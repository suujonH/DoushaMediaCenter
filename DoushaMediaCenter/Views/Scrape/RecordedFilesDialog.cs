using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>Chooses among the recorded files no library has yet. Returns their SHA-256.</summary>
internal sealed class RecordedFilesDialog : ChromeWindow
{
    private sealed record Choice(string Sha256, string Name)
    {
        public override string ToString() => Name;
    }

    public RecordedFilesDialog(LibraryService service, IReadOnlySet<string> taken)
    {
        Title = "已有文件";
        Width = 640;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var filed = service.Store.FiledFiles();
        var unsorted = service.Store.ListItems(LibraryStore.UnsortedId).ToDictionary(i => i.Id, i => i.Name);
        var choices = App.Current.Transcode.Store.List().Select(j => new Choice(j.Sha256, j.FileName))
            .Concat(service.Store.ListFiles().Where(f => f.Role == LibraryStore.SourceRole && unsorted.ContainsKey(f.ItemId)).Select(f => new Choice(f.Sha256, unsorted[f.ItemId])))
            .DistinctBy(c => c.Sha256).Where(c => !filed.Contains(c.Sha256) && !taken.Contains(c.Sha256)).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var list = new ListBox { ItemsSource = choices, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle };
        var ok = Ui.Button("添加", Accept, accent: true);
        ok.IsEnabled = false;
        list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedItems?.Count > 0;
        var empty = Ui.Gray("没有未入库的文件");
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        Content = new DockPanel
        {
            Margin = new Thickness(12),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0),
                    Children = { Ui.Button("取消", () => Close(null)), ok },
                }.Bottom(),
                choices.Count > 0 ? list : empty,
            },
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(null);
            else if (e.Key == Key.Enter && ok.IsEnabled)
                Accept();
        };

        void Accept() => Close(list.SelectedItems!.OfType<Choice>().Select(c => c.Sha256).ToList());
    }
}
