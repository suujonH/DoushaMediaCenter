using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;

namespace DoushaMediaCenter.Views.Metadata;

/// <param name="Text">Shown, filtered by, and put into the box when taken.</param>
/// <param name="Note">Gray, on the right.</param>
/// <param name="Best">Marked with a thumbs-up.</param>
internal sealed record Choice(string Text, string? Note, object Value, bool Best = false);

/// <summary>
/// A text box with a single-choice list under it, which a click into the box opens. Typing filters and ranks the list, Up and Down move in it, Enter or a click
/// takes a choice, Esc closes it. The keyboard focus stays in the box.
/// </summary>
internal sealed class ChoiceBox : UserControl
{
    private readonly ListBox _list = new() { Focusable = false, Background = Brushes.Transparent, MaxHeight = 320 };
    private readonly Popup _popup;
    private bool _setting;
    // The press that is going on gave the box the focus.
    private bool _entered;

    public ChoiceBox(bool multiline = false)
    {
        Box = new TextBox { AcceptsReturn = multiline };
        var border = new Border
        {
            Child = _list, Padding = new Thickness(0, 4), BorderThickness = new Thickness(1),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("ComboBoxDropDownBackground"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("ComboBoxDropDownBorderBrush"),
            [!Border.CornerRadiusProperty] = new DynamicResourceExtension("OverlayCornerRadius"),
        };
        // Scrolling in the list must not scroll the form behind it.
        border.AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        _popup = new Popup
        {
            Child = border, PlacementTarget = Box, Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true, OverlayDismissEventPassThrough = true, OverlayInputPassThroughElement = Box,
        };
        Content = new Panel { Children = { Box, _popup } };

        _list.ItemTemplate = new FuncDataTemplate<Choice>((choice, _) => choice == null ? null : Row(choice));
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(FocusableProperty, false),
                new Setter(PaddingProperty, new Thickness(10, 5)),
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
            },
        });
        _list.Tapped += (_, e) =>
        {
            if ((e.Source as StyledElement)?.DataContext is Choice choice)
                Take(choice);
        };
        // Before the box itself uses the arrows and Enter.
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Box.GotFocus += (_, e) => _entered = e.NavigationMethod == NavigationMethod.Pointer;
        // The box handles the click itself. Dragging marks text.
        Box.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            var entered = _entered;
            _entered = false;
            if (e.InitialPressMouseButton == MouseButton.Left && Box.SelectionStart == Box.SelectionEnd && !_popup.IsOpen)
            {
                // Coming to a box that holds one of the choices is to compare it with the others, not to look for it.
                if (entered && Holding(Choices, Box.Text, Current?.Invoke()) is { } held)
                    Show(Choices, held);
                else
                    OpenMatching();
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        Box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_setting)
                OnTyped();
        };
    }

    public TextBox Box { get; }

    public IReadOnlyList<Choice> Choices { get; set; } = [];

    /// <summary>The choice that is selected when the list opens; otherwise the first.</summary>
    public Func<Choice?>? Current { get; set; }

    public bool IsOpen => _popup.IsOpen;

    /// <summary>The user typed; not raised for a taken choice.</summary>
    public event Action<string>? Typed;

    public event Action<Choice>? Taken;

    /// <summary>Esc was pressed, with the list open or not; set Handled to keep it from the window.</summary>
    public event Action<KeyEventArgs>? Escaped;

    public void SetText(string text)
    {
        _setting = true;
        Box.Text = text;
        _setting = false;
    }

    /// <summary>Opens the list with every choice, whatever is in the box.</summary>
    public void Open()
    {
        Box.Focus();
        Show(Choices, Current?.Invoke() ?? Choices.FirstOrDefault());
    }

    /// <summary>Opens the list with the choices that match the text; the one that is the current value always does.</summary>
    private void OpenMatching()
    {
        var current = Current?.Invoke();
        var found = Rank(Choices, Box.Text);
        if (found.Count == 0 && current != null)
            found = [current];
        Show(found, Box.AcceptsReturn ? null : current != null && found.Contains(current) ? current : found.FirstOrDefault());
    }

    /// <summary>The choice whose text is exactly this one, the current one first; null when there is none.</summary>
    public static Choice? Holding(IReadOnlyList<Choice> choices, string? text, Choice? current) =>
        string.IsNullOrEmpty(text) ? null : current != null && current.Text == text ? current : choices.FirstOrDefault(c => c.Text == text);

    /// <summary>The choices that contain the text: the same first, then those starting with it; otherwise the order stays.</summary>
    public static IReadOnlyList<Choice> Rank(IReadOnlyList<Choice> choices, string? text)
    {
        var typed = Plain(text);
        if (typed.Length == 0)
            return choices;
        return choices.Select(c => (Choice: c, Text: Plain(c.Text))).Where(c => c.Text.Contains(typed, StringComparison.Ordinal))
            .OrderBy(c => c.Text == typed ? 0 : c.Text.StartsWith(typed, StringComparison.Ordinal) ? 1 : 2).Select(c => c.Choice).ToList();
    }

    private static string Plain(string? text) => (text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace(" ", "").Replace("\r", "").Trim();

    private void OnTyped()
    {
        Typed?.Invoke(Box.Text ?? "");
        // Long text is written, not searched for: typing does not open its list, and Enter is a new line until a choice is picked.
        if (Box.AcceptsReturn && !_popup.IsOpen)
            return;
        var found = Rank(Choices, Box.Text);
        Show(found, Box.AcceptsReturn || string.IsNullOrWhiteSpace(Box.Text) ? null : found.FirstOrDefault());
    }

    private void Show(IReadOnlyList<Choice> choices, Choice? selected)
    {
        if (choices.Count == 0 || TopLevel.GetTopLevel(this) == null)
        {
            _popup.IsOpen = false;
            return;
        }
        _list.ItemsSource = choices;
        _list.SelectedItem = selected;
        _list.MinWidth = Math.Max(160, Box.Bounds.Width - 2);
        _list.MaxWidth = Math.Max(560, Box.Bounds.Width - 2);
        _popup.IsOpen = true;
        if (selected != null)
            _list.ScrollIntoView(selected);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when _popup.IsOpen:
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _list.ItemCount - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
                e.Handled = true;
                break;
            case Key.Down when !Box.AcceptsReturn && Choices.Count > 0:
                Open();
                e.Handled = true;
                break;
            case Key.Enter when Box.AcceptsReturn && _list.SelectedItem == null:
                _popup.IsOpen = false;
                break;
            case Key.Enter when _popup.IsOpen:
                if (_list.SelectedItem is Choice choice)
                    Take(choice);
                _popup.IsOpen = false;
                e.Handled = true;
                break;
            case Key.Tab:
                _popup.IsOpen = false;
                break;
            case Key.Escape:
                e.Handled = _popup.IsOpen;
                _popup.IsOpen = false;
                Escaped?.Invoke(e);
                break;
        }
    }

    private void Take(Choice choice)
    {
        _popup.IsOpen = false;
        SetText(choice.Text);
        Box.Focus();
        Box.CaretIndex = choice.Text.Length;
        Taken?.Invoke(choice);
    }

    private static Control Row(Choice choice)
    {
        var row = new DockPanel();
        if (choice.Note is { Length: > 0 })
        {
            var note = new TextBlock
            {
                Text = choice.Note, FontSize = 12, MaxWidth = 180, Margin = new Thickness(16, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, [!TextBlock.ForegroundProperty] = Gray,
            };
            DockPanel.SetDock(note, Avalonia.Controls.Dock.Right);
            row.Children.Add(note);
        }
        var value = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
        if (choice.Best)
        {
            var best = Controls.Icons.Of(Material.Icons.MaterialIconKind.ThumbUp, 14, Scrape.Ui.Amber);
            (best.Margin, best.VerticalAlignment) = (new Thickness(6, 0, 0, 0), VerticalAlignment.Center);
            DockPanel.SetDock(best, Avalonia.Controls.Dock.Right);
            value.Children.Add(best);
        }
        value.Children.Add(new TextBlock { Text = choice.Text, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(value);
        return row;
    }

    internal static DynamicResourceExtension Gray => new("SystemControlForegroundBaseMediumBrush");
}
