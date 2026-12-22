using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoushaMediaCenter.Edit;
using SelectionMode = DoushaMediaCenter.Edit.SelectionMode;

namespace DoushaMediaCenter.Views;

/// <summary>左侧「区域」: the boxes drawn for the selected selection; clicking seeks to the box's moment, X deletes it.</summary>
public sealed class BoxList : UserControl
{
    private readonly ListBox _list;
    private readonly TextBlock _empty;
    private SelectionSlot? _slot;

    public event Action<BoxAt>? SeekRequested;
    public event Action<BoxAt>? DeleteRequested;

    public BoxList()
    {
        _list = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<BoxAt>((box, _) => box == null ? null : Row(box)),
        };
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(0)) },
        });
        _empty = new TextBlock
        {
            Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, TextAlignment = TextAlignment.Center,
        };
        ToolTip.SetTip(_list, "画面上：拖动添加，Alt+拖动擦除，右键单击删除");
        Content = new Panel { Children = { _list, _empty } };
        Show(null);
    }

    /// <summary>Shows the slot's boxes and follows them as they change.</summary>
    public void Show(SelectionSlot? slot)
    {
        if (_slot != null)
            _slot.PropertyChanged -= OnChanged;
        _slot = slot;
        if (slot != null)
            slot.PropertyChanged += OnChanged;
        Fill();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SelectionDefinition.Boxes) or nameof(SelectionSlot.Definition) or nameof(SelectionSlot.Mode))
            Fill();
    }

    private void Fill()
    {
        var d = _slot?.Definition;
        var boxes = d?.Boxes.ToList() ?? [];
        _list.ItemsSource = boxes;
        _empty.Text = d == null ? "" : "在画面上拖动添加区域";
        _empty.IsVisible = boxes.Count == 0;
    }

    private Control Row(BoxAt box)
    {
        var title = new TextBlock { Text = Time(box.At) };
        var detail = new TextBlock { Text = $"{box.X},{box.Y} · {box.W}×{box.H}", FontSize = 11, Opacity = 0.7 };
        var close = new Button
        {
            Content = Icons.Of(Material.Icons.MaterialIconKind.Close, 16), Padding = new Thickness(2), MinHeight = 0, MinWidth = 0,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, _) => DeleteRequested?.Invoke(box);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent, Margin = new Thickness(10, 6),
            Children = { new StackPanel { Children = { title, detail } }, close },
        };
        Grid.SetColumn(close, 1);
        grid.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed)
                return;
            _list.SelectedItem = box;
            SeekRequested?.Invoke(box);
        };
        return grid;
    }

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }
}
