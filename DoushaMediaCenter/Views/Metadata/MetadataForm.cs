using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views.Metadata;

/// <summary>
/// Edits the metadata of a media, group or video: the fields some source or the user has a value for, by category. The other
/// sources' values are gray beside each; a field can be removed (hover its name) and added again (添加, at the bottom).
/// The list at the left goes to a category or field. A category all sources agree about starts folded.
/// </summary>
public sealed class MetadataForm : UserControl
{
    private readonly StackPanel _panel = new() { Spacing = 6 };
    private readonly Dictionary<FormField, ChoiceBox> _boxes = [];
    private MetadataFormModel _model = new(MetaLevel.Media, [], new Dictionary<string, ItemFieldRecord>());
    private Control? _adding;
    private readonly StackPanel _list = new() { Margin = new Thickness(4, 8) };
    private readonly ScrollViewer _scroll;
    private readonly Dictionary<string, Category> _categories = [];

    // Kept while the item is shown: deciding the last field of a category does not fold it.
    private readonly Dictionary<string, bool> _open = [];

    /// <summary>A category here and in the list, with what only shows while it is unfolded.</summary>
    private sealed record Category(IReadOnlyList<FormField> Fields, Control Header, IReadOnlyList<Control> Bodies, IReadOnlyList<PathIcon> Arrows, PathIcon Check, Dictionary<FormField, PathIcon> Checks);

    public MetadataForm()
    {
        // Like the pin of the metadata panel: fades in while the name is hovered, out when left.
        Styles.Add(new Style(x => x.OfType<Button>().Class("remove"))
        {
            Setters =
            {
                new Setter(BackgroundProperty, Brushes.Transparent),
                new Setter(OpacityProperty, 0.0),
                new Setter(TransitionsProperty, new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromSeconds(0.2) } }),
            },
        });
        Styles.Add(new Style(x => x.OfType<Border>().Class("name").Class(":pointerover").Descendant().OfType<Button>().Class("remove"))
        {
            Setters = { new Setter(OpacityProperty, 1.0) },
        });
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("gray"))
        {
            Setters = { new Setter(ForegroundProperty, ChoiceBox.Gray) },
        });
        Styles.Add(new Style(x => x.OfType<TextBlock>().Class("gray").Class(":pointerover"))
        {
            Setters = { new Setter(ForegroundProperty, new DynamicResourceExtension("SystemControlForegroundBaseHighBrush")) },
        });
        _scroll = new ScrollViewer { Content = new Border { Child = _panel, Padding = new Thickness(12, 10, 20, 16) } };
        Content = new DockPanel
        {
            Children =
            {
                new Border
                {
                    Width = 160, BorderThickness = new Thickness(0, 0, 1, 0), [!Border.BorderBrushProperty] = Ui.Line, Child = new ScrollViewer { Content = _list },
                }.Left(),
                _scroll,
            },
        };
        Build();
    }

    /// <param name="sources">With the name shown for each, in the order they were chosen.</param>
    /// <param name="fields">What is stored for the item; empty for a new one.</param>
    /// <param name="judged">See <see cref="MetadataFormModel"/>.</param>
    public void Load(MetaLevel level, IReadOnlyList<(string Name, ItemScrape Scrape)> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields,
        Dictionary<string, string>? judged = null)
    {
        _model = new MetadataFormModel(level, sources, fields, judged);
        _open.Clear();
        _scroll.Offset = default;
        Build();
    }

    internal IReadOnlyList<FormField> Conflicts => _model.Conflicts;

    /// <summary>The user decided about a field, or removed one.</summary>
    internal event Action? Judged;

    /// <summary>Brings the field into view and opens its list, with the current value selected.</summary>
    internal void Jump(FormField field) => Dispatcher.UIThread.Post(() =>
    {
        if (_boxes.GetValueOrDefault(field) is not { } box)
            return;
        Fold(field.Field.Category, open: true);
        UpdateLayout();
        ((Control)box.Parent!).BringIntoView();
        UpdateLayout();
        box.Open();
    }, DispatcherPriority.Loaded);

    /// <summary>The fields with their values and sources, and the markers of those removed.</summary>
    public IReadOnlyDictionary<string, ItemFieldRecord> Read() => _model.Read();

    private void Build()
    {
        _panel.Children.Clear();
        _boxes.Clear();
        _list.Children.Clear();
        _categories.Clear();
        _adding = null;
        var fields = _model.Shown;
        // One layout for every row, so the boxes line up; no room for hints when no source can say anything.
        var hints = fields.Any(f => f.Hints && f.Choices.Count > 0);
        foreach (var category in fields.GroupBy(f => f.Field.Category))
            AddCategory(category.Key, category.ToList(), hints);
        if (_model.Hidden.Count > 0)
            _panel.Children.Add(AddButton());
    }

    private void AddCategory(string name, IReadOnlyList<FormField> fields, bool hints)
    {
        _open.TryAdd(name, !fields.All(f => f.Agreed));
        var (arrow, listArrow) = (Arrow(), Arrow());
        var header = new Button
        {
            Background = Brushes.Transparent, Padding = new Thickness(0, 4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, IsTabStop = false,
            Margin = new Thickness(0, _panel.Children.Count == 0 ? 0 : 6, 0, 0),
            Content = Ui.Row(arrow, new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, FontSize = 15, [!TextBlock.ForegroundProperty] = Ui.Accent }),
        };
        header.Click += (_, _) => Fold(name, !_open[name]);
        var rows = new StackPanel { Spacing = 6 };
        rows.Children.AddRange(fields.Select(f => Row(f, hints)));
        _panel.Children.Add(header);
        _panel.Children.Add(rows);

        var check = Check();
        var fold = new Button { Background = Brushes.Transparent, Padding = new Thickness(6, 8), IsTabStop = false, Content = listArrow };
        fold.Click += (_, _) => Fold(name, !_open[name]);
        var checks = fields.ToDictionary(f => f, _ => Check());
        var entries = new StackPanel();
        entries.Children.AddRange(fields.Select(f => Entry(f.Field.Name, checks[f], 28, () => GoTo(name, f))));
        _list.Children.Add(new DockPanel { Children = { fold.Left(), Entry(name, check, 2, () => GoTo(name), FontWeight.SemiBold) } });
        _list.Children.Add(entries);

        _categories[name] = new Category(fields, header, [rows, entries], [arrow, listArrow], check, checks);
        Fold(name, _open[name]);
        ShowChecks(name);

        static PathIcon Arrow() => new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, [!ForegroundProperty] = ChoiceBox.Gray };
        static PathIcon Check() => new() { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Green, Data = Geometry.Parse(Ui.CheckPath) };
    }

    private static Button Entry(string text, PathIcon check, double indent, Action go, FontWeight weight = FontWeight.Normal)
    {
        var button = new Button
        {
            Background = Brushes.Transparent, Padding = new Thickness(indent, 5, 8, 5), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false,
            Content = new DockPanel { HorizontalSpacing = 6, Children = { check.Right(), new TextBlock { Text = text, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis } } },
        };
        button.Click += (_, _) => go();
        return button;
    }

    private void Fold(string name, bool open)
    {
        _open[name] = open;
        var category = _categories[name];
        foreach (var body in category.Bodies)
            body.IsVisible = open;
        foreach (var arrow in category.Arrows)
            arrow.Data = Geometry.Parse(open ? "M5,8 L6.4,6.6 L12,12.2 L17.6,6.6 L19,8 L12,15 Z" : "M8,5 L15,12 L8,19 L6.6,17.6 L12.2,12 L6.6,6.4 Z");
    }

    private void ShowChecks(string name)
    {
        if (_categories.GetValueOrDefault(name) is not { } category)
            return;
        foreach (var (field, check) in category.Checks)
            check.IsVisible = field.Agreed;
        category.Check.IsVisible = category.Fields.All(f => f.Agreed);
    }

    /// <summary>Unfolds the category and brings it, or the field, to the top.</summary>
    private void GoTo(string name, FormField? field = null)
    {
        Fold(name, open: true);
        UpdateLayout();
        var category = _categories[name];
        var target = field == null ? category.Header : ((StackPanel)category.Bodies[0]).Children[category.Fields.ToList().IndexOf(field)];
        if (target.TranslatePoint(default, _panel) is { } at)
            _scroll.Offset = new Vector(0, Math.Min(at.Y, Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height)));
    }

    private Control Row(FormField field, bool hints)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(hints ? "136,3*,2*" : "136,*"), ColumnSpacing = 10 };
        row.Children.Add(NameCell(field));
        if (field.Field.Kind == MetaKind.Urls)
        {
            var urls = Addresses(field);
            Grid.SetColumn(urls, 1);
            row.Children.Add(urls);
            return row;
        }

        var box = new ChoiceBox(field.IsMultiline) { VerticalAlignment = VerticalAlignment.Top };
        _boxes[field] = box;
        box.Box.PlaceholderText = Placeholder(field.Field.Kind);
        if (field.IsMultiline)
        {
            box.Box.MinHeight = 76;
            box.Box.MaxHeight = 200;
            box.Box.TextWrapping = field.Field.Kind == MetaKind.People ? TextWrapping.NoWrap : TextWrapping.Wrap;
        }
        var choices = field.Choices.Select((c, i) => new Choice(MetaFields.Display(field.Field, c.Value), Sources(c), c, Best: i == 0)).ToList();
        box.Choices = choices;
        box.Current = () => choices.FirstOrDefault(c => c.Value == field.Current);
        box.SetText(field.Text);
        Grid.SetColumn(box, 1);
        row.Children.Add(box);

        var hint = new TextBlock
        {
            Classes = { "gray" }, FontSize = 12, Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = field.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxLines = field.IsMultiline ? 4 : 1, Margin = new Thickness(0, 8, 0, 0),
        };
        hint.Tapped += (_, _) => box.Open();
        Grid.SetColumn(hint, 2);
        var agreed = new PathIcon
        {
            Width = 14, Height = 14, Margin = new Thickness(0, 9, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Foreground = Ui.Green, Data = Geometry.Parse(Ui.CheckPath),
        };
        ToolTip.SetTip(agreed, "所有来源相同");
        Grid.SetColumn(agreed, 2);
        if (hints)
            row.Children.AddRange([hint, agreed]);

        void ShowHints()
        {
            var others = field.Others;
            hint.IsVisible = others.Count > 0;
            agreed.IsVisible = field.Agreed;
            ShowChecks(field.Field.Category);
            hint.Text = string.Join(" · ", others.Select(c => $"{Sources(c)}：{Short(field.Field, c.Value, 60)}"));
            ToolTip.SetTip(hint, new TextBlock
            {
                Text = string.Join("\n", others.Select(c => $"{Sources(c)}：{Short(field.Field, c.Value, 600)}")), TextWrapping = TextWrapping.Wrap, MaxWidth = 480,
            });
        }
        ShowHints();
        box.Typed += text =>
        {
            // Not valid: marked until it is, and back to the last valid value when the box is left.
            var valid = field.SetText(text);
            DataValidationErrors.SetErrors(box.Box, valid ? null : ["格式：" + Placeholder(field.Field.Kind)]);
            if (valid)
                _model.Judge(field);
            ShowHints();
        };
        box.Taken += choice =>
        {
            field.Take((FieldChoice)choice.Value);
            DataValidationErrors.SetErrors(box.Box, null);
            ShowHints();
            _model.Judge(field);
            Judged?.Invoke();
        };
        box.Box.LostFocus += (_, _) =>
        {
            if (box.IsOpen)
                return;
            DataValidationErrors.SetErrors(box.Box, null);
            box.SetText(field.Text);
            // Not while typing: the rows would move.
            Judged?.Invoke();
        };
        return row;
    }

    /// <summary>One line per address, which opens it, with a button that removes it; a box for another.</summary>
    private Control Addresses(FormField field)
    {
        var list = new StackPanel { Spacing = 4 };
        var add = new TextBox { PlaceholderText = "添加网址" };
        add.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(add.Text))
                return;
            // Not the window's 下一步.
            e.Handled = true;
            Add();
        };
        add.TextChanged += (_, _) => DataValidationErrors.SetErrors(add, null);
        add.LostFocus += (_, _) => Add();
        Show();
        return new StackPanel { Spacing = 4, Children = { list, add } };

        void Add()
        {
            var url = add.Text?.Trim() ?? "";
            if (url.Length == 0)
                return;
            if (!MetaFields.IsWeb(url))
            {
                DataValidationErrors.SetErrors(add, ["格式：https://…"]);
                return;
            }
            add.Text = "";
            Set(MetaFields.ToList(field.Value).Append(url));
        }

        void Set(IEnumerable<string> urls)
        {
            field.SetText(string.Join("\n", urls.Distinct()));
            Show();
            ShowChecks(field.Field.Category);
        }

        void Show()
        {
            list.Children.Clear();
            foreach (var url in MetaFields.ToList(field.Value))
            {
                var link = new TextBlock
                {
                    Text = url, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
                    Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent, [!TextBlock.ForegroundProperty] = Ui.Accent,
                };
                ToolTip.SetTip(link, url);
                link.Tapped += (_, _) => _ = Library.ShellOpen.OpenAsync(url);
                list.Children.Add(new DockPanel
                {
                    Height = 32, HorizontalSpacing = 8, Children = { Ui.Sign(Ui.CrossPath, "删除", () => Set(MetaFields.ToList(field.Value).Where(u => u != url))).Right(), link },
                });
            }
        }
    }

    /// <summary>The name, with the button that removes the field.</summary>
    private Control NameCell(FormField field)
    {
        var line = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Height = 32,
            Children = { new TextBlock { Text = field.Field.Name, VerticalAlignment = VerticalAlignment.Center } },
        };
        if (field.Field.Key != MetaFields.Title)
        {
            var remove = new Button
            {
                Classes = { "remove" }, Padding = new Thickness(0), Width = 18, Height = 18, CornerRadius = new CornerRadius(3), IsTabStop = false,
                VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Content = new PathIcon
                {
                    Width = 10, Height = 10, [!ForegroundProperty] = ChoiceBox.Gray,
                    Data = Geometry.Parse("M5.4,4 L12,10.6 L18.6,4 L20,5.4 L13.4,12 L20,18.6 L18.6,20 L12,13.4 L5.4,20 L4,18.6 L10.6,12 L4,5.4 Z"),
                },
            };
            ToolTip.SetTip(remove, "删除");
            remove.Click += async (_, _) => await RemoveAsync(field);
            line.Children.Add(remove);
        }
        return new Border { Classes = { "name" }, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top, Child = line };
    }

    private async Task RemoveAsync(FormField field)
    {
        if (field.Value != null && (TopLevel.GetTopLevel(this) is not Window owner ||
                                    !await new ConfirmDialog("删除", $"删除“{field.Field.Name}”？").ShowDialog<bool>(owner)))
            return;
        _model.Remove(field);
        Build();
        Judged?.Invoke();
    }

    // Adding a field

    private Control AddButton()
    {
        var add = new TextBlock
        {
            Classes = { "gray" }, Text = "添加", Cursor = new Cursor(StandardCursorType.Hand), Background = Brushes.Transparent,
            Padding = new Thickness(0, 6, 24, 6), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
        };
        add.Tapped += (_, _) => StartAdding();
        return add;
    }

    private void StartAdding()
    {
        if (_adding != null)
            return;
        var box = new ChoiceBox
        {
            Choices = _model.Hidden.Select(f => new Choice(f.Name, f.Category, f)).ToList(), Width = 220, HorizontalAlignment = HorizontalAlignment.Left,
        };
        box.Box.PlaceholderText = "名称";
        _adding = box;
        _panel.Children.Insert(_panel.Children.Count - 1, box);

        void Finish(MetaField? field)
        {
            if (_adding != box)
                return;
            _adding = null;
            _panel.Children.Remove(box);
            if (field == null)
                return;
            var added = _model.Add(field);
            _open[field.Category] = true;
            Build();
            // Its row is up in its category.
            Dispatcher.UIThread.Post(() =>
            {
                if (_boxes.GetValueOrDefault(added) is not { } row)
                    return;
                row.BringIntoView();
                row.Box.Focus();
            }, DispatcherPriority.Loaded);
        }
        box.Taken += choice => Finish((MetaField)choice.Value);
        box.Escaped += e =>
        {
            e.Handled = true;
            Finish(null);
        };
        box.Box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // Only when the focus went elsewhere in the window, not when the window lost it or the list was clicked.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is { } focused && focused != box.Box && !box.IsOpen)
                Finish(_model.Hidden.FirstOrDefault(f => f.Name == box.Box.Text?.Trim()));
        });
        Dispatcher.UIThread.Post(() =>
        {
            UpdateLayout();
            box.BringIntoView();
            box.Open();
        }, DispatcherPriority.Loaded);
    }

    // Text

    private static string Sources(FieldChoice choice) => string.Join("、", choice.Sources.Distinct());

    /// <summary>On one line; people by name only.</summary>
    internal static string Short(MetaField field, string value, int length)
    {
        var text = field.Kind == MetaKind.People ? string.Join("、", MetaFields.ToPeople(value).Select(p => p.Name)) : MetaFields.Display(field, value);
        text = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return text.Length > length ? text[..length] + "…" : text;
    }

    private static string? Placeholder(MetaKind kind) => kind switch
    {
        MetaKind.Number => "数字",
        MetaKind.Date => "yyyy-MM-dd",
        MetaKind.List => "用逗号分隔",
        MetaKind.People => "每行一人：姓名 | 角色 | 类型（Actor/Director/Writer）",
        MetaKind.Ids => "如 Tmdb=603, Imdb=tt0133093",
        _ => null,
    };
}
