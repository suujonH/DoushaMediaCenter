using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaEditor;

namespace DoushaMediaCenter.Views;

/// <summary>合并: the files in the order they are joined, then 输出 asks for a path and copies them into one video (VideoMerge, no encoding).</summary>
public sealed class MergePage : UserControl
{
    private sealed class Item(string path)
    {
        public string Path { get; } = path;
        public MergeSource? Source { get; set; }
        public string? Error { get; set; }
    }

    private readonly List<Item> _items = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StackPanel _rows = new() { Spacing = 4 };
    private readonly TextBlock _empty = new()
    {
        Text = "点击左侧的文件加入合并列表", Opacity = 0.6, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false };
    private readonly Button _reveal = new() { Content = "打开所在文件夹", Padding = new Thickness(16, 5), IsVisible = false };
    private readonly Button _cancel = new() { Content = "取消", Padding = new Thickness(16, 5), IsVisible = false };
    private readonly Button _export = new() { Content = "输出…", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private CancellationTokenSource? _run;
    private bool _picking;
    private string? _output;
    private bool _closed;

    public MergePage()
    {
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 0, 0), Children = { _reveal, _cancel, _export } };
        Grid.SetColumn(buttons, 1);
        bottom.Children.Add(new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _status, _bar } });
        bottom.Children.Add(buttons);
        var root = new DockPanel { Margin = new Thickness(12, 8, 0, 0) };
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(new Panel { Children = { new ScrollViewer { Content = _rows }, _empty } });
        Content = root;
        _export.Click += (_, _) => _ = ExportAsync();
        _cancel.Click += (_, _) => _run?.Cancel();
        _reveal.Click += (_, _) =>
        {
            if (_output != null)
                EditorOutput.Reveal(_output);
        };
        Refresh();
    }

    public bool Running => _run != null;

    /// <summary>The merge that runs now; completed when none does.</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    private bool Busy => Running || _picking;

    /// <summary>Adds the file at the end; one that is in the list already stays where it is.</summary>
    public void Add(string path)
    {
        if (Busy || _closed || _items.Any(i => EditorOutput.SamePath(i.Path, path)))
            return;
        var item = new Item(path);
        _items.Add(item);
        Changed();
        _ = LoadAsync(item);
    }

    public void Remove(string path)
    {
        if (!Busy && _items.RemoveAll(i => EditorOutput.SamePath(i.Path, path)) > 0)
            Changed();
    }

    public void Shutdown()
    {
        _closed = true;
        _lifetime.Cancel();
    }

    private async Task LoadAsync(Item item)
    {
        try
        {
            item.Source = await VideoMerge.ReadAsync(item.Path, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.Text.Json.JsonException)
        {
            Log.Error("Edit", $"读取 {item.Path} 失败：{e.Message}");
            item.Error = $"读取失败：{e.Message}";
        }
        if (!_closed && _items.Contains(item))
            Changed();
    }

    private void Move(int from, int to)
    {
        (_items[from], _items[to]) = (_items[to], _items[from]);
        Changed();
    }

    /// <summary>The list is another one now: what the last output said does not apply any more.</summary>
    private void Changed()
    {
        _output = null;
        var sources = _items.Select(i => i.Source).OfType<MergeSource>().ToList();
        _status.Text = sources.Count == 0 ? "" : string.Join(" · ", new[]
        {
            $"{_items.Count} 个视频", $"总时长 {Time(sources.Sum(s => s.Duration))}", sources.Count > 1 ? VideoMerge.Notice(sources) : null,
        }.OfType<string>());
        Refresh();
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        for (var i = 0; i < _items.Count; i++)
            _rows.Children.Add(Row(i));
        _empty.IsVisible = _items.Count == 0;
        _bar.IsVisible = _cancel.IsVisible = Running;
        _reveal.IsVisible = _output != null && !Running;
        _export.IsEnabled = !Busy && _items.Count > 1 && _items.All(i => i.Source != null);
    }

    private Control Row(int index)
    {
        var item = _items[index];
        var detail = item.Error ?? (item.Source is { } s
            ? $"{s.Width}×{s.Height} · {(s.FrameRate > 0 ? string.Create(CultureInfo.InvariantCulture, $"{s.FrameRate:0.##} fps · ") : "")}{s.Video!.Codec.ToUpperInvariant()} · {Time(s.Duration)}"
            : "正在读取");
        var number = new TextBlock { Text = (index + 1).ToString(CultureInfo.InvariantCulture), Width = 28, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = Path.GetFileName(item.Path), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = detail, FontSize = 11, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Small(Material.Icons.MaterialIconKind.ArrowUp, "上移", index > 0, () => Move(index, index - 1)),
                Small(Material.Icons.MaterialIconKind.ArrowDown, "下移", index < _items.Count - 1, () => Move(index, index + 1)),
                Small(Material.Icons.MaterialIconKind.Close, "移出列表", true, () => Remove(item.Path)),
            },
        };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(buttons, 2);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Children = { number, text, buttons } };
        ToolTip.SetTip(text, item.Path);
        return new Border { Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Colors.Gray, 0.12), Child = row };
    }

    private Button Small(Material.Icons.MaterialIconKind icon, string tip, bool enabled, Action click)
    {
        var button = new Button { Content = Icons.Of(icon), Padding = new Thickness(6, 4), Background = Brushes.Transparent, Focusable = false, IsEnabled = enabled && !Busy };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}");
    }

    private async Task ExportAsync()
    {
        var sources = _items.Select(i => i.Source).OfType<MergeSource>().ToList();
        if (Busy || sources.Count != _items.Count || TopLevel.GetTopLevel(this) is not { } top)
            return;
        if (VideoMerge.Problem(sources) is { } problem)
        {
            _status.Text = problem;
            return;
        }
        var extension = VideoMerge.ExtensionFor(sources);
        string? output;
        _picking = true;
        Refresh();
        try
        {
            output = await EditorOutput.PickSaveAsAsync(top, sources[0].Path, "merged", extension);
        }
        finally
        {
            _picking = false;
            Refresh();
        }
        if (output == null || _closed)
            return;
        if (!Path.GetExtension(output).Equals(extension, StringComparison.OrdinalIgnoreCase))
        {
            output += extension;
            // The dialog only asked about the name without the extension.
            if (File.Exists(output))
            {
                _status.Text = $"文件已存在：{output}";
                return;
            }
        }

        var ended = new TaskCompletionSource();
        Saving = ended.Task;
        _run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _output = null;
        _bar.Value = 0;
        _status.Text = "正在合并";
        Refresh();
        string result;
        try
        {
            await VideoMerge.MergeAsync(sources, output, App.Current.Settings.Value.EffectiveWorkingDirectory, p => Dispatcher.UIThread.Post(() =>
            {
                if (!Running || _closed)
                    return;
                _bar.Value = p;
                _status.Text = $"正在合并  {p:P0}";
            }), _run.Token);
            _output = output;
            result = $"已输出 {output}";
            Log.Info("Edit", $"已合并 {sources.Count} 个视频到 {output}");
        }
        catch (OperationCanceledException)
        {
            result = "已取消";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Error("Edit", $"合并到 {output} 失败：{e.Message}");
            result = $"合并失败：{e.Message}";
        }
        finally
        {
            _run.Dispose();
            _run = null;
            ended.TrySetResult();
        }
        if (_closed)
            return;
        _status.Text = result;
        Refresh();
    }
}
