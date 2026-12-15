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
    private readonly LibraryService _service;
    private readonly RadioButton _scrape = new() { Content = "刮削", GroupName = "add-mode", IsChecked = true };
    private readonly RadioButton _manual = new() { Content = "手动输入", GroupName = "add-mode" };
    private readonly TextBox _server = new() { PlaceholderText = "http://nas:8080", Width = 260 };
    private readonly ComboBox _site = new() { Width = 260 };
    private readonly TextBox _id = new() { PlaceholderText = "ID 或网址", Width = 260 };
    private readonly Control _scrapeSection;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 340, Opacity = 0.8 };
    private readonly Button _ok = new() { Content = "确定", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
    private CancellationTokenSource? _busy;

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
                new SettingItem { Header = "MetaTube 服务器", Content = _server },
                new SettingItem { Header = "数据来源", Content = _site },
                new SettingItem { Header = "ID", Content = _id },
            },
        };
        _scrape.IsCheckedChanged += (_, _) => UpdateMode();
        _server.Text = _service.Settings.MetaTubeUrl;
        if (App.Current.MetaTube.IsAvailable)
            _server.PlaceholderText = "本机（自动启动）";
        _server.LostFocus += async (_, _) => await ApplyServerAsync();
        _server.KeyDown += async (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter)
                return;
            e.Handled = true;
            await ApplyServerAsync();
        };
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
            if (string.IsNullOrWhiteSpace(_server.Text) && _site.ItemCount == 0 && !_service.UsesLocalMetaTube)
                _server.Focus();
            else
                _id.Focus();
            if (_service.NeedsMetaTubeProviders)
                _status.Text = "正在读取 MetaTube 提供者…";
            await _service.LoadProvidersAsync();
            LoadSites();
        };
        Closed += (_, _) => _busy?.Cancel();
    }

    /// <summary>Asks 刮削 or 手动输入, then opens the input window for the given place, files and preselection.</summary>
    public static async Task StartAsync(Window owner, LibraryService service, string? libraryId, string? parentId,
        IReadOnlyList<string>? paths = null, IReadOnlyCollection<string>? preselect = null)
    {
        var chooser = new AddMediaChooser(service);
        var result = await chooser.ShowDialog<Choice?>(owner);
        if (result == null)
            return;
        new AddMediaWindow(service, libraryId, parentId, paths, preselect, result.Metadata, result.Provider).Show(owner);
    }

    private sealed record Choice(ScrapedMetadata? Metadata, IMetadataProvider? Provider);

    private sealed record SiteChoice(string Key, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>Sites that can be used now (TMDb needs its API key); the last used one is preselected.</summary>
    private void LoadSites()
    {
        var current = (_site.SelectedItem as SiteChoice)?.Key ?? _service.Settings.LastProvider;
        var hasTmdb = !string.IsNullOrWhiteSpace(_service.Settings.TmdbApiKey);
        var sites = _service.Providers.Where(p => hasTmdb || !p.Key.StartsWith("Tmdb", StringComparison.Ordinal))
            .Select(p => new SiteChoice(p.Key, p.Name)).ToList();
        _site.ItemsSource = sites;
        _site.SelectedItem = sites.FirstOrDefault(s => s.Key == current) ?? sites.FirstOrDefault();
        _status.Text = sites.Count > 0 ? "" : "没有可用的数据来源：填写 MetaTube 服务器，或在 设置 › 刮削 填 TMDb API Key";
    }

    /// <summary>Saves a changed server address and reads its providers again.</summary>
    private async Task ApplyServerAsync()
    {
        var url = string.IsNullOrWhiteSpace(_server.Text) ? null : _server.Text.Trim();
        if (url == _service.Settings.MetaTubeUrl)
            return;
        _service.Settings.MetaTubeUrl = url;
        App.Current.Pipeline.Save();
        _service.ResetProviders();
        _status.Text = !_service.NeedsMetaTubeProviders ? "" : "正在读取 MetaTube 提供者…";
        await _service.LoadProvidersAsync();
        LoadSites();
        if (url != null && !_service.Providers.Any(p => p.Key.StartsWith("MetaTube:", StringComparison.Ordinal)))
            _status.Text = "无法从该服务器读取提供者（地址或 设置 › 刮削 里的令牌）";
    }

    private void UpdateMode() => _scrapeSection.IsVisible = _scrape.IsChecked == true;

    private async Task ConfirmAsync()
    {
        if (_manual.IsChecked == true)
        {
            Close(new Choice(null, null));
            return;
        }
        await ApplyServerAsync();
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
