using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>"添加存储": pick a type, fill the form, test the connection, then return the new record (not yet saved).</summary>
public sealed class AddStorageWindow : ChromeWindow
{
    private readonly ContentControl _page = new();
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _back = new() { Content = "返回", Padding = new Thickness(16, 5), IsVisible = false };
    private readonly Button _add = new() { Content = "添加", Padding = new Thickness(16, 5), Classes = { "accent" }, IsVisible = false };
    private Func<StorageRecord>? _build;
    private Func<bool>? _ready;
    private RequiredField? _name;
    // R2 only: creates a missing bucket, refuses one that already holds files.
    private Func<IStorageClient, CancellationToken, Task<string?>>? _prepare;

    public AddStorageWindow()
    {
        Title = "添加存储";
        Width = 720;
        Height = 480;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _back.Click += (_, _) => ShowTypes();
        _add.Click += async (_, _) => await AddAsync();

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _back, _add } };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(_status);

        var root = new DockPanel { Margin = new Thickness(24, 16, 24, 20) };
        DockPanel.SetDock(footer, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(_page);
        Content = root;
        ShowTypes();
    }

    private void ShowTypes()
    {
        _build = null;
        _ready = null;
        _prepare = null;
        _back.IsVisible = false;
        _add.IsVisible = false;
        _status.Text = "";
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var r2Ready = App.Current.Pipeline.Value.Cloudflare.R2Ready;
        buttons.Children.Add(TypeButton("Cloudflare R2", () => _ = OpenR2Async(r2Ready), r2Ready ? "#2D7FF9" : "#8A8F98"));
        buttons.Children.Add(TypeButton("本地目录或 NAS", ShowLocal));
        buttons.Children.Add(TypeButton("Amazon S3 或兼容存储", ShowS3));
        _page.Content = buttons;
    }

    private static Button TypeButton(string text, Action click, string color = "#2D7FF9")
    {
        var button = new Button
        {
            Width = 240,
            Height = 110,
            Margin = new Thickness(6),
            FontSize = 15,
            Background = new SolidColorBrush(Color.Parse(color)),
            Foreground = Brushes.White,
            CornerRadius = new CornerRadius(6),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = text, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap },
        };
        button.Click += (_, _) => click();
        return button;
    }

    private void ShowForm(Control form, Func<bool> ready, Func<StorageRecord> build, params RequiredField[] fields)
    {
        _ready = ready;
        _build = build;
        _back.IsVisible = true;
        _add.IsVisible = true;
        _status.Text = "";
        void Update() => _add.IsEnabled = ready();
        foreach (var field in fields)
            field.Changed += Update;
        Update();
        _name = new RequiredField("名称", "方便识别，留空则用 Bucket 名或目录名", false);
        _page.Content = new ScrollViewer { Content = new StackPanel { Spacing = 12, Children = { _name, form } }, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }

    private async Task OpenR2Async(bool ready)
    {
        if (ready)
        {
            ShowR2();
            return;
        }
        if (!await new ConfirmDialog("Cloudflare R2", "Cloudflare R2 未设置，是否前往设置？", "前往设置").ShowDialog<bool>(this))
            return;
        var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;
        Close();
        main?.ShowSettings("Cloudflare");
    }

    private void ShowR2()
    {
        var cloudflare = App.Current.Pipeline.Value.Cloudflare;
        var bucket = new ComboBox { IsEditable = true, PlaceholderText = "选择或输入 Bucket 名称", HorizontalAlignment = HorizontalAlignment.Stretch };
        var create = new Button { Content = "新建", Padding = new Thickness(10, 5), VerticalAlignment = VerticalAlignment.Bottom };
        var prefix = new TextBox { PlaceholderText = "archive", Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = "Bucket", FontWeight = FontWeight.SemiBold }, bucket },
        });
        Grid.SetColumn(create, 1);
        row.Children.Add(create);
        var advanced = new Expander
        {
            Header = "高级",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Margin = new Thickness(0, 8, 0, 0),
                Children = { new SettingItem { Header = "归档前缀", Content = prefix } },
            },
        };
        var form = new StackPanel { Spacing = 12, Children = { row, advanced } };
        string? Name() => string.IsNullOrWhiteSpace(bucket.Text) ? null : bucket.Text.Trim();

        ShowForm(form, () => Name() != null,
            () => StorageRecord.New(StorageKind.R2) with
            {
                Bucket = Name(),
                Path = string.IsNullOrWhiteSpace(prefix.Text) ? null : prefix.Text.Trim(),
            });
        bucket.PropertyChanged += (_, e) =>
        {
            if (e.Property == ComboBox.TextProperty || e.Property == SelectingItemsControl.SelectedItemProperty)
                _add.IsEnabled = Name() != null;
        };

        HttpClient http = new();
        var client = new CloudflareClient(http, () => cloudflare.ApiToken);
        var accountId = cloudflare.AccountId!;
        Closed += (_, _) => http.Dispose();
        _prepare = (storage, ct) => R2BucketSetup.PrepareAsync(client, accountId, Name()!, storage.IsEmptyAsync, ct);

        async Task LoadAsync(string? select)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var names = await client.ListBucketsAsync(accountId, timeout.Token);
                bucket.ItemsSource = names;
                if (select != null)
                    bucket.SelectedItem = names.FirstOrDefault(x => x == select);
                if (select != null && bucket.SelectedItem == null)
                    bucket.Text = select;
            }
            catch (Exception e)
            {
                _status.Foreground = new SolidColorBrush(Color.Parse("#E5484D"));
                _status.Text = e is OperationCanceledException ? "连接超时" : e.Message;
            }
        }

        create.Click += async (_, _) =>
        {
            var dialog = new NamePromptDialog("新建 Bucket", "");
            if (!await dialog.ShowDialog<bool>(this))
                return;
            create.IsEnabled = false;
            _status.Foreground = null;
            _status.Text = "创建中…";
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await client.CreateBucketAsync(accountId, dialog.NameText, timeout.Token);
                _status.Text = "";
                await LoadAsync(dialog.NameText);
            }
            catch (Exception e)
            {
                _status.Foreground = new SolidColorBrush(Color.Parse("#E5484D"));
                _status.Text = e is OperationCanceledException ? "连接超时" : e.Message;
            }
            create.IsEnabled = true;
        };
        _ = LoadAsync(null);
    }

    private void ShowLocal()
    {
        var directory = new RequiredField("目录", "选择目录或输入 \\\\nas\\share", true);
        var browse = new Button { Content = "浏览…", Padding = new Thickness(10, 5), VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择目录" });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path)
                directory.Value = path;
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(directory);
        Grid.SetColumn(browse, 1);
        row.Children.Add(browse);
        ShowForm(row, () => directory.IsFilled,
            () => StorageRecord.New(StorageKind.Local) with { Path = directory.Value }, directory);
    }

    private void ShowS3()
    {
        var bucket = new RequiredField("Bucket", "输入 Bucket 名称", true);
        var endpoint = new RequiredField("服务器 Endpoint", "输入服务器地址（如 s3.amazonaws.com）", true);
        var region = new RequiredField("覆盖 Region", "输入指定的 Region（例如 us-west-1），或留空", false);
        var accessKey = new RequiredField("Access Key ID", "输入 Access Key ID", true);
        var secretKey = new RequiredField("Secret Access Key", "输入 Secret Access Key", true, secret: true);
        var token = new RequiredField("Session Token", "输入 Session Token，或留空", false, secret: true);
        var useHttp = new CheckBox { Content = "使用 HTTP 连接（不安全）" };
        var skipTls = new CheckBox { Content = "不验证 TLS 证书" };
        var pathStyle = new ToggleSwitch { IsChecked = true, OnContent = "开", OffContent = "关" };
        var prefix = new TextBox { PlaceholderText = "archive", Width = 280, HorizontalAlignment = HorizontalAlignment.Left };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 12, RowSpacing = 12 };
        grid.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        void Place(Control control, int column, int row)
        {
            Grid.SetColumn(control, column);
            Grid.SetRow(control, row);
            grid.Children.Add(control);
        }
        Place(bucket, 0, 0);
        Place(endpoint, 1, 0);
        Place(region, 2, 0);
        var checks = new StackPanel { Spacing = 4, Children = { useHttp, skipTls } };
        Grid.SetColumnSpan(checks, 3);
        Place(checks, 0, 1);
        Place(accessKey, 0, 2);
        Place(secretKey, 1, 2);
        Place(token, 2, 2);

        var advanced = new Expander
        {
            Header = "高级",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(0, 8, 0, 0),
                Children =
                {
                    new SettingItem { Header = "路径式访问", Content = pathStyle },
                    new SettingItem { Header = "归档前缀", Content = prefix },
                },
            },
        };
        var form = new StackPanel { Spacing = 12, Children = { grid, advanced } };

        ShowForm(form, () => bucket.IsFilled && endpoint.IsFilled && accessKey.IsFilled && secretKey.IsFilled,
            () =>
            {
                // An endpoint typed with a protocol picks UseHttp from it; the record keeps the bare host.
                var host = endpoint.Value!;
                var http = useHttp.IsChecked == true;
                if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    http = true;
                    host = host[7..];
                }
                else if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    host = host[8..];
                return StorageRecord.New(StorageKind.S3) with
                {
                    Bucket = bucket.Value,
                    Endpoint = host.TrimEnd('/'),
                    Region = region.Value,
                    UseHttp = http,
                    SkipTlsVerify = skipTls.IsChecked == true,
                    ForcePathStyle = pathStyle.IsChecked == true,
                    AccessKeyId = accessKey.Value,
                    SecretAccessKey = secretKey.Value,
                    SessionToken = token.Value,
                    Path = string.IsNullOrWhiteSpace(prefix.Text) ? null : prefix.Text.Trim(),
                };
            }, bucket, endpoint, accessKey, secretKey);
    }

    private async Task AddAsync()
    {
        if (_build == null || _ready?.Invoke() != true)
            return;
        var record = _build();
        record = record with { Name = string.IsNullOrWhiteSpace(_name?.Value) ? StorageStore.DefaultName(record) : _name.Value.Trim() };
        _add.IsEnabled = false;
        _back.IsEnabled = false;
        _status.Foreground = null;
        _status.Text = "测试中…";
        string? error;
        try
        {
            using var client = StorageClients.Create(record);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            error = _prepare == null ? null : await _prepare(client, timeout.Token);
            error ??= await client.TestAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            error = "连接超时";
        }
        catch (Exception e)
        {
            error = e.Message;
        }
        _back.IsEnabled = true;
        _add.IsEnabled = true;
        if (error != null)
        {
            _status.Foreground = new SolidColorBrush(Color.Parse("#E5484D"));
            _status.Text = error;
            return;
        }
        Close(record);
    }
}
