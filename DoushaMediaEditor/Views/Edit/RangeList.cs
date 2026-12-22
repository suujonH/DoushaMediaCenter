using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoushaMediaCenter.Edit;

namespace DoushaMediaCenter.Views;

/// <summary>右侧「范围」: ranges of the selected selection; clicking selects and seeks, X deletes at once.</summary>
public sealed class RangeList : UserControl
{
    private readonly ListBox _list;
    private readonly TextBlock _empty;
    private SelectionSlot? _slot;

    /// <summary>The selected row (used by 试看).</summary>
    public DetectedRange? Chosen => _list.SelectedItem as DetectedRange;

    public event Action<DetectedRange>? SeekRequested;
    public event Action<DetectedRange>? DeleteRequested;

    public RangeList()
    {
        _list = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<DetectedRange>((range, _) => range == null ? null : Row(range)),
        };
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(0)) },
        });
        _empty = new TextBlock
        {
            Text = "没有范围", Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        Content = new Panel { Children = { _list, _empty } };
        Show(null);
    }

    /// <summary>Shows the slot's ranges (and follows them as they change); clears the selection.</summary>
    public void Show(SelectionSlot? slot)
    {
        if (_slot != null)
            _slot.PropertyChanged -= OnChanged;
        _slot = slot;
        if (slot != null)
            slot.PropertyChanged += OnChanged;
        Fill(null);
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Live scans and threshold changes replace the ranges; the chosen row stays if it is still there.
        if (e.PropertyName == nameof(SelectionSlot.Ranges))
            Fill(Chosen);
    }

    private void Fill(DetectedRange? keep)
    {
        var ranges = _slot?.Ranges ?? [];
        _list.ItemsSource = ranges.ToList();
        _list.SelectedItem = keep != null && ranges.Contains(keep) ? keep : null;
        _empty.IsVisible = ranges.Count == 0;
    }

    private Control Row(DetectedRange range)
    {
        var title = new TextBlock { Text = $"{Time(range.Start)} – {Time(range.End)}" };
        var detail = new TextBlock { Text = $"{range.X},{range.Y} · {range.W}×{range.H}", FontSize = 11, Opacity = 0.7 };
        var close = new Button
        {
            Content = Icons.Of(Material.Icons.MaterialIconKind.Close, 16), Padding = new Thickness(2), MinHeight = 0, MinWidth = 0,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, _) => DeleteRequested?.Invoke(range);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent, Margin = new Thickness(10, 6),
            Children = { new StackPanel { Children = { title, detail } }, close },
        };
        Grid.SetColumn(close, 1);
        // The X handles its own press, so this only fires for the rest of the row (and re-clicking a chosen row seeks again).
        grid.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed)
                return;
            _list.SelectedItem = range;
            SeekRequested?.Invoke(range);
        };
        return grid;
    }

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }
}
