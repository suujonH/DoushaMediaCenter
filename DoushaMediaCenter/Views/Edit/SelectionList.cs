using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Edit;
using SelectionMode = DoushaMediaCenter.Edit.SelectionMode;

namespace DoushaMediaCenter.Views;

/// <summary>左侧「选区」: three empty slots at first; one more empty slot whenever all are used.</summary>
public sealed class SelectionList : UserControl
{
    private const int MinSlots = 3;
    private const double CardHeight = 80;
    private const double ThumbWidth = 112;
    private const double ThumbHeight = 63;

    private static readonly (SelectionMode Mode, string Text)[] Modes =
        [(SelectionMode.Detector, "目标"), (SelectionMode.Area, "区域"), (SelectionMode.Mosaic, "马赛克")];

    private readonly ListBox _list;

    public ObservableCollection<SelectionSlot> Slots { get; } = [];
    public SelectionSlot? Selected => _list.SelectedItem as SelectionSlot;

    /// <summary>(previous, current). The previous slot is null when it was just removed from Slots.</summary>
    public event Action<SelectionSlot?, SelectionSlot?>? SelectionChanged;
    /// <summary>Raised after the confirmation, if one was needed.</summary>
    public event Action<SelectionSlot>? DeleteRequested;
    public event Action<SelectionSlot, string>? Renamed;
    public event Action<SelectionSlot, SelectionMode>? ModeSwitched;

    public SelectionList()
    {
        _list = new ListBox
        {
            ItemsSource = Slots,
            SelectionMode = Avalonia.Controls.SelectionMode.Single,
            ItemTemplate = new FuncDataTemplate<SelectionSlot>((slot, _) => slot == null ? null : new Card(this, slot)),
        };
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(0)),
                new Setter(MarginProperty, new Thickness(0, 0, 0, 4)),
            },
        });
        _list.SelectionChanged += (_, e) =>
        {
            var previous = e.RemovedItems.OfType<SelectionSlot>().FirstOrDefault();
            var current = e.AddedItems.OfType<SelectionSlot>().FirstOrDefault();
            if (previous != null)
                previous.IsSelected = false;
            if (current != null)
                current.IsSelected = true;
            SelectionChanged?.Invoke(previous != null && Slots.Contains(previous) ? previous : null, current);
        };
        // While the selected slot is itself still empty (nothing drawn), pressing another empty slot does nothing.
        void Block(object? sender, PointerEventArgs e)
        {
            if (Selected is { State: SlotState.Fresh, IsKept: false }
                && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is SelectionSlot { State: SlotState.Empty })
                e.Handled = true;
        }
        _list.AddHandler(PointerPressedEvent, Block, RoutingStrategies.Tunnel);
        _list.AddHandler(PointerReleasedEvent, Block, RoutingStrategies.Tunnel);
        Content = _list;
        EnsureEmptySlot();
    }

    /// <summary>At least 3 slots, always one Empty at the end.</summary>
    public void EnsureEmptySlot()
    {
        // Slots that went back to empty anywhere in the list are dropped (kept while selected), then padded at the end.
        for (var i = Slots.Count - 1; i >= 0; i--)
            if (Slots[i].State == SlotState.Empty && !Slots[i].IsSelected)
                Slots.RemoveAt(i);
        while (Slots.Count < MinSlots || Slots[^1].State != SlotState.Empty)
            Slots.Add(new SelectionSlot());
    }

    private async Task AskDeleteAsync(SelectionSlot slot)
    {
        if (slot.Ranges.Count == 0)
        {
            DeleteRequested?.Invoke(slot);
            return;
        }
        if (TopLevel.GetTopLevel(this) is Window owner && await ConfirmDialog.ShowAsync(owner, "存在已添加范围，是否删除？"))
            DeleteRequested?.Invoke(slot);
    }

    /// <summary>One card; rebuilt whenever its slot changes.</summary>
    private sealed class Card : ContentControl
    {
        private readonly SelectionList _owner;
        private readonly SelectionSlot _slot;
        private bool _editing;
        private bool _stale;

        public Card(SelectionList owner, SelectionSlot slot)
        {
            _owner = owner;
            _slot = slot;
            Height = CardHeight;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            Build();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _slot.PropertyChanged += OnChanged;
            Build();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _slot.PropertyChanged -= OnChanged;
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            // A rename in progress keeps its TextBox; the card is rebuilt once it ends.
            if (_editing)
                _stale = true;
            else
                Build();
        }

        private void Build()
        {
            var slot = _slot;
            if (slot.State == SlotState.Empty)
            {
                Content = new TextBlock
                {
                    Text = "添加选区", FontStyle = FontStyle.Italic, Opacity = 0.6,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                };
                return;
            }
            var drawn = slot.State == SlotState.Drawn;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(8, 8) };
            grid.Children.Add(Thumb());

            var info = new StackPanel { Spacing = 3, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new ContentControl();
            name.Content = NameText();
            info.Children.Add(name);
            info.Children.Add(ModeSwitch());
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            if (drawn)
            {
                var close = new Button
                {
                    Content = "✕", FontSize = 11, Padding = new Thickness(4, 0), MinHeight = 0, MinWidth = 0,
                    Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -4, -4, 0),
                };
                close.Click += (_, _) => _ = _owner.AskDeleteAsync(slot);
                Grid.SetColumn(close, 1);
                grid.Children.Add(close);
            }
            Content = grid;

            Control NameText()
            {
                var text = new TextBlock
                {
                    Text = slot.Name, FontWeight = drawn ? FontWeight.SemiBold : FontWeight.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, drawn ? 18 : 0, 0),
                };
                text.DoubleTapped += (_, e) =>
                {
                    e.Handled = true;
                    name.Content = Editor();
                };
                return text;
            }

            Control Editor()
            {
                var box = new TextBox { Text = slot.Name, FontSize = 13, MinHeight = 0, Padding = new Thickness(4, 2) };
                var done = false;
                void Finish(bool commit)
                {
                    if (done)
                        return;
                    done = true;
                    _editing = false;
                    var text = box.Text?.Trim() ?? "";
                    if (commit && text.Length > 0 && text != slot.Name)
                        _owner.Renamed?.Invoke(slot, text);
                    // Rebuild even when nothing changed, to put the label back.
                    _stale = false;
                    Build();
                }
                box.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter)
                        Finish(true);
                    else if (e.Key == Key.Escape)
                        Finish(false);
                    else
                        return;
                    e.Handled = true;
                };
                box.LostFocus += (_, _) => Finish(true);
                _editing = true;
                box.AttachedToVisualTree += (_, _) =>
                {
                    box.Focus();
                    box.SelectAll();
                };
                return box;
            }
        }

        private Control Thumb()
        {
            var slot = _slot;
            var d = slot.Definition;
            // No region yet: plain grey.
            if (slot.State != SlotState.Drawn || d == null)
                return new Panel { Width = ThumbWidth, Height = ThumbHeight, Background = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Center };
            var panel = new Panel { Width = ThumbWidth, Height = ThumbHeight, Background = Brushes.Black, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
            if (slot.SourceSize is not { Width: > 0, Height: > 0 } size)
            {
                if (slot.Thumbnail != null)
                    panel.Children.Add(new Image { Source = slot.Thumbnail, Stretch = Stretch.Uniform });
                return panel;
            }
            // The region in source pixels: the drawn box, or the whole frame for a mosaic.
            var region = d.Mode != SelectionMode.Mosaic && d.Boxes.FirstOrDefault() is { } b ? new Rect(b.X, b.Y, b.W, b.H).Intersect(new Rect(size)) : new Rect(size);
            if (region.Width < 1 || region.Height < 1)
                region = new Rect(size);
            if (slot.Thumbnail is { } bitmap)
            {
                var scale = bitmap.PixelSize.Width / size.Width;
                var crop = new PixelRect((int)(region.X * scale), (int)(region.Y * scale),
                    Math.Max(1, (int)(region.Width * scale)), Math.Max(1, (int)(region.Height * scale)));
                crop = crop.Intersect(new PixelRect(bitmap.PixelSize));
                if (crop.Width > 0 && crop.Height > 0)
                    panel.Children.Add(new Image { Source = new CroppedBitmap(bitmap, crop), Stretch = Stretch.Uniform });
            }
            // Detections inside the region, shifted to its origin and scaled with it.
            var shapes = Shapes(region);
            if (shapes.Count > 0)
            {
                var overlay = new DetectionOverlay { Width = region.Width, Height = region.Height, IsHitTestVisible = false, CanDraw = false, ClipToBounds = true };
                overlay.Set(shapes);
                panel.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = overlay, IsHitTestVisible = false });
            }
            return panel;
        }

        private List<OverlayShape> Shapes(Rect region)
        {
            var slot = _slot;
            var shapes = new List<OverlayShape>();
            var d = slot.Definition;
            if (d == null || d.Mode == SelectionMode.Area || slot.Samples.Count == 0)
                return shapes;
            var at = d.Boxes.FirstOrDefault()?.At;
            var sample = at is { } t ? slot.Samples.MinBy(s => Math.Abs(s.At - t))
                : slot.Samples.FirstOrDefault(s => s.Detections.Any(x => x.Score >= d.Threshold));
            if (sample == null)
                return shapes;
            var dx = region.X;
            var dy = region.Y;
            foreach (var det in sample.Detections.Where(x => x.Score >= d.Threshold))
                shapes.Add(new OverlayShape(slot.Color, new Rect(det.X - dx, det.Y - dy, det.W, det.H),
                    det.Polygon?.Select(p => new Point(p.X - dx, p.Y - dy)).ToList(), false, false));
            return shapes;
        }

        private Control ModeSwitch()
        {
            var slot = _slot;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var (mode, text) in Modes)
            {
                var button = new ToggleButton
                {
                    Content = text, FontSize = 11, Padding = new Thickness(6, 1), MinHeight = 0, MinWidth = 0, Height = 20,
                    IsChecked = slot.Mode == mode,
                };
                button.Click += (_, _) =>
                {
                    if (slot.Mode != mode)
                        _owner.ModeSwitched?.Invoke(slot, mode);
                    // Mutually exclusive: the card is redrawn from the slot, whatever the handler did.
                    Build();
                };
                row.Children.Add(button);
            }
            return row;
        }
    }

    /// <summary>Small yes/no window.</summary>
    private sealed class ConfirmDialog : ChromeWindow
    {
        private ConfirmDialog(string text)
        {
            Title = "确认";
            SizeToContent = SizeToContent.WidthAndHeight;
            CanResize = false;
            CanMinimize = false;
            CanMaximize = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var yes = new Button { Content = "删除", Padding = new Thickness(16, 5), Classes = { "accent" } };
            var no = new Button { Content = "取消", IsDefault = true, IsCancel = true, Padding = new Thickness(16, 5) };
            yes.Click += (_, _) => Close(true);
            no.Click += (_, _) => Close(false);
            Content = new StackPanel
            {
                Spacing = 16, Margin = new Thickness(24, 16, 24, 20), MinWidth = 300,
                Children =
                {
                    new TextBlock { Text = text, FontSize = 15, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { yes, no },
                    },
                },
            };
            Opened += (_, _) => no.Focus();
        }

        public static Task<bool> ShowAsync(Window owner, string text) => new ConfirmDialog(text).ShowDialog<bool>(owner);
    }
}
