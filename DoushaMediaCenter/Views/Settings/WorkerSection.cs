using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>Worker block at the top of 外部访问: create, update, edit the domain, delete.</summary>
public sealed class WorkerSection : UserControl
{
    private readonly StackPanel _body = new() { Spacing = 8 };
    private string? _latest;
    private bool _checked;
    private string? _error;

    public WorkerSection()
    {
        Content = new StackPanel
        {
            Spacing = 8,
            Children = { new TextBlock { Text = "Worker", FontWeight = FontWeight.SemiBold }, _body },
        };
        var deployer = App.Current.Deployer;
        void OnChanged() => Dispatcher.UIThread.Post(Rebuild);
        AttachedToVisualTree += (_, _) =>
        {
            deployer.Changed += OnChanged;
            Rebuild();
        };
        DetachedFromVisualTree += (_, _) => deployer.Changed -= OnChanged;
        Rebuild();
    }

    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#E5484D"));

    private void Rebuild()
    {
        _body.Children.Clear();
        var cf = App.Current.Pipeline.Value.Cloudflare;
        var worker = cf.Worker;
        if (worker == null)
        {
            var create = new Button { Content = "创建", Padding = new Thickness(16, 5), HorizontalAlignment = HorizontalAlignment.Left, Classes = { "accent" } };
            if (!cf.Verified)
            {
                create.IsEnabled = false;
                ToolTip.SetTip(create, "先在 Cloudflare 中设置 API Key");
            }
            create.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window owner)
                {
                    await new CreateWorkerWindow().ShowDialog<bool>(owner);
                    App.Current.SettingsChanged();
                    Rebuild();
                }
            };
            _body.Children.Add(new TextBlock { Text = "还没有 Worker", Opacity = 0.6 });
            _body.Children.Add(create);
        }
        else if (!worker.Complete)
        {
            var resume = new Button { Content = "继续部署", Padding = new Thickness(16, 5), Classes = { "accent" } };
            resume.Click += async (_, _) => await RunAsync("继续部署", (p, ct) => App.Current.Deployer.UpdateAsync(p, ct));
            _body.Children.Add(new TextBlock { Text = $"{worker.Name}（部署未完成）" });
            _body.Children.Add(Buttons(resume, DeleteButton(worker)));
        }
        else
        {
            var edit = new Button { Content = "编辑", Padding = new Thickness(16, 5) };
            edit.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window owner)
                {
                    await new EditWorkerWindow().ShowDialog<bool>(owner);
                    App.Current.SettingsChanged();
                    Rebuild();
                }
            };
            _body.Children.Add(new TextBlock { Text = worker.Name, FontSize = 22, FontWeight = FontWeight.SemiBold });
            if (worker.Url is { } url)
                _body.Children.Add(new SelectableTextBlock { Text = url });
            _body.Children.Add(new TextBlock { Text = $"版本 {worker.BackendVersion}", Opacity = 0.6, FontSize = 12 });
            var row = Buttons(edit, DeleteButton(worker));
            if (_latest != null && _latest != worker.BackendVersion)
            {
                var latest = _latest;
                var update = new Button { Content = $"更新到 {latest}", Padding = new Thickness(16, 5), Classes = { "accent" } };
                update.Click += async (_, _) => await RunAsync("更新 Worker", (p, ct) => App.Current.Deployer.UpdateAsync(p, ct));
                row.Children.Insert(0, update);
            }
            _body.Children.Add(row);
            if (!_checked)
            {
                _checked = true;
                _ = CheckLatestAsync();
            }
        }
        if (_error != null)
            _body.Children.Add(new TextBlock { Text = _error, Foreground = ErrorBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap });
    }

    private async Task CheckLatestAsync()
    {
        try
        {
            var latest = await App.Current.WorkerBundle.LatestVersionAsync(CancellationToken.None);
            if (latest == null)
                return;
            _latest = latest;
            Dispatcher.UIThread.Post(Rebuild);
        }
        catch
        {
            // The update hint is optional.
        }
    }

    private static StackPanel Buttons(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in buttons)
            row.Children.Add(button);
        return row;
    }

    private Button DeleteButton(WorkerDeployment worker)
    {
        var delete = new Button { Content = "删除", Padding = new Thickness(16, 5) };
        delete.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner)
                return;
            var ok = await new ConfirmDialog("删除 Worker",
                $"删除 Worker「{worker.Name}」？它的数据库（用户与播放记录）和网页文件也会删除。", "删除").ShowDialog<bool>(owner);
            if (ok)
                await RunAsync("删除 Worker", (p, ct) => App.Current.Deployer.DeleteAsync(p, ct));
        };
        return delete;
    }

    private async Task RunAsync(string title, Func<IProgress<string>, CancellationToken, Task> action)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
            return;
        _error = null;
        var dialog = new WorkerProgressDialog(title, action);
        await dialog.ShowDialog<bool>(owner);
        _error = dialog.Error;
        _latest = null;
        _checked = false;
        App.Current.SettingsChanged();
        Rebuild();
    }
}

/// <summary>Shows the progress lines of one long Worker operation; closes only when it has finished.</summary>
public sealed class WorkerProgressDialog : ChromeWindow
{
    private readonly TextBlock _log = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _close = new() { Content = "关闭", Padding = new Thickness(16, 5), IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Right };
    private bool _running = true;

    public string? Error { get; private set; }

    public WorkerProgressDialog(string title, Func<IProgress<string>, CancellationToken, Task> action)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _close.Click += (_, _) => Close(Error == null);
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new ScrollViewer { MaxHeight = 200, Content = _log },
                _close,
            },
        };
        Opened += async (_, _) =>
        {
            var progress = new Progress<string>(Append);
            try
            {
                await action(progress, CancellationToken.None);
            }
            catch (Exception e)
            {
                Error = e.Message;
                _log.Inlines?.Add(new Avalonia.Controls.Documents.Run("\n" + e.Message) { Foreground = new SolidColorBrush(Color.Parse("#E5484D")) });
            }
            _running = false;
            _close.IsEnabled = true;
            if (Error == null)
                Close(true);
        };
    }

    private void Append(string line)
    {
        _log.Inlines?.Add(new Avalonia.Controls.Documents.Run((_log.Inlines.Count > 0 ? "\n" : "") + line));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_running)
            e.Cancel = true;
        base.OnClosing(e);
    }
}

/// <summary>Subdomain + zone chooser shared by the create and edit windows.</summary>
internal sealed class DomainPicker
{
    private const string NoDomain = "不使用自定义域名";
    private readonly TextBox _sub = new() { PlaceholderText = "子域名，如 media", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _zone = new() { Width = 220 };
    private readonly TextBlock _preview = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hint = new() { FontSize = 12, Opacity = 0.6, IsVisible = false };
    private IReadOnlyList<CloudflareZone> _zones = [];

    public Control View { get; }

    public DomainPicker()
    {
        _zone.Items.Add(NoDomain);
        _zone.SelectedIndex = 0;
        _zone.SelectionChanged += (_, _) => Refresh();
        _sub.TextChanged += (_, _) => Refresh();
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        row.Children.Add(_sub);
        var dot = new TextBlock { Text = ".", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(dot, 1);
        row.Children.Add(dot);
        Grid.SetColumn(_zone, 2);
        row.Children.Add(_zone);
        View = new StackPanel { Spacing = 8, Children = { row, _preview, _hint } };
        Refresh();
    }

    public CloudflareZone? Zone => _zone.SelectedIndex is > 0 and var i && i - 1 < _zones.Count ? _zones[i - 1] : null;

    public string? Subdomain => string.IsNullOrWhiteSpace(_sub.Text) ? null : _sub.Text.Trim();

    /// <summary>Loads the account's zones and preselects the current domain (edit).</summary>
    public async Task LoadAsync(string? currentZoneName, string? currentHostname)
    {
        try
        {
            _zones = await App.Current.Deployer.ZonesAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            _hint.Text = e.Message;
            _hint.IsVisible = true;
            return;
        }
        foreach (var zone in _zones)
            _zone.Items.Add(zone.Name);
        if (_zones.Count == 0)
        {
            _hint.Text = "API Key 没有可用的域名";
            _hint.IsVisible = true;
        }
        if (currentZoneName != null && currentHostname != null)
        {
            var index = _zones.ToList().FindIndex(z => z.Name == currentZoneName);
            if (index >= 0)
            {
                _zone.SelectedIndex = index + 1;
                _sub.Text = currentHostname == currentZoneName ? "" : currentHostname.Substring(0, currentHostname.Length - currentZoneName.Length - 1);
            }
        }
        Refresh();
    }

    private void Refresh()
    {
        var zone = Zone;
        _sub.IsEnabled = zone != null;
        if (zone != null)
            _preview.Text = "地址：https://" + (Subdomain is { } s ? $"{s.ToLowerInvariant()}.{zone.Name}" : zone.Name);
        else
        {
            var url = App.Current.Pipeline.Value.Cloudflare.Worker?.WorkersDevUrl;
            _preview.Text = url == null ? "" : "地址：" + url;
        }
    }

    /// <summary>Applies the choice and returns an error text, or null.</summary>
    public async Task<string?> ApplyAsync(Action<string> report)
    {
        try
        {
            await App.Current.Deployer.SetDomainAsync(Zone, Subdomain, new Progress<string>(report), CancellationToken.None);
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }
}
