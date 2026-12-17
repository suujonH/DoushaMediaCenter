using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Scraping;

namespace DoushaMediaCenter.Views;

/// <summary>
/// First step of 添加媒体: 刮削 (a site and its id, fetched on OK) or 手动输入. Either way the input window opens next,
/// filled with what was scraped.
/// </summary>
public sealed class AddMediaChooser : ChromeWindow
{
    /// <summary>The site picked last since the program started, also when nothing was fetched from it.</summary>
    private static string? _lastSite;

    private readonly LibraryService _service;
    private readonly RadioButton _scrape = new() { Content = "刮削", GroupName = "add-mode", IsChecked = true };
    private readonly RadioButton _manual = new() { Content = "手动输入", GroupName = "add-mode" };
    private readonly ComboBox _site = new() { Width = 260 };
    private readonly TextBox _id = new() { PlaceholderText = "ID 或网址", Width = 260 };
    private readonly Control _scrapeSection;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 340, Opacity = 0.8 };
    private readonly Button _ok = new() { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
    private CancellationTokenSource? _busy;
    private bool _loading;

    private AddMediaChooser(LibraryService service)
    {
        _service = service;
        Title = "添加媒体";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _scrapeSection = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new SettingItem { Header = "数据来源", Content = _site },
                new SettingItem { Header = "ID", Content = _id },
            },
        };
        _scrape.IsCheckedChanged += (_, _) => UpdateMode();
        _site.SelectionChanged += (_, _) =>
        {
            var site = _site.SelectedItem as SiteChoice;
            _id.PlaceholderText = site?.Example is { } example ? $"例如 {example}" : "ID 或网址";
            if (!_loading && site != null)
                _lastSite = site.Key;
        };
        _id.TextChanged += (_, _) => SelectSiteOfAddress();
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        cancel.Click += (_, _) => Close(null);
        _ok.Click += async (_, _) => await ConfirmAsync();
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { _scrape, _manual } },
                _scrapeSection,
                _status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _ok } },
            },
        };
        LoadSites();
        UpdateMode();
        Opened += async (_, _) =>
        {
            _id.Focus();
            await _service.LoadProvidersAsync();
            LoadSites();
            SelectSiteOfAddress();
        };
        Closed += (_, _) => _busy?.Cancel();
    }

    /// <summary>Asks 刮削 or 手动输入, then opens the input window for the given place, files and preselection.</summary>
    /// <param name="files">SHA-256 of recorded files to add.</param>
    public static async Task StartAsync(Window owner, LibraryService service, string? libraryId, string? parentId,
        IReadOnlyList<string>? paths = null, IReadOnlyCollection<string>? preselect = null, IReadOnlyList<string>? files = null)
    {
        var chooser = new AddMediaChooser(service);
        var result = await chooser.ShowDialog<Choice?>(owner);
        if (result == null)
            return;
        new AddMediaWindow(service, libraryId, parentId, paths, files ?? preselect, result.Metadata, result.Provider).Show(owner);
    }

    private sealed record Choice(ScrapedMetadata? Metadata, IMetadataProvider? Provider);

    private sealed record SiteChoice(string Key, string Name, string? Example)
    {
        public override string ToString() => Name;
    }

    /// <summary>Sites that can be used now (TMDb needs its API key); the last used one is preselected.</summary>
    private void LoadSites()
    {
        // Not what the box shows: it falls back to the first site while the last one's list is still loading.
        var last = _lastSite ?? _service.Settings.LastProvider;
        var hasTmdb = !string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey);
        var sites = _service.Providers.Where(p => hasTmdb || !p.Key.StartsWith("Tmdb", StringComparison.Ordinal))
            .Select(p => MetaTubeSites.Find(p.Key) is { } site
                ? new SiteChoice(p.Key, $"{site.Name} · {site.Host}", site.Example) : new SiteChoice(p.Key, p.Name, null)).ToList();
        _loading = true;
        _site.ItemsSource = sites;
        _site.SelectedItem = sites.FirstOrDefault(s => s.Key == last) ?? sites.FirstOrDefault();
        _loading = false;
        _status.Text = sites.Count > 0 ? "" : "没有可用的数据来源：在 设置 › 刮削 填 TMDb API Key";
    }

    /// <summary>A pasted address selects its site when that is in the list.</summary>
    private void SelectSiteOfAddress()
    {
        var sites = _site.Items.OfType<SiteChoice>().ToList();
        if (ScrapeAddress.FindProvider(_id.Text, sites.Select(s => s.Key)) is { } key)
            _site.SelectedItem = sites.First(s => s.Key == key);
    }

    private void UpdateMode() => _scrapeSection.IsVisible = _scrape.IsChecked == true;

    private async Task ConfirmAsync()
    {
        if (_manual.IsChecked == true)
        {
            Close(new Choice(null, null));
            return;
        }
        var id = _id.Text?.Trim();
        if (_site.SelectedItem is not SiteChoice site || _service.FindProvider(site.Key) is not { } provider)
        {
            _status.Text = "请选择数据来源";
            return;
        }
        if (string.IsNullOrEmpty(id))
        {
            _status.Text = "请输入 ID";
            _id.Focus();
            return;
        }
        _busy?.Cancel();
        _busy = new CancellationTokenSource();
        var token = _busy.Token;
        _ok.IsEnabled = false;
        _status.Text = $"正在从 {provider.Name} 获取…";
        try
        {
            var metadata = await provider.GetByIdAsync(id, token);
            _service.Settings.LastProvider = provider.Key;
            App.Current.Pipeline.Save();
            Close(new Choice(metadata, provider));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _status.Text = "获取失败：" + e.Message;
            _ok.IsEnabled = true;
        }
    }
}
