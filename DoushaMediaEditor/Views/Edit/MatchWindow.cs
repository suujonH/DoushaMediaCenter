using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Edit;

namespace DoushaMediaCenter.Views;

public sealed record MatchItem(SelectionSlot Slot, DetectedRange Range);

/// <summary>
/// 匹配选区: ranges the scans found that are not used yet, for every selection. Clicking a row shows it in the edit window;
/// 添加 / 全部添加 move them to 范围. Not modal, so the picture can be looked at while choosing.
/// </summary>
public sealed class MatchWindow : ChromeWindow
{
    private readonly Func<IEnumerable<SelectionSlot>> _slots;
    private readonly ListBox _list;
    private readonly TextBlock _empty;
    private readonly Button _addAll = new() { Content = "全部添加", Classes = { "accent" }, Padding = new Thickness(16, 5) };

    public event Action<MatchItem>? SeekRequested;
    public event Action<IReadOnlyList<MatchItem>>? AddRequested;

    public MatchWindow(Func<IEnumerable<SelectionSlot>> slots)
    {
        _slots = slots;
        Title = "匹配选区";
        Width = 360;
        Height = 520;
        MinWidth = 300;
        MinHeight = 300;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list = new ListBox { ItemTemplate = new FuncDataTemplate<MatchItem>((item, _) => item == null ? null : Row(item)) };
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>()) { Setters = { new Setter(PaddingProperty, new Thickness(0)) } });
        _empty = new TextBlock
        {
            Text = "没有待添加的匹配", Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        var close = new Button { Content = "关闭", IsCancel = true, Padding = new Thickness(16, 5) };
        close.Click += (_, _) => Close();
        _addAll.Click += (_, _) => AddRequested?.Invoke(Items());
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0), Children = { _addAll, close },
        };
        var root = new DockPanel { Margin = new Thickness(16, 8, 16, 16) };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(new Panel { Children = { _list, _empty } });
        Content = root;
        Refresh();
    }

    private List<MatchItem> Items() =>
        _slots().Where(s => s.Definition != null).SelectMany(s => s.Matches.Select(r => new MatchItem(s, r))).ToList();

    /// <summary>Rebuilds the list from the selections (the chosen row stays if it is still there).</summary>
    public void Refresh()
    {
        var keep = _list.SelectedItem as MatchItem;
        var items = Items();
        _list.ItemsSource = items;
        _list.SelectedItem = keep == null ? null
            : items.FirstOrDefault(i => i.Slot == keep.Slot && Math.Abs(i.Range.Start - keep.Range.Start) < 1e-6);
        _empty.IsVisible = items.Count == 0;
        _addAll.IsEnabled = items.Count > 0;
    }

    private Control Row(MatchItem item)
    {
        var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(item.Slot.Color), VerticalAlignment = VerticalAlignment.Center };
        var r = item.Range;
        var text = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"{Time(r.Start)} – {Time(r.End)}" },
                new TextBlock { Text = item.Slot.Name, FontSize = 11, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var add = new Button { Content = "添加", Padding = new Thickness(10, 2), VerticalAlignment = VerticalAlignment.Center };
        add.Click += (_, _) => AddRequested?.Invoke([item]);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10, Background = Brushes.Transparent,
            Margin = new Thickness(10, 6), Children = { dot, text, add },
        };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(add, 2);
        // The button handles its own press, so this fires for the rest of the row (re-clicking seeks again).
        grid.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed)
                return;
            _list.SelectedItem = item;
            SeekRequested?.Invoke(item);
        };
        return grid;
    }

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }
}
