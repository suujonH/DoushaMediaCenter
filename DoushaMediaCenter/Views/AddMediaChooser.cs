using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views;

/// <summary>First step of 添加媒体: 刮削 or 手动输入.</summary>
public sealed class AddMediaChooser : ChromeWindow
{
    private AddMediaChooser()
    {
        Title = "添加媒体";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var scrape = Choice("刮削", true);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(28, 20, 28, 26), Children = { scrape, Choice("手动输入", false) },
        };
        Opened += (_, _) => scrape.Focus();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(null);
        };
    }

    private Button Choice(string text, bool scrape)
    {
        var button = Ui.Button(text, () => Close(scrape), accent: scrape);
        (button.Width, button.Height, button.FontSize) = (150, 52, 15);
        (button.HorizontalContentAlignment, button.VerticalContentAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        return button;
    }

    /// <summary>Asks 刮削 or 手动输入, then opens the window for the given place and files.</summary>
    /// <param name="libraryId">Null when no place was chosen.</param>
    /// <param name="parentId">The 媒体 or 分组 to add to; null at the top of the library.</param>
    /// <param name="files">SHA-256 of recorded files to add.</param>
    /// <param name="add">分组 or 视频 to begin with that one in a 媒体; null for what the place allows.</param>
    public static async Task StartAsync(Window owner, LibraryService service, string? libraryId, string? parentId,
        IReadOnlyList<string>? paths = null, IReadOnlyList<string>? files = null, ItemKind? add = null)
    {
        if (await new AddMediaChooser().ShowDialog<bool?>(owner) is not { } scrape)
            return;
        var added = (await OpenAsync(paths ?? [])).Concat(Recorded(service, files ?? [])).ToList();
        var tags = added.Count == 0 ? [] : NameTags.Of(added.Select(f => f.Path ?? f.Name).ToList(), AddFile.RootOf(paths ?? []));
        new AddMediaWindow(service, libraryId, parentId, scrape, added, tags, add).Show(owner);
    }

    /// <summary>The media files at these places; hashing them goes on while they are shown.</summary>
    internal static async Task<IReadOnlyList<AddFile>> OpenAsync(IReadOnlyList<string> paths)
    {
        var found = paths.Count == 0 ? [] : await Task.Run(() => AddFile.Find(paths));
        return found.Select(f => new AddFile(Path.GetFileName(f.Path), f.Path, f.Mime, App.Current.Files.EnsureRecordedAsync(f.Path, requireVideo: false))).ToList();
    }

    internal static IReadOnlyList<AddFile> Recorded(LibraryService service, IReadOnlyList<string> files)
    {
        var jobs = files.Count == 0 ? [] : App.Current.Transcode.Store.List().DistinctBy(j => j.Sha256).ToDictionary(j => j.Sha256, j => j.FileName);
        return files.Distinct().Select(sha =>
        {
            var path = LocalPaths.Find(sha);
            var name = jobs.GetValueOrDefault(sha) ?? Path.GetFileName(path) ?? service.Store.FindByFile(sha).FirstOrDefault()?.Name ?? sha[..12];
            return new AddFile(name, path, service.Files.Get(sha)?.Mime ?? "video/unknown", Task.FromResult<string?>(sha));
        }).ToList();
    }
}
