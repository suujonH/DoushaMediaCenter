using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.MediaLibrary;

namespace DoushaMediaCenter.Views.Metadata;

/// <param name="Key">Identifies the picture: its SHA-256, else its URL; "file:&lt;path&gt;" for one picked here.</param>
/// <param name="Source">Name of the source, shown under it.</param>
/// <param name="Load">A preview; called when the picture comes into view.</param>
/// <param name="File">Where the picture is once it was loaded, to tell its size.</param>
public sealed record ImageCandidate(string Key, ImageType Type, string Source, Func<Task<IImage?>> Load, int? Width, int? Height, Func<string?>? File = null);

/// <summary>
/// Picks the pictures of an item: for each type the chosen ones, a file of the user's own, and all the sources found.
/// There may be several backdrops, one of every other type.
/// </summary>
public sealed class ImagePicker : UserControl
{
    private const string FilePrefix = "file:";

    // Of the type itself, shown before 全部 is pressed.
    private const int FirstTiles = 12;

    private readonly StackPanel _panel = new() { Spacing = 16 };
    private readonly SemaphoreSlim _loading = new(6);
    private readonly Dictionary<string, Task<Preview>> _previews = [];

    /// <param name="Size">Of the original in pixels.</param>
    private sealed record Preview(IImage? Image, ImageImporter.ImageProbe? Size = null, long? Bytes = null);

    private List<ImageCandidate> _candidates = [];
    private Dictionary<ImageType, List<string>> _chosen = [];

    public ImagePicker() => Content = _panel;

    /// <param name="chosen">Keys of candidates; one that is no candidate is kept, without a preview unless it is a file.</param>
    public void Load(IReadOnlyList<ImageCandidate> candidates, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> chosen)
    {
        _candidates = Merge(candidates);
        _chosen = chosen.ToDictionary(c => c.Key, c => c.Value.Distinct().ToList());
        _previews.Clear();
        _panel.Children.Clear();
        foreach (var type in Enum.GetValues<ImageType>())
            _panel.Children.Add(Section(type));
    }

    /// <summary>The keys of the chosen pictures of each type, in order; types without one are left out.</summary>
    public IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Read() =>
        _chosen.Where(c => c.Value.Count > 0).ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Value.ToList());

    /// <summary>One entry per picture and type, naming every source that has it.</summary>
    internal static List<ImageCandidate> Merge(IEnumerable<ImageCandidate> candidates) =>
        candidates.GroupBy(c => (c.Type, c.Key)).Select(g => (g.FirstOrDefault(c => c is { Width: > 0, Height: > 0 }) ?? g.First()) with
        {
            Source = string.Join("、", g.Select(c => c.Source).Distinct()),
        }).ToList();

    /// <summary>What a type can be chosen from: its own pictures first, then those of the other types, each once.</summary>
    internal static List<ImageCandidate> Offered(ImageType type, IReadOnlyList<ImageCandidate> candidates) =>
        candidates.OrderBy(c => c.Type == type ? 0 : 1).DistinctBy(c => c.Key).ToList();

    /// <summary>What is chosen after a click: a backdrop is added or taken away, any other replaces the one there.</summary>
    internal static List<string> Pick(ImageType type, IReadOnlyList<string> chosen, string key) =>
        type != ImageType.Backdrop ? [key] : chosen.Contains(key) ? chosen.Where(k => k != key).ToList() : [.. chosen, key];

    private List<string> Chosen(ImageType type) => _chosen.GetValueOrDefault(type) ?? [];

    private Control Section(ImageType type)
    {
        var previews = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        var tiles = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        var byKey = new Dictionary<string, Button>();
        var status = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.Parse("#E5484D")) };

        void ShowChosen()
        {
            previews.Children.Clear();
            foreach (var key in Chosen(type))
            {
                var remove = Small("移除");
                remove.Click += (_, _) => Choose(Chosen(type).Where(k => k != key).ToList());
                var candidate = Offered(type, _candidates).FirstOrDefault(c => c.Key == key) ??
                                (key.StartsWith(FilePrefix)
                                    ? OfFile(type, key[FilePrefix.Length..], null)
                                    : new ImageCandidate(key, type, "", () => Task.FromResult<IImage?>(null), null, null));
                var caption = Caption(candidate, 160);
                previews.Children.Add(new StackPanel { Spacing = 4, Children = { Picture(candidate, 160, caption), caption, remove } });
            }
            previews.IsVisible = previews.Children.Count > 0;
            foreach (var (key, tile) in byKey)
                Mark(tile, Chosen(type).Contains(key));
        }

        void Choose(List<string> keys)
        {
            _chosen[type] = keys;
            ShowChosen();
        }

        Button Tile(ImageCandidate candidate)
        {
            var caption = Caption(candidate, 110);
            var tile = new Button
            {
                Padding = new Thickness(3), BorderThickness = new Thickness(2), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand),
                Content = new StackPanel { Spacing = 2, Children = { Picture(candidate, 110, caption), caption } },
            };
            tile.Click += (_, _) => Choose(Pick(type, Chosen(type), candidate.Key));
            return byKey[candidate.Key] = tile;
        }

        var upload = Small("上传…");
        upload.Click += async (_, _) =>
        {
            var before = _candidates.ToList();
            var bad = await UploadAsync(type);
            foreach (var added in _candidates.Except(before))
                tiles.Children.Insert(0, Tile(added));
            ShowChosen();
            status.Text = bad.Count == 0 ? "" : "不是可识别的图片：" + string.Join("、", bad);
        };

        var all = Offered(type, _candidates);
        var first = Math.Min(FirstTiles, all.Count(c => c.Type == type));
        foreach (var candidate in all.Take(first))
            tiles.Children.Add(Tile(candidate));
        ShowChosen();

        var section = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = ItemKindNames.Of(type), FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
                            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SystemControlForegroundAccentBrush"),
                        },
                        upload, status,
                    },
                },
                previews, tiles,
            },
        };
        if (all.Count > first)
        {
            var more = Small($"全部 {all.Count} 张");
            more.Click += (_, _) =>
            {
                section.Children.Remove(more);
                foreach (var candidate in all.Skip(first))
                    tiles.Children.Add(Tile(candidate));
                ShowChosen();
            };
            section.Children.Add(more);
        }
        return section;
    }

    private static void Mark(Button tile, bool selected)
    {
        if (selected)
            tile[!BorderBrushProperty] = new DynamicResourceExtension("SystemControlForegroundAccentBrush");
        else
            tile.BorderBrush = Brushes.Transparent;
    }

    /// <summary>The picture in its final size from the start, loaded once it is in view.</summary>
    private Control Picture(ImageCandidate candidate, double height, TextBlock caption)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        var failed = new TextBlock
        {
            Text = "无法显示", FontSize = 11, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = ChoiceBox.Gray,
        };
        var frame = new Border
        {
            Width = WidthOf(candidate, height), Height = height, CornerRadius = new CornerRadius(3), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("SystemControlBackgroundBaseLowBrush"),
            Child = new Panel { Children = { image, failed } },
        };
        var (visible, started) = (false, false);
        frame.EffectiveViewportChanged += async (_, e) =>
        {
            visible = e.EffectiveViewport.Intersects(new Rect(frame.Bounds.Size));
            if (!visible && failed.IsVisible)
            {
                // Out of view: tried again the next time it is seen.
                _previews.Remove(candidate.Key);
                failed.IsVisible = started = false;
            }
            if (!visible || started)
                return;
            started = true;
            if (!_previews.TryGetValue(candidate.Key, out var preview))
            {
                await _loading.WaitAsync();
                try
                {
                    // Scrolled past while waiting: again the next time it is in view.
                    if (!visible)
                    {
                        started = false;
                        return;
                    }
                    if (!_previews.TryGetValue(candidate.Key, out preview))
                        _previews[candidate.Key] = preview = LoadAsync(candidate);
                    await preview;
                }
                finally
                {
                    _loading.Release();
                }
            }
            var loaded = await preview;
            image.Source = loaded.Image;
            caption.Text = CaptionText(candidate, loaded);
            failed.IsVisible = image.Source == null;
        };
        return frame;
    }

    private static async Task<Preview> LoadAsync(ImageCandidate candidate)
    {
        try
        {
            var image = await candidate.Load();
            return image == null || candidate.File == null ? new Preview(image) : await Task.Run(() =>
                candidate.File() is { } path && new FileInfo(path) is { Exists: true } file ? new Preview(image, Probe(path), file.Length) : new Preview(image));
        }
        catch (Exception e)
        {
            Log.Debug("Scrape", $"Preview of {candidate.Key} failed: {e.Message}");
            return new Preview(null);
        }
    }

    internal static double WidthOf(ImageCandidate candidate, double height)
    {
        var ratio = candidate is { Width: > 0 and var w, Height: > 0 and var h } ? (double)w / h : candidate.Type switch
        {
            ImageType.Primary => 2.0 / 3,
            ImageType.Banner => 5.4,
            ImageType.Logo => 2.5,
            _ => 16.0 / 9,
        };
        return Math.Round(Math.Clamp(height * ratio, 74, height * 2.5));
    }

    /// <summary>Pixels, bytes and source, each on its line, which is there before they are known so that nothing moves.</summary>
    private static string CaptionText(ImageCandidate candidate, Preview? loaded)
    {
        // The file itself: a site may say another size than it sends.
        var pixels = loaded?.Size is { } size ? $"{size.Width}×{size.Height}" : candidate is { Width: > 0 and var w, Height: > 0 and var h } ? $"{w}×{h}" : " ";
        return $"{pixels}\n{(loaded?.Bytes is { } bytes ? Library.Size.Format(bytes) : " ")}\n{candidate.Source}";
    }

    private static TextBlock Caption(ImageCandidate candidate, double height)
    {
        var text = new TextBlock
        {
            Text = CaptionText(candidate, null), FontSize = 11, MaxLines = 3,
            MaxWidth = WidthOf(candidate, height), HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.ForegroundProperty] = ChoiceBox.Gray,
        };
        if (candidate.Source.Length > 0)
            ToolTip.SetTip(text, candidate.Source);
        return text;
    }

    private async Task<IReadOnlyList<string>> UploadAsync(ImageType type)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return [];
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"选择{ItemKindNames.Of(type)}图片",
            AllowMultiple = type == ImageType.Backdrop,
            FileTypeFilter = [FilePickerFileTypes.ImageAll, FilePickerFileTypes.All],
        });
        return await AddFilesAsync(type, files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    /// <summary>Adds files as candidates and chooses them; returns the names of those that are not pictures.</summary>
    internal async Task<IReadOnlyList<string>> AddFilesAsync(ImageType type, IEnumerable<string> paths)
    {
        var bad = new List<string>();
        foreach (var path in paths)
        {
            var key = FilePrefix + path;
            if (await Task.Run(() => Probe(path)) is not { } size)
            {
                bad.Add(Path.GetFileName(path));
                continue;
            }
            if (_candidates.All(c => c.Type != type || c.Key != key))
                _candidates.Add(OfFile(type, path, size));
            if (!Chosen(type).Contains(key))
                _chosen[type] = Pick(type, Chosen(type), key);
        }
        return bad;
    }

    private static ImageCandidate OfFile(ImageType type, string path, ImageImporter.ImageProbe? size) =>
        new(FilePrefix + path, type, "上传", async () => await Thumbnails.FromFileAsync(path, 400), size?.Width, size?.Height, () => path);

    private static ImageImporter.ImageProbe? Probe(string path)
    {
        try
        {
            return ImageImporter.Probe(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Button Small(string text) => new() { Content = text, Padding = new Thickness(10, 3), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left };
}
