using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views.Metadata;

/// <param name="Bytes">A small version of the picture.</param>
/// <param name="Length">Size of the original file.</param>
internal sealed record SmallPicture(byte[] Bytes, long? Length);

/// <summary>
/// Picks the pictures of an item, one type at a time: above the one in use, in the place Jellyfin shows it and the size it will
/// have; below what the sources offer for it and for the other types, each picture once however many of them have it. There may be several backdrops, one of
/// every other type. The user's own pictures are kept even when not in use.
/// </summary>
internal sealed class ImagePicker : UserControl
{
    private const string FilePrefix = LibraryService.FilePrefix;
    private const int FirstTiles = 40;

    /// <summary>A picture as it was looked at; without a preview it could not be had.</summary>
    private sealed record Seen(Bitmap? Preview, PictureLook? Look);

    /// <summary>The picture as it will be uploaded, and the sizes it could have.</summary>
    private sealed record Made(Bitmap Picture, int Side, int Width, int Height, long Bytes, IReadOnlyList<(int Side, int Width, int Height)> Sizes);

    private readonly Func<string, Task<string?>> _file;
    private readonly Func<string, ImageType, Task<SmallPicture?>> _small;
    private readonly Dictionary<string, Task<Seen>> _seen = [];
    private readonly Dictionary<(ImageType, string, int?), Task<Made?>> _made = [];

    private readonly StackPanel _types = new() { Margin = new Thickness(4, 8), Spacing = 2 };
    private readonly Image _used = new();
    private readonly RatioBox _place;
    private readonly TextBlock _message = Centered(Ui.Gray());
    private readonly StackPanel _sizes = new() { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock _position = Ui.Gray(), _status = Ui.Gray();
    private readonly StackPanel _turn;
    private readonly Button _manage;
    private readonly ContentControl _usedRatio = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ScrollViewer _own = Line(), _others = Line();

    private List<ImageCandidate> _candidates = [];
    private IReadOnlyList<PictureGroup> _groups = [];
    private Dictionary<ImageType, List<string>> _chosen = [], _uploads = [];
    private Dictionary<(ImageType, string), int> _sides = [];
    private IReadOnlyDictionary<ImageType, IReadOnlyList<string>> _loaded = new Dictionary<ImageType, IReadOnlyList<string>>();
    private ImageExtras _loadedExtras = ImageExtras.None;
    private Action? _suggest;
    private ImageType _type = ImageType.Primary;
    private double _poster = ImageSizes.Poster;
    private int _index, _version;
    private bool _allOwn, _allOther;

    /// <param name="file">The local file of a picture by its key, downloaded if needed; null when there is none.</param>
    /// <param name="small">A quicker way to see a picture; null when there is none.</param>
    public ImagePicker(Func<string, Task<string?>> file, Func<string, ImageType, Task<SmallPicture?>> small)
    {
        (_file, _small) = (file, small);
        _place = new RatioBox
        {
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(4), ClipToBounds = true, [!Border.BackgroundProperty] = Ground,
                    Child = new Panel { Children = { _used, _message, _usedRatio } },
                },
            },
        };
        _turn = Ui.Row(Ui.Small("‹", () => Turn(-1)), _position, Ui.Small("›", () => Turn(1)));
        _manage = Ui.Small("管理上传", ShowUploads);
        var above = new Grid { ColumnDefinitions = new ColumnDefinitions("170,*,170"), Margin = new Thickness(0, 12, 0, 8), Children = { _place, _sizes } };
        Grid.SetColumn(_place, 1);
        Grid.SetColumn(_sizes, 2);
        var buttons = Ui.Row(_turn, Ui.Small("上传…", () => _ = UploadAsync()), _manage);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        var used = new DockPanel { Children = { new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8), Children = { buttons, _status } }.Bottom(), above } };
        var title = new TextBlock { Text = "其他分组", FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 6, 0, 0), [!TextBlock.ForegroundProperty] = Ui.Accent };
        var others = new Border { BorderThickness = new Thickness(0, 1, 0, 0), [!Border.BorderBrushProperty] = Ui.Line, Child = new DockPanel { Children = { title.Top(), _others } } };
        Grid.SetRow(others, 1);
        var offers = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0), [!Border.BorderBrushProperty] = Ui.Line,
            Child = new Grid { RowDefinitions = new RowDefinitions("*,*"), Children = { _own, others } },
        };
        Grid.SetRow(offers, 1);
        Content = new DockPanel
        {
            Children =
            {
                new Border { Width = 160, BorderThickness = new Thickness(0, 0, 1, 0), [!Border.BorderBrushProperty] = Ui.Line, Child = new ScrollViewer { Content = _types } }.Left(),
                new Grid { RowDefinitions = new RowDefinitions("*,*"), Children = { used, offers } },
            },
        };
    }

    /// <summary>A single line of pictures as high as there is room; the wheel scrolls it sideways.</summary>
    private static ScrollViewer Line()
    {
        var line = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        line.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y == 0 || line.Extent.Width <= line.Viewport.Width)
                return;
            line.Offset = line.Offset.WithX(Math.Clamp(line.Offset.X - e.Delta.Y * 120, 0, line.Extent.Width - line.Viewport.Width));
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        return line;
    }

    private static DynamicResourceExtension Ground => new("SystemControlBackgroundBaseLowBrush");

    /// <param name="chosen">Keys of candidates, uploads, or others the item has.</param>
    /// <param name="poster">See <see cref="ImageSizes.Ratio"/>.</param>
    /// <param name="suggest">Nobody chose yet: called when better versions of the suggested pictures were found, which are then in use.</param>
    public void Load(IReadOnlyList<ImageCandidate> candidates, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> chosen, ImageExtras? extras = null,
        double poster = ImageSizes.Poster, Action? suggest = null)
    {
        extras ??= ImageExtras.None;
        _candidates = candidates.ToList();
        _chosen = chosen.ToDictionary(c => c.Key, c => c.Value.Distinct().ToList());
        _uploads = extras.Uploads.ToDictionary(c => c.Key, c => c.Value.ToList());
        _sides = extras.Sides.ToDictionary();
        (_loaded, _loadedExtras) = (Read(), Extras);
        (_poster, _suggest) = (poster, suggest);
        // Pictures of earlier items are not worth keeping all.
        if (_seen.Count > 800)
            _seen.Clear();
        _made.Clear();
        _groups = PictureGroup.Of(_candidates, Looks());
        Select(_type);
    }

    /// <summary>The keys of the chosen pictures of each type, in order; types without one are left out.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Read() =>
        _chosen.Where(c => c.Value.Count > 0).ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.ToList());

    public ImageExtras Extras => new(_sides.Where(s => Chosen(s.Key.Item1).Contains(s.Key.Item2)).ToDictionary(),
        _uploads.Where(u => u.Value.Count > 0).ToDictionary(u => u.Key, u => (IReadOnlyList<string>)u.Value.ToList()));

    public bool Changed => Read() is var now && (now.Count != _loaded.Count || now.Any(t => _loaded.GetValueOrDefault(t.Key)?.SequenceEqual(t.Value) != true))
                           || !Extras.Same(_loadedExtras);

    /// <summary>What is chosen after a click: the picture in use is taken away; another is added to the backdrops, and replaces any other.</summary>
    internal static List<string> Pick(ImageType type, IReadOnlyList<string> chosen, string key) =>
        chosen.Contains(key) ? chosen.Where(k => k != key).ToList() : type != ImageType.Backdrop ? [key] : [.. chosen, key];

    private List<string> Chosen(ImageType type) => _chosen.GetValueOrDefault(type) ?? [];

    private List<string> Uploads(ImageType type) => _uploads.GetValueOrDefault(type) ?? [];

    private double Ratio => ImageSizes.Ratio(_type, _poster);

    private void Choose(List<string> keys, string? show = null)
    {
        _chosen[_type] = keys;
        _suggest = null;
        _index = show != null && keys.IndexOf(show) is >= 0 and var i ? i : Math.Clamp(_index, 0, Math.Max(0, keys.Count - 1));
        ShowTypes();
        ShowUsed();
        ShowOffers();
    }

    /// <param name="same">Every version of the picture: if another of them is in use, it is this one for the user.</param>
    private void Toggle(IEnumerable<string> same, string key) =>
        Choose(Pick(_type, Chosen(_type), same.FirstOrDefault(Chosen(_type).Contains) ?? key), key);

    // Types

    /// <summary>Shows the first of these types, unless one of them is shown already.</summary>
    public void Show(IReadOnlySet<ImageType> types)
    {
        if (types.Count > 0 && !types.Contains(_type))
            Select(types.Min());
    }

    private void Select(ImageType type)
    {
        (_type, _index, _allOwn, _allOther) = (type, 0, false, false);
        _version++;
        _status.Text = "";
        _own.Offset = _others.Offset = default;
        // Pictures that could not be had are tried again.
        foreach (var key in _seen.Where(s => s.Value is { IsCompletedSuccessfully: true, Result.Preview: null }).Select(s => s.Key).ToList())
            _seen.Remove(key);
        ShowTypes();
        ShowUsed();
        ShowOffers();
        _ = LookAsync();
    }

    private void ShowTypes()
    {
        _types.Children.Clear();
        foreach (var type in Enum.GetValues<ImageType>())
        {
            var keys = Chosen(type);
            var picture = new Image { Stretch = Stretch.Uniform };
            var name = new TextBlock { Text = ItemKindNames.Of(type) + (keys.Count > 1 ? $" · {keys.Count}" : ""), VerticalAlignment = VerticalAlignment.Center };
            var button = new Button
            {
                Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, IsTabStop = false, Background = Brushes.Transparent,
                Content = Ui.Row(new Border { Width = 56, Height = 42, CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = picture, [!Border.BackgroundProperty] = Ground }, name),
            };
            if (type == _type)
            {
                button[!BackgroundProperty] = Ground;
                name.FontWeight = FontWeight.SemiBold;
                name[!TextBlock.ForegroundProperty] = Ui.Accent;
            }
            button.Click += (_, _) =>
            {
                if (type != _type)
                    Select(type);
            };
            if (keys.Count > 0)
                _ = ShowAsync(picture, keys[0], type);
            _types.Children.Add(button);
        }

        async Task ShowAsync(Image image, string key, ImageType type) => image.Source = (await SeeAsync(key, type)).Preview;
    }

    // The picture in use

    private void Turn(int by)
    {
        if (Chosen(_type).Count is > 0 and var count)
            _index = (_index + by + count) % count;
        ShowUsed();
    }

    private int? SideOf(ImageType type, string key) => _sides.TryGetValue((type, key), out var side) ? side : null;

    private async void ShowUsed()
    {
        var (type, keys) = (_type, Chosen(_type));
        _place.Ratio = Ratio;
        _manage.IsEnabled = Uploads(type).Count > 0;
        _turn.IsVisible = keys.Count > 1;
        _position.Text = $"{_index + 1} / {keys.Count}";
        _used.Source = null;
        _usedRatio.Content = Badge(ImageSizes.NameOf(Ratio), HorizontalAlignment.Left, VerticalAlignment.Bottom);
        _sizes.Children.Clear();
        _message.Text = keys.Count == 0 ? "未选择" : "正在处理…";
        if (keys.Count == 0)
            return;
        var key = keys[_index];
        var side = SideOf(type, key);
        if (!_made.TryGetValue((type, key, side), out var making))
            _made[(type, key, side)] = making = MakeAsync(type, key, side);
        var made = await making;
        // Tried again the next time.
        if (made == null)
            _made.Remove((type, key, side));
        if (type != _type || Chosen(type).ElementAtOrDefault(_index) != key || SideOf(type, key) != side)
            return;
        _message.Text = made == null ? "无法显示" : "";
        if (made == null)
            return;
        _used.Source = made.Picture;
        _used.Stretch = ImageSizes.Fills(type, Ratio, (double)made.Width / made.Height) ? Stretch.UniformToFill : Stretch.Uniform;
        _sizes.Children.Clear();
        foreach (var size in made.Sizes)
        {
            var current = size.Side == made.Side;
            var tag = new Button
            {
                Content = $"{size.Width}×{size.Height}" + (current ? $" · {Library.Size.Format(made.Bytes)}" : ""), FontSize = 12, Padding = new Thickness(10, 3), CornerRadius = new CornerRadius(12),
            };
            if (current)
                tag.Classes.Add("accent");
            tag.Click += (_, _) =>
            {
                if (size.Side == made.Sizes[0].Side)
                    _sides.Remove((type, key));
                else
                    _sides[(type, key)] = size.Side;
                _suggest = null;
                ShowUsed();
            };
            _sizes.Children.Add(tag);
        }
    }

    /// <summary>The picture scaled as it will be uploaded; the copy is kept, so that it is not made again then.</summary>
    private async Task<Made?> MakeAsync(ImageType type, string key, int? chosen)
    {
        try
        {
            var path = await _file(key);
            return path == null ? null : await Task.Run(() =>
            {
                var bytes = File.ReadAllBytes(path);
                var side = ImageSizes.SideOf(type, chosen);
                if (ImageImporter.Probe(bytes) is not { } original
                    || new ScaledImages(_ => bytes).Get(Convert.ToHexStringLower(SHA256.HashData(bytes)), side, out _) is not { } scaled)
                    return null;
                // A photo lying on its side is turned upright.
                var turned = original.Width > original.Height != scaled.Width > scaled.Height && original.Width != original.Height && scaled.Width != scaled.Height;
                using var stream = new MemoryStream(scaled.Data);
                return new Made(new Bitmap(stream), side, scaled.Width, scaled.Height, scaled.Data.Length,
                    turned ? ImageSizes.Offer(type, original.Height, original.Width) : ImageSizes.Offer(type, original.Width, original.Height));
            });
        }
        catch (Exception e)
        {
            Log.Debug("Scrape", $"Picture {key} not scaled: {e.Message}");
            return null;
        }
    }

    // Looking at the pictures

    private Dictionary<string, PictureLook> Looks() =>
        _seen.Where(s => s.Value is { IsCompletedSuccessfully: true, Result.Look: not null }).ToDictionary(s => s.Key, s => s.Value.Result.Look!);

    /// <summary>Looks at every picture, those of the type shown first, and then puts together what is the same.</summary>
    private async Task LookAsync()
    {
        var version = _version;
        var all = _candidates.OrderBy(c => c.Type == _type ? 0 : 1).DistinctBy(c => c.Key).ToList();
        var own = all.TakeWhile(c => c.Type == _type).ToList();
        foreach (var part in new[] { own, all.Skip(own.Count).ToList() })
        {
            var waiting = new Queue<ImageCandidate>(part.Where(c => !_seen.TryGetValue(c.Key, out var seen) || !seen.IsCompleted));
            if (waiting.Count == 0)
                continue;
            var (count, done) = (waiting.Count, 0);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
            {
                while (version == _version && waiting.TryDequeue(out var next))
                {
                    await SeeAsync(next.Key, next.Type);
                    if (version == _version)
                        _status.Text = ++done < count ? $"比较图片 {done}/{count}" : "";
                }
            }));
            if (version != _version)
                return;
            var (candidates, looks) = (_candidates, Looks());
            var groups = await Task.Run(() => PictureGroup.Of(candidates, looks));
            if (version != _version)
                return;
            _groups = groups;
            ShowOffers();
        }
        Improve();
    }

    private bool IsFailed(string key) => _seen.GetValueOrDefault(key) is { IsCompletedSuccessfully: true, Result.Preview: null };

    /// <summary>Nothing to choose: it cannot be shown. One in use still is, so that it can be taken away.</summary>
    private bool IsOffered(string key) => !IsFailed(key) || Chosen(_type).Contains(key);

    /// <summary>
    /// Nobody chose yet: the suggested pictures are replaced by the best version there is of each, one that cannot be shown by the
    /// first of its type that can.
    /// </summary>
    private void Improve()
    {
        if (_suggest is not { } suggest)
            return;
        // When none can be shown, it is the connection.
        var replace = _groups.Any(g => !IsFailed(g.Best));
        var better = _chosen.ToDictionary(c => c.Key, c => c.Value.Select(k => !replace || !IsFailed(k) ? _groups.FirstOrDefault(g => g.Members.Any(m => m.Picture.Key == k))?.Best ?? k
            : PictureGroup.Sort(_groups.Where(g => g.Types.Contains(c.Key) && !IsFailed(g.Best)), ImageSizes.Ratio(c.Key, _poster)).FirstOrDefault()?.Best).OfType<string>().Distinct().ToList());
        if (better.All(b => b.Value.SequenceEqual(_chosen[b.Key])))
            return;
        _chosen = better;
        _index = Math.Clamp(_index, 0, Math.Max(0, Chosen(_type).Count - 1));
        _loaded = Read();
        suggest();
        ShowTypes();
        ShowUsed();
        ShowOffers();
    }

    private Task<Seen> SeeAsync(string key, ImageType type)
    {
        if (!_seen.TryGetValue(key, out var seen))
            _seen[key] = seen = LoadAsync(key, type, _candidates.FirstOrDefault(c => c.Key == key && c is { Width: > 0, Height: > 0 }));
        return seen;
    }

    private async Task<Seen> LoadAsync(string key, ImageType type, ImageCandidate? sized)
    {
        try
        {
            var small = await _small(key, type);
            var path = small == null ? await _file(key) : null;
            if (small == null && path == null)
                return new Seen(null, null);
            return await Task.Run(() =>
            {
                var bytes = small?.Bytes ?? File.ReadAllBytes(path!);
                // The file itself: a site may say another size than it sends.
                var look = small == null ? PictureLook.Of(bytes, null, null, bytes.Length) : PictureLook.Of(bytes, sized?.Width, sized?.Height, small.Length);
                if (look == null)
                    return new Seen(null, null);
                using var stream = new MemoryStream(bytes);
                return new Seen(Bitmap.DecodeToHeight(stream, 240), look);
            });
        }
        catch (Exception e)
        {
            Log.Debug("Scrape", $"Preview of {key} failed: {e.Message}");
            return new Seen(null, null);
        }
    }

    // What there is to choose from

    private void ShowOffers()
    {
        var uploads = Uploads(_type).Where(IsOffered).ToList();
        var offered = _groups.Where(g => g.Members.Any(m => IsOffered(m.Picture.Key))).ToList();
        var mine = PictureGroup.Sort(offered.Where(g => g.Types.Contains(_type)), Ratio);
        var others = PictureGroup.Sort(offered.Where(g => !g.Types.Contains(_type)), Ratio);
        Fill(_own, (Chosen(_type).LastOrDefault(uploads.Contains) ?? uploads.LastOrDefault()) is { } upload ? [Tile(upload, [upload], "上传", null)] : [], mine, _allOwn, () => _allOwn = true);
        Fill(_others, [], others, _allOther, () => _allOther = true);

        void Fill(ScrollViewer line, List<Control> tiles, IReadOnlyList<PictureGroup> groups, bool all, Action showAll)
        {
            tiles.AddRange(groups.Take(all ? int.MaxValue : FirstTiles).Select(g =>
                Tile(g.Best, g.Members.Select(m => m.Picture.Key).ToList(), string.Join("、", g.Members.Select(m => m.Picture.Source).Distinct()), g)));
            if (tiles.Count == 0)
            {
                line.Content = Centered(Ui.Gray("没有图片"));
                return;
            }
            var offset = line.Offset;
            // The scroll bar lies over the margin.
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 6, 10, 10) };
            panel.Children.AddRange(tiles);
            if (!all && groups.Count > FirstTiles)
            {
                var more = Ui.Small($"全部 {groups.Count} 张", () =>
                {
                    showAll();
                    ShowOffers();
                });
                more.VerticalAlignment = VerticalAlignment.Center;
                panel.Children.Add(more);
            }
            line.Content = panel;
            line.Offset = offset;
        }
    }

    /// <param name="same">The keys of every version of the picture.</param>
    /// <param name="group">Null for an upload.</param>
    private Button Tile(string key, IReadOnlyList<string> same, string source, PictureGroup? group)
    {
        var types = group == null || group.Types.Contains(_type) ? [] : group.Types;
        var seen = _seen.GetValueOrDefault(key) is { IsCompletedSuccessfully: true } done ? done.Result : null;
        var ratio = seen?.Look?.Ratio ?? group?.Ratio ?? ImageSizes.Ratio(types.Count > 0 ? types[0] : _type, _poster);
        var image = new Image { Stretch = Stretch.Uniform };
        var failed = Centered(Ui.Gray());
        var frame = new Panel { Children = { image, failed }, [!Panel.BackgroundProperty] = Ground };
        if (group is { Members.Count: > 1 })
            frame.Children.Add(Badge(group.Members.Count.ToString(), HorizontalAlignment.Left));
        if (types.Count > 0)
        {
            var names = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            names.Children.AddRange(types.Select(t => Badge(ItemKindNames.Of(t), HorizontalAlignment.Right)));
            frame.Children.Add(names);
        }
        var ratios = new ContentControl { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        frame.Children.Add(ratios);
        var caption = new TextBlock
        {
            FontSize = 11, MaxLines = 2, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, [!TextBlock.ForegroundProperty] = ChoiceBox.Gray,
        };
        ToolTip.SetTip(caption, source);
        var tile = new Button
        {
            Padding = new Thickness(3), BorderThickness = new Thickness(2), Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = new TilePanel(frame, caption, ratio),
        };
        if (same.Any(Chosen(_type).Contains))
            tile[!BorderBrushProperty] = Ui.Accent;
        tile.Click += (_, _) => Toggle(same, key);
        if (group != null)
            tile.ContextFlyout = new Flyout { Content = Versions(group) };
        Show(seen);
        if (seen == null)
            _ = FillAsync();
        return tile;

        void Show(Seen? now)
        {
            image.Source = now?.Preview;
            failed.Text = now is { Preview: null } ? "无法显示" : "";
            ratios.Content = now?.Look is { } look ? RatioBadge(look.Ratio) : null;
            caption.Text = $"{Pixels(group?.Members[0].Picture, now?.Look)}{(now?.Look?.Bytes is { } bytes ? " · " + Library.Size.Format(bytes) : "")}\n{source}";
        }

        async Task FillAsync()
        {
            // The sources' pictures are looked at in turn: the tile waits for its own.
            while (group != null && !_seen.ContainsKey(key))
            {
                await Task.Delay(200);
                if (TopLevel.GetTopLevel(tile) == null)
                    return;
            }
            Show(await SeeAsync(key, _type));
            tile.IsVisible = group == null || IsOffered(key);
        }
    }

    private static string Pixels(ImageCandidate? picture, PictureLook? look) =>
        look != null ? $"{look.Width}×{look.Height}" : picture is { Width: > 0, Height: > 0 } ? $"{picture.Width}×{picture.Height}" : " ";

    /// <summary>Where each version of a picture is from and how large it is; a click takes just that one.</summary>
    private Control Versions(PictureGroup group)
    {
        var list = new StackPanel { Spacing = 2 };
        foreach (var (picture, look) in group.Members)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("130,90,70") };
            string[] texts = [picture.Source, Pixels(picture, look), look?.Bytes is { } bytes ? Library.Size.Format(bytes) : ""];
            for (var i = 0; i < texts.Length; i++)
            {
                var text = new TextBlock { Text = texts[i], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                if (Chosen(_type).Contains(picture.Key))
                    text[!TextBlock.ForegroundProperty] = Ui.Accent;
                Grid.SetColumn(text, i);
                row.Children.Add(text);
            }
            var button = new Button { Content = row, Background = Brushes.Transparent, Padding = new Thickness(8, 5) };
            button.Click += (_, _) =>
            {
                var rest = Chosen(_type).Where(k => group.Members.All(m => m.Picture.Key != k)).ToList();
                Choose(_type == ImageType.Backdrop ? [.. rest, picture.Key] : [picture.Key], picture.Key);
            };
            list.Children.Add(button);
        }
        return new ScrollViewer { MaxHeight = 320, Content = list };
    }

    /// <summary>The picture's own ratio: green when it is the one its place in Jellyfin has, else yellow.</summary>
    private Border RatioBadge(double picture)
    {
        var name = ImageSizes.NameOf(picture);
        var fits = name == ImageSizes.NameOf(Ratio);
        var badge = Badge(name, HorizontalAlignment.Left, VerticalAlignment.Bottom);
        badge.Background = fits ? FittingRatio : OtherRatio;
        if (!fits)
            ((TextBlock)badge.Child!).Foreground = Brushes.Black;
        return badge;
    }

    private static readonly IBrush FittingRatio = Brush.Parse("#2E7D32"), OtherRatio = Brush.Parse("#FFC93C");

    private static Border Badge(string text, HorizontalAlignment side, VerticalAlignment edge = VerticalAlignment.Top) => new()
    {
        Background = new SolidColorBrush(Color.Parse("#B3000000")), CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 1), Margin = edge == VerticalAlignment.Top ? new Thickness(4, 4, 4, 0) : new Thickness(4, 0, 4, 4),
        HorizontalAlignment = side, VerticalAlignment = edge, Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.White },
    };

    private static TextBlock Centered(TextBlock text)
    {
        (text.HorizontalAlignment, text.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        return text;
    }

    // The user's own

    private async Task UploadAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;
        var (type, version) = (_type, _version);
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"选择{ItemKindNames.Of(type)}图片", AllowMultiple = true, FileTypeFilter = [FilePickerFileTypes.ImageAll, FilePickerFileTypes.All],
        });
        if (version != _version)
            return;
        var bad = await AddFilesAsync(type, files.Select(f => f.TryGetLocalPath()).OfType<string>());
        _status.Text = bad.Count == 0 ? "" : "不是可识别的图片：" + string.Join("、", bad);
    }

    /// <summary>Adds files to the uploads and uses them; returns the names of those that are not pictures.</summary>
    internal async Task<IReadOnlyList<string>> AddFilesAsync(ImageType type, IEnumerable<string> paths)
    {
        var files = paths.ToList();
        var pictures = await Task.Run(() => files.Where(IsPicture).ToList());
        if (!_uploads.TryGetValue(type, out var uploads))
            _uploads[type] = uploads = [];
        foreach (var key in pictures.Select(p => FilePrefix + p))
        {
            uploads.Remove(key);
            uploads.Add(key);
            if (!Chosen(type).Contains(key))
                _chosen[type] = Pick(type, Chosen(type), key);
        }
        if (pictures.Count > 0 && type == _type)
            Choose(Chosen(type), Chosen(type)[^1]);
        return files.Except(pictures).Select(p => Path.GetFileName(p)).ToList();
    }

    private static bool IsPicture(string path)
    {
        try
        {
            return ImageImporter.Probe(File.ReadAllBytes(path)) != null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>All uploads of the type: a click uses one, 删除 forgets it.</summary>
    private void ShowUploads()
    {
        var type = _type;
        var tiles = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, MaxWidth = 560 };
        var flyout = new Flyout { Placement = PlacementMode.Bottom, Content = new ScrollViewer { MaxHeight = 380, Content = tiles } };
        Fill();
        flyout.ShowAt(_manage);

        void Fill()
        {
            tiles.Children.Clear();
            foreach (var key in Enumerable.Reverse(Uploads(type)))
            {
                var tile = Tile(key, [key], key.StartsWith(FilePrefix, StringComparison.Ordinal) ? Path.GetFileName(key) : "上传", null);
                tile.Click += (_, _) => Fill();
                var remove = Ui.Small("删除", () => Remove(key));
                remove.HorizontalAlignment = HorizontalAlignment.Center;
                tiles.Children.Add(new StackPanel { Spacing = 4, Children = { tile, remove } });
            }
        }

        void Remove(string key)
        {
            Uploads(type).Remove(key);
            if (Uploads(type).Count == 0)
                flyout.Hide();
            Choose(Chosen(type).Where(k => k != key).ToList());
            Fill();
        }
    }
}

/// <summary>A picture over its caption. The picture is as high as there is room, and as wide as its ratio needs.</summary>
internal sealed class TilePanel : Panel
{
    private const double UsualHeight = 130, LeastPicture = 88, LeastWidth = 116, Gap = 3;
    private readonly Control _picture, _caption;
    private readonly double _ratio;

    public TilePanel(Control picture, Control caption, double ratio)
    {
        (_picture, _caption, _ratio) = (picture, caption, ratio);
        Children.AddRange([picture, caption]);
    }

    private Size PictureSize(double height, double caption)
    {
        height = double.IsFinite(height) ? Math.Max(20, height - caption - Gap) : UsualHeight;
        return new Size(Math.Round(Math.Clamp(height * _ratio, LeastPicture, Math.Max(LeastPicture, height * 3))), height);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _caption.Measure(new Size(LeastWidth, double.PositiveInfinity));
        var size = PictureSize(availableSize.Height, _caption.DesiredSize.Height);
        var width = Math.Max(size.Width, LeastWidth);
        _caption.Measure(new Size(width, double.PositiveInfinity));
        _picture.Measure(size);
        return new Size(width, size.Height + Gap + _caption.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var caption = _caption.DesiredSize.Height;
        var size = PictureSize(finalSize.Height, caption);
        _picture.Arrange(new Rect((finalSize.Width - size.Width) / 2, 0, size.Width, size.Height));
        _caption.Arrange(new Rect(0, size.Height + Gap, finalSize.Width, caption));
        return finalSize;
    }
}

/// <summary>Gives its children the largest place of a ratio that fits, in the middle.</summary>
internal sealed class RatioBox : Panel
{
    private double _ratio = 1;

    public double Ratio
    {
        get => _ratio;
        set
        {
            _ratio = value;
            InvalidateMeasure();
            InvalidateArrange();
        }
    }

    private Size Fit(Size room)
    {
        var width = Math.Min(room.Width, room.Height * Ratio);
        return double.IsFinite(width) ? new Size(width, width / Ratio) : default;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(Fit(availableSize));
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = Fit(finalSize);
        foreach (var child in Children)
            child.Arrange(new Rect((finalSize.Width - size.Width) / 2, (finalSize.Height - size.Height) / 2, size.Width, size.Height));
        return finalSize;
    }
}
