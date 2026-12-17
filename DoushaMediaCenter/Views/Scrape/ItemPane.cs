using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Metadata;

namespace DoushaMediaCenter.Views.Scrape;

/// <summary>The metadata and pictures of one media, group or video, on two tabs.</summary>
internal sealed class ItemPane : UserControl
{
    private readonly LibraryService _service;
    private readonly ItemPictures _pictures;
    private readonly MetadataForm _form = new();
    private readonly ImagePicker _picker = new();
    private readonly ScrollViewer _formScroll, _pictureScroll;
    private readonly TabItem _pictureTab;
    private readonly TabControl _tabs = new() { Padding = new Thickness(0) };
    private IReadOnlyDictionary<string, ItemFieldRecord> _loadedFields = new Dictionary<string, ItemFieldRecord>();
    private IReadOnlyDictionary<ImageType, IReadOnlyList<string>> _loadedImages = new Dictionary<ImageType, IReadOnlyList<string>>();
    private IReadOnlyDictionary<ImageType, IReadOnlyList<string>> _given = new Dictionary<ImageType, IReadOnlyList<string>>();
    private Func<IReadOnlyList<ImageCandidate>>? _offer;

    public ItemPane(LibraryService service, ItemPictures pictures)
    {
        (_service, _pictures) = (service, pictures);
        _tabs.Styles.Add(new Style(x => x.OfType<TabItem>())
        {
            Setters = { new Setter(FontSizeProperty, 15.0), new Setter(MinHeightProperty, 34.0), new Setter(PaddingProperty, new Thickness(10, 0)) },
        });
        _formScroll = Scroll(_form);
        _pictureScroll = Scroll(_picker);
        _pictureTab = new TabItem { Header = "图片", Content = _pictureScroll };
        _tabs.Items.Add(new TabItem { Header = "信息", Content = _formScroll });
        _tabs.Items.Add(_pictureTab);
        _tabs.SelectionChanged += (_, _) => LoadPictures();
        Content = _tabs;
    }

    public void AddTab(string header, Control content) => _tabs.Items.Add(new TabItem { Header = header, Content = Scroll(content) });

    public int SelectedTab
    {
        get => _tabs.SelectedIndex;
        set => _tabs.SelectedIndex = value;
    }

    private static ScrollViewer Scroll(Control content) => new() { Content = new Border { Child = content, Padding = new Thickness(12, 10, 20, 16) } };

    /// <param name="offer">All pictures to choose from; asked for when they are looked at.</param>
    public void Load(MetaLevel level, IReadOnlyList<ItemScrape> sources, IReadOnlyDictionary<string, ItemFieldRecord> fields,
        Func<IReadOnlyList<ImageCandidate>> offer, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> images)
    {
        _form.Load(level, SourceNames.With(_service, sources), fields);
        _loadedFields = _form.Read();
        (_offer, _given) = (offer, images);
        _formScroll.Offset = _pictureScroll.Offset = default;
        LoadPictures();
    }

    private void LoadPictures()
    {
        if (_tabs.SelectedItem != _pictureTab || _offer is not { } offer)
            return;
        _offer = null;
        _picker.Load(offer(), _pictures.Shown(_given));
        _loadedImages = _picker.Read();
    }

    public IReadOnlyDictionary<string, ItemFieldRecord> Fields => _form.Read();

    public bool FieldsChanged => _form.Read() is var now && (now.Count != _loadedFields.Count || now.Any(f => _loadedFields.GetValueOrDefault(f.Key) != f.Value));

    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Images => ImagesChanged ? _pictures.Kept(_picker.Read()) : _given;

    public bool ImagesChanged => _offer == null && _picker.Read() is var now
                                 && (now.Count != _loadedImages.Count || now.Any(t => _loadedImages.GetValueOrDefault(t.Key)?.SequenceEqual(t.Value) != true));
}
