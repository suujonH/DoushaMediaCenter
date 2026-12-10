using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// Combo box whose drop-down is a tree, for picking an item from a multi-level hierarchy.
/// Use a <see cref="TreeDataTemplate"/> as <see cref="ItemTemplate"/> to describe children.
/// </summary>
public class TreeComboBox : TemplatedControl
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<TreeComboBox, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<TreeComboBox, IDataTemplate?>(nameof(ItemTemplate));

    public static readonly StyledProperty<object?> SelectedItemProperty =
        AvaloniaProperty.Register<TreeComboBox, object?>(nameof(SelectedItem),
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<TreeComboBox, bool>(nameof(IsDropDownOpen));

    private TreeView? _tree;

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public IDataTemplate? ItemTemplate
    {
        get => GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_tree != null)
            _tree.SelectionChanged -= OnTreeSelectionChanged;

        _tree = e.NameScope.Find<TreeView>("PART_Tree");
        if (_tree != null)
        {
            _tree.SelectedItem = SelectedItem;
            _tree.SelectionChanged += OnTreeSelectionChanged;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedItemProperty && _tree != null && !Equals(_tree.SelectedItem, SelectedItem))
            _tree.SelectedItem = SelectedItem;
    }

    private void OnTreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_tree?.SelectedItem is not { } item)
            return;
        SelectedItem = item;
        IsDropDownOpen = false;
    }
}
