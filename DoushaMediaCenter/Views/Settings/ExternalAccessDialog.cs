using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>外部访问 for one storage: S3 presigned URLs with their lifetime, or the Worker with its cache header.</summary>
public sealed class ExternalAccessDialog : ChromeWindow
{
    private const string DefaultCache = "public, max-age=31536000, immutable";

    private readonly ComboBox _mode = new() { MinWidth = 220 };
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
        _mode.Items.Add("S3（签名直连）");
        // A record already in Worker mode stays selectable so the setting is not lost.
        var deployed = App.Current.Pipeline.Value.Cloudflare.Worker is { IsReady: true };
        var worker = new ComboBoxItem { Content = "Worker", IsEnabled = deployed || record.AccessMode == AccessMode.Worker };
        if (!deployed)
            ToolTip.SetTip(worker, "需要先创建或更新 Worker");
        _mode.Items.Add(worker);

        _mode.SelectedIndex = record.AccessMode switch { AccessMode.Backend => 1, AccessMode.Worker => 2, _ => 0 };
        if (record.HmacTtlSeconds is > 0 and var ttl)
            _hours.Value = Math.Clamp((decimal)Math.Round(ttl / 3600.0), 1, MaxHours);
        if (!string.IsNullOrWhiteSpace(record.CacheControl))
            _cache.Text = record.CacheControl;

        _mode.SelectionChanged += (_, _) => Refresh();

        var ok = new Button { Content = "确定", Padding = new Thickness(16, 5), Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 5), IsCancel = true };
        ok.Click += (_, _) =>
        {
            var mode = _mode.SelectedIndex switch { 1 => AccessMode.Backend, 2 => AccessMode.Worker, _ => AccessMode.None };
            if (mode == AccessMode.None)
                App.Current.Storages.SetAccess(record.Id, mode, null, null, null);
            else if (mode == AccessMode.Worker)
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
                _thirdRow,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        Refresh();
    }

    private void Refresh()
    {
        var worker = _mode.SelectedIndex == 2;
        _thirdRow.IsVisible = _mode.SelectedIndex > 0;
        _hours.IsVisible = !worker;
        _cache.IsVisible = worker;
        _thirdLabel.Text = worker ? "缓存头" : "有效时间（小时）";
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
