using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>外部访问 for one storage: who serves the media, how, and the HMAC lifetime or proxy cache header.</summary>
public sealed class ExternalAccessDialog : ChromeWindow
{
    private const string DefaultCache = "public, max-age=31536000, immutable";

    private readonly ComboBox _mode = new() { MinWidth = 220 };
    private readonly ComboBox _delivery = new() { MinWidth = 220 };
    private const int MaxHours = 168; // S3 presigned URLs live 7 days at most

    private readonly NumericUpDown _hours =
        new NumericUpDown { Minimum = 1, Maximum = MaxHours, Increment = 1, FormatString = "0", Value = 6, MinWidth = 140 }.CapWhileTyping();
    private readonly TextBox _cache = new() { Text = DefaultCache, MinWidth = 320 };
    private readonly Grid _thirdRow;
    private readonly TextBlock _thirdLabel = new() { VerticalAlignment = VerticalAlignment.Center };

    public ExternalAccessDialog(StorageRecord record)
    {
        Title = $"外部访问 · {record.Name}";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _mode.Items.Add("不提供外部访问");
        _mode.Items.Add("由 Backend");
        // A record already in Worker mode stays selectable so the setting is not lost.
        var deployed = App.Current.Pipeline.Value.Cloudflare.Worker is { Complete: true };
        var worker = new ComboBoxItem { Content = "由 Worker", IsEnabled = deployed || record.AccessMode == AccessMode.Worker };
        if (!deployed)
            ToolTip.SetTip(worker, "需要先创建 Worker");
        _mode.Items.Add(worker);
        _delivery.Items.Add("签发 HMAC");
        _delivery.Items.Add("代理转发");

        _mode.SelectedIndex = record.AccessMode switch { AccessMode.Backend => 1, AccessMode.Worker => 2, _ => 0 };
        _delivery.SelectedIndex = record.Delivery switch { Delivery.Proxy => 1, Delivery.Hmac => 0, _ => -1 };
        if (record.HmacTtlSeconds is > 0 and var ttl)
            _hours.Value = Math.Clamp((decimal)Math.Round(ttl / 3600.0), 1, MaxHours);
        if (!string.IsNullOrWhiteSpace(record.CacheControl))
            _cache.Text = record.CacheControl;

        _mode.SelectionChanged += (_, e) =>
        {
            // From "不提供" to anything else: pick HMAC for the user.
            if (_mode.SelectedIndex > 0 && _delivery.SelectedIndex < 0)
                _delivery.SelectedIndex = 0;
            Refresh();
        };
        _delivery.SelectionChanged += (_, _) => Refresh();

        var ok = new Button { Content = "确定", Padding = new Thickness(16, 5), Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 5), IsCancel = true };
        ok.Click += (_, _) =>
        {
            var mode = _mode.SelectedIndex switch { 1 => AccessMode.Backend, 2 => AccessMode.Worker, _ => AccessMode.None };
            if (mode == AccessMode.None)
                App.Current.Storages.SetAccess(record.Id, mode, null, null, null);
            else if (_delivery.SelectedIndex == 1)
                App.Current.Storages.SetAccess(record.Id, mode, Delivery.Proxy, null,
                    string.IsNullOrWhiteSpace(_cache.Text) ? DefaultCache : _cache.Text.Trim());
            else
                App.Current.Storages.SetAccess(record.Id, mode, Delivery.Hmac, (int)(_hours.Value ?? 6) * 3600, null);
            Close(true);
        };
        cancel.Click += (_, _) => Close(false);

        _thirdRow = Row(_thirdLabel, _hours, _cache);
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                Row(new TextBlock { Text = "外部访问", VerticalAlignment = VerticalAlignment.Center }, _mode),
                Row(new TextBlock { Text = "方式", VerticalAlignment = VerticalAlignment.Center }, _delivery),
                _thirdRow,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        Refresh();
    }

    private void Refresh()
    {
        var none = _mode.SelectedIndex <= 0;
        _delivery.IsEnabled = !none;
        if (none && _delivery.SelectedIndex >= 0)
        {
            _delivery.SelectedIndex = -1;
            return; // SelectionChanged calls Refresh again
        }
        var proxy = _delivery.SelectedIndex == 1;
        _thirdRow.IsVisible = !none;
        _hours.IsVisible = !proxy;
        _cache.IsVisible = proxy;
        _thirdLabel.Text = proxy ? "缓存头" : "有效时间（小时）";
    }

    private static Grid Row(Control label, params Control[] inputs)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*"), ColumnSpacing = 8 };
        grid.Children.Add(label);
        var host = new Panel();
        foreach (var input in inputs)
        {
            input.HorizontalAlignment = HorizontalAlignment.Left;
            host.Children.Add(input);
        }
        Grid.SetColumn(host, 1);
        grid.Children.Add(host);
        return grid;
    }
}
