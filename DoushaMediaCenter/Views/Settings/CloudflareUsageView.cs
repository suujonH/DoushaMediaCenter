using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Cloudflare;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>Free-plan usage of the Cloudflare account, with the time of the numbers and a refresh button below.</summary>
public sealed class CloudflareUsageView : UserControl
{
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));

    private readonly CloudflareUsageService _usage;
    private readonly StackPanel _items = new() { Spacing = 6 };
    private readonly TextBlock _error = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Red };
    private readonly TextBlock _time = new() { FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refresh = new()
    {
        Padding = new Thickness(6), Background = Brushes.Transparent,
        Content = new PathIcon
        {
            Width = 14, Height = 14,
            Data = Geometry.Parse("M17.65,6.35 C16.2,4.9 14.21,4 12,4 A8,8 0 1 0 19.73,14 H17.65 A6,6 0 1 1 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 H20 V4 Z"),
        },
    };

    public CloudflareUsageView(CloudflareUsageService usage)
    {
        _usage = usage;
        ToolTip.SetTip(_refresh, "刷新");
        _refresh.Click += (_, _) => _ = _usage.RefreshAsync();
        Content = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(0, 16, 0, 0),
            Children =
            {
                new TextBlock { Text = "免费额度", FontWeight = FontWeight.SemiBold },
                _items, _error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { _time, _refresh },
                },
            },
        };
        Render();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _usage.Changed += OnChanged;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _usage.Changed -= OnChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnChanged() => Dispatcher.UIThread.Post(Render);

    private void Render()
    {
        var current = _usage.Current;
        _refresh.IsEnabled = !_usage.Busy;
        _error.Text = _usage.Error;
        _error.IsVisible = _usage.Error != null;
        _time.Text = _usage.Busy ? "获取中…" : current == null ? "尚未获取" : $"更新于 {current.FetchedAt.LocalDateTime:yyyy-MM-dd HH:mm}";
        _items.Children.Clear();
        string? product = null;
        foreach (var item in current?.Items ?? [])
        {
            if (item.Product != product)
                _items.Children.Add(new TextBlock { Text = product = item.Product, Margin = new Thickness(0, 6, 0, 0) });
            _items.Children.Add(Row(item));
        }
    }

    private static Grid Row(UsageItem item)
    {
        var share = (item.Used ?? 0) / item.Limit;
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = Math.Min(1, share), MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = Format(item), FontSize = 12, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (share >= 0.9)
        {
            bar.Foreground = Red;
            text.Foreground = Red;
        }
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*,190"), ColumnSpacing = 10 };
        row.Children.Add(new TextBlock { Text = item.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(bar, 1);
        row.Children.Add(bar);
        Grid.SetColumn(text, 2);
        row.Children.Add(text);
        return row;
    }

    /// <summary>"1,234 / 100,000" or "1.5 GB / 10 GB"; "—" for an unread number.</summary>
    internal static string Format(UsageItem item)
    {
        string One(double v) => !item.Bytes ? v.ToString("N0", CultureInfo.InvariantCulture)
            : v >= 1e9 ? (v / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + " GB"
            : v >= 1e6 ? (v / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + " MB"
            : v > 0 ? Math.Ceiling(v / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB" : "0";
        return $"{(item.Used is { } used ? One(used) : "—")} / {One(item.Limit)}";
    }
}
