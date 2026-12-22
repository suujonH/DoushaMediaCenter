using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>
/// The metadata and pictures of one media, group or video, on two tabs. Above them, while a choice of sources is being worked
/// on: what they disagree about; pressing one goes there.
/// </summary>
internal sealed class ItemPane : UserControl
{
    private readonly LibraryService _service;
    // In what was judged, next to the fields.
    internal const string PicturesKey = "#Pictures";

    private readonly ItemPictures _pictures;
    private readonly MetadataForm _form = new();
    private readonly ImagePicker _picker;
    private readonly TabItem _pictureTab;
    private readonly TabControl _tabs = new() { Padding = new Thickness(0) };
    private IReadOnlyDictionary<string, ItemFieldRecord> _loadedFields = new Dictionary<string, ItemFieldRecord>();
    private IReadOnlyDictionary<ImageType, IReadOnlyList<string>> _given = new Dictionary<ImageType, IReadOnlyList<string>>();
    private ImageExtras _givenExtras = ImageExtras.None;
    private double _poster;
    private Action? _suggested;
    private Func<IReadOnlyList<ImageCandidate>>? _offer;
    private readonly WrapPanel _conflicts = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly Border _conflictBar;
    private Dictionary<string, string>? _judged;
    private string? _pictureTie;
    private IReadOnlySet<ImageType> _tiedPictures = new HashSet<ImageType>();
    private IReadOnlyList<(string Text, Action Go)> _others = [];

    public ItemPane(LibraryService service, ItemPictures pictures)
    {
        (_service, _pictures) = (service, pictures);
        _picker = new ImagePicker(pictures.FileAsync, pictures.SmallAsync);
        _tabs.Styles.Add(new Style(x => x.OfType<TabItem>())
        {
            Setters = { new Setter(FontSizeProperty, 15.0), new Setter(MinHeightProperty, 34.0), new Setter(PaddingProperty, new Thickness(10, 0)) },
        });
        _pictureTab = new TabItem { Header = "图片", Content = _picker };
        _tabs.Items.Add(new TabItem { Header = "信息", Content = _form });
        _tabs.Items.Add(_pictureTab);
        _tabs.SelectionChanged += (_, _) => LoadPictures();
        _conflictBar = new Border
        {
            IsVisible = false, Padding = new Thickness(12, 10), BorderThickness = new Thickness(0, 0, 0, 1), [!Border.BorderBrushProperty] = Ui.Line,
            Child = new ScrollViewer { MaxHeight = 94, Content = _conflicts },
        };
        _form.Judged += ShowConflicts;
        Content = new DockPanel { Children = { _conflictBar.Top(), _tabs } };
    }

    // Conflicts

    /// <summary>Items besides this one with something to decide.</summary>
    public void SetOthers(IReadOnlyList<(string Text, Action Go)> others)
    {
        _others = others;
        ShowConflicts();
    }

    /// <summary>Which pictures there are to decide between; null when no type has some from two sources.</summary>
    internal static string? PictureTie(IReadOnlyList<ItemScrape> sources)
    {
        var types = TiedPictures(sources);
        return types.Count == 0 ? null : string.Join("\n", sources.SelectMany(s => s.Images).Where(i => types.Contains(i.Type)).Select(i => $"{i.Type} {i.Url}").Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>The types some sources both have pictures of.</summary>
    internal static IReadOnlySet<ImageType> TiedPictures(IReadOnlyList<ItemScrape> sources) =>
        sources.SelectMany(s => s.Images.Select(i => i.Type).Distinct()).GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

    internal static int CountConflicts(MetaLevel level, IReadOnlyList<ItemScrape> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields, Dictionary<string, string> judged) =>
        sources.Count < 2 ? 0 : new MetadataFormModel(level, sources.Select(s => (s.Provider, s)).ToList(), fields, judged).Conflicts.Count
                                + (PictureTie(sources) is { } tie && judged.GetValueOrDefault(PicturesKey) != tie ? 1 : 0);

    private bool PicturesOpen => _judged != null && _pictureTie != null && _judged.GetValueOrDefault(PicturesKey) != _pictureTie;

    private void ShowConflicts()
    {
        _conflicts.Children.Clear();
        _conflictBar.IsVisible = false;
        if (_judged == null)
            return;
        var fields = _form.Conflicts;
        var count = fields.Count + (PicturesOpen ? 1 : 0);
        if (count + _others.Count == 0)
            return;
        _conflictBar.IsVisible = true;
        _conflicts.Children.Add(new TextBlock
        {
            Text = count > 0 ? $"冲突 {count}" : "冲突", FontWeight = FontWeight.SemiBold, Foreground = Ui.Amber, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
        });
        foreach (var field in fields)
            Add(field.Field.Name, () => Jump(field));
        if (PicturesOpen)
            Add("图片", JumpToPictures);
        foreach (var (text, go) in _others)
            Add(text, go);

        void Add(string text, Action go)
        {
            var button = Ui.Small(text, go);
            button.CornerRadius = new CornerRadius(12);
            // Taking the focus from a field shows the conflicts anew, and the button would be gone before the click is over.
            button.Focusable = false;
            _conflicts.Children.Add(button);
        }
    }

    private void Jump(FormField field)
    {
        SelectedTab = 0;
        _form.Jump(field);
    }

    private void JumpToPictures()
    {
        SelectedTab = 1;
        _picker.Show(_tiedPictures);
    }

    /// <summary>Goes to the first thing to decide here.</summary>
    public void JumpToConflict()
    {
        if (_form.Conflicts is [var first, ..])
            Jump(first);
        else if (PicturesOpen)
            JumpToPictures();
    }

    // Tabs

    public void AddTab(string header, Control content) => _tabs.Items.Add(new TabItem { Header = header, Content = Scroll(content) });

    public int SelectedTab
    {
        get => _tabs.SelectedIndex;
        set => _tabs.SelectedIndex = value;
    }

    private static ScrollViewer Scroll(Control content) => new() { Content = new Border { Child = content, Padding = new Thickness(12, 10, 20, 16) } };

    /// <param name="offer">All pictures to choose from; asked for when they are looked at.</param>
    /// <param name="judged">What was decided about the sources' conflicts, kept by the caller; null to show none.</param>
    /// <param name="extras">What goes with <paramref name="images"/>.</param>
    /// <param name="poster">See <see cref="Catalog.ImageSizes.Ratio"/>.</param>
    /// <param name="suggested">Nobody chose the pictures: called when <see cref="Images"/> has better versions of them.</param>
    public void Load(MetaLevel level, IReadOnlyList<ItemScrape> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields,
        Func<IReadOnlyList<ImageCandidate>> offer, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images,
        Dictionary<string, string>? judged = null, ImageExtras? extras = null, double poster = Catalog.ImageSizes.Poster, Action? suggested = null)
    {
        (_judged, _pictureTie, _tiedPictures, _others) = (judged, PictureTie(sources), TiedPictures(sources), []);
        _form.Load(level, SourceNames.With(_service, sources), fields, judged);
        _loadedFields = _form.Read();
        (_offer, _given, _givenExtras, _poster, _suggested) = (offer, images, extras ?? ImageExtras.None, poster, suggested);
        LoadPictures();
        ShowConflicts();
    }

    private void LoadPictures()
    {
        // Seeing them is enough: the suggested ones are marked there.
        if (_tabs.SelectedItem == _pictureTab && PicturesOpen)
        {
            _judged![PicturesKey] = _pictureTie!;
            ShowConflicts();
        }
        if (_tabs.SelectedItem != _pictureTab || _offer is not { } offer)
            return;
        _offer = null;
        var suggested = _suggested;
        _picker.Load(offer(), _pictures.Shown(_given), _pictures.Shown(_givenExtras), _poster, suggested == null ? null : () =>
        {
            // Another item may be shown since.
            if (_suggested != suggested)
                return;
            _given = _pictures.Kept(_picker.Read());
            suggested();
        });
    }

    public IReadOnlyDictionary<string, ItemFieldRecord> Fields => _form.Read();

    public bool FieldsChanged => _form.Read() is var now && (now.Count != _loadedFields.Count || now.Any(f => _loadedFields.GetValueOrDefault(f.Key) != f.Value));

    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Images => ImagesChanged ? _pictures.Kept(_picker.Read()) : _given;

    public ImageExtras Extras => ImagesChanged ? _pictures.Kept(_picker.Extras) : _givenExtras;

    public bool ImagesChanged => _offer == null && _picker.Changed;
}
