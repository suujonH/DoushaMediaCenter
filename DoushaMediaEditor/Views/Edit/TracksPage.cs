using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaEditor;

namespace DoushaMediaCenter.Views;

/// <summary>A function of the edit window for one file. Pages stay alive while hidden, so switching files loses nothing.</summary>
public interface IEditPage
{
    /// <summary>Something would be lost if the page were thrown away.</summary>
    bool HasWork { get; }

    bool Running { get; }

    /// <summary>The page is being hidden.</summary>
    void Leave();

    /// <summary>Stops all work for good.</summary>
    void Shutdown();
}

/// <summary>音视轨: untick covers, chapters and audio tracks, then 保存 drops them from the file itself (MediaTracks, no encoding).</summary>
public sealed class TracksPage : UserControl, IEditPage
{
    /// <param name="Id">Stream index, or the chapter's index.</param>
    private sealed record Item(int Id, bool IsChapter, string Title, string Detail);

    private readonly string _path;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ListBox _chapters = NewList();
    private readonly ListBox _audio = NewList();
    private readonly CheckBox _allChapters = new() { Content = "章节与封面", FontWeight = FontWeight.SemiBold, IsThreeState = false };
    private readonly CheckBox _allAudio = new() { Content = "音轨", FontWeight = FontWeight.SemiBold, IsThreeState = false };
    private readonly TextBlock _noChapters = Empty("没有章节和封面");
    private readonly TextBlock _noAudio = Empty("没有音轨");
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false };
    private readonly Button _cancel = new() { Content = "取消", Padding = new Thickness(16, 5), IsVisible = false };
    private readonly Button _save = new() { Content = "保存", Classes = { "accent" }, Padding = new Thickness(16, 5) };
    private MediaTracks? _tracks;
    private CancellationTokenSource? _run;
    private bool _closed;

    public TracksPage(string path)
    {
        _path = path;
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 0, 0, 0), Children = { _cancel, _save } };
        Grid.SetColumn(buttons, 1);
        bottom.Children.Add(new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _status, _bar } });
        bottom.Children.Add(buttons);
        var lists = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        var right = Titled(_allAudio, _audio, _noAudio);
        Grid.SetColumn(right, 1);
        lists.Children.Add(Titled(_allChapters, _chapters, _noChapters));
        lists.Children.Add(right);
        var root = new DockPanel { Margin = new Thickness(12, 8, 0, 0) };
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(lists);
        Content = root;

        foreach (var (all, list) in new[] { (_allChapters, _chapters), (_allAudio, _audio) })
        {
            list.SelectionChanged += (_, _) => Refresh();
            all.Click += (_, _) =>
            {
                if (list.SelectedItems?.Count == list.ItemCount)
                    list.UnselectAll();
                else
                    list.SelectAll();
                Refresh();
            };
        }
        _save.Click += (_, _) => _ = SaveAsync();
        _cancel.Click += (_, _) => _run?.Cancel();
        _ = LoadAsync("");
    }

    /// <summary>Why the file cannot be replaced now; null when it can.</summary>
    public Func<string?>? Blocked { get; set; }

    /// <summary>The file is about to be replaced: let go of it.</summary>
    public event Action? Replacing;

    /// <summary>A save ended; true when the file was replaced.</summary>
    public event Action<bool>? Saved;

    /// <summary>The save that runs now; completed when none does.</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    public bool Running => _run != null;

    public bool HasWork => Running || Dropped().Count > 0;

    public void Leave()
    {
    }

    public void Shutdown()
    {
        _closed = true;
        _lifetime.Cancel();
    }

    // ---- layout ----

    private static ListBox NewList()
    {
        var list = new ListBox { SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle };
        list.ItemTemplate = new FuncDataTemplate<Item>((item, _) => item == null ? null : Row(item));
        return list;
    }

    private static Control Row(Item item)
    {
        var text = new StackPanel { Children = { new TextBlock { Text = item.Title, TextTrimming = TextTrimming.CharacterEllipsis } } };
        if (item.Detail.Length > 0)
            text.Children.Add(new TextBlock { Text = item.Detail, FontSize = 11, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis });
        // Shows the row's selection; the click itself goes to the list.
        var check = new CheckBox { Content = text, IsHitTestVisible = false, Focusable = false };
        check.Bind(ToggleButton.IsCheckedProperty, new ReflectionBinding(nameof(ListBoxItem.IsSelected))
        {
            Mode = BindingMode.OneWay,
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) },
        });
        return check;
    }

    private static TextBlock Empty(string text) => new()
    {
        Text = text, Opacity = 0.6, IsVisible = false, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private static Control Titled(CheckBox title, ListBox list, TextBlock empty)
    {
        var panel = new DockPanel();
        title.Margin = new Thickness(12, 0, 0, 6);
        DockPanel.SetDock(title, Avalonia.Controls.Dock.Top);
        panel.Children.Add(title);
        panel.Children.Add(new Panel { Children = { list, empty } });
        return panel;
    }

    // ---- contents ----

    private async Task LoadAsync(string done)
    {
        _tracks = null;
        _status.Text = "正在读取";
        Refresh();
        try
        {
            var tracks = await MediaTracks.ReadAsync(_path, _lifetime.Token);
            if (_closed)
                return;
            _tracks = tracks;
            _chapters.ItemsSource = tracks.Covers.Select(c => new Item(c.StreamIndex, false, c.FileName is { } name ? $"封面 · {name}" : "封面",
                    $"{(c.Codec == "mjpeg" ? "JPEG" : c.Codec.ToUpperInvariant())} · {c.Width}×{c.Height}"))
                .Concat(tracks.Chapters.Select(c => new Item(c.Index, true, $"{Time(c.StartSeconds)}  {c.Title ?? $"章节 {c.Index + 1}"}", ""))).ToList();
            _audio.ItemsSource = tracks.Audio.Select((a, i) => new Item(a.StreamIndex, false,
                $"{i + 1}. {string.Join(" · ", new[] { a.Language is "und" ? null : a.Language, a.Title }.Where(s => !string.IsNullOrWhiteSpace(s)).DefaultIfEmpty("音轨"))}",
                $"{a.Codec.ToUpperInvariant()} · {a.Layout ?? $"{a.Channels} 声道"}{(a.IsDefault ? " · 默认" : "")}")).ToList();
            _chapters.SelectAll();
            _audio.SelectAll();
            _status.Text = done;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.Text.Json.JsonException)
        {
            Log.Error("Edit", $"读取 {Path.GetFileName(_path)} 的音视轨失败：{e.Message}");
            if (!_closed)
                _status.Text = $"读取失败：{e.Message}";
        }
        if (!_closed)
            Refresh();
    }

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}");
    }

    private static HashSet<Item> Chosen(ListBox list) => list.SelectedItems?.OfType<Item>().ToHashSet() ?? [];

    private List<Item> Dropped() => _tracks == null ? []
        : new[] { _chapters, _audio }.SelectMany(l => (l.ItemsSource?.OfType<Item>() ?? []).Except(Chosen(l))).ToList();

    private void Refresh()
    {
        foreach (var (all, list, empty) in new[] { (_allChapters, _chapters, _noChapters), (_allAudio, _audio, _noAudio) })
        {
            var chosen = list.SelectedItems?.Count ?? 0;
            all.IsChecked = chosen == 0 ? false : chosen == list.ItemCount ? true : null;
            all.IsEnabled = list.ItemCount > 0 && !Running;
            list.IsEnabled = _tracks != null && !Running;
            empty.IsVisible = _tracks != null && list.ItemCount == 0;
        }
        _bar.IsVisible = _cancel.IsVisible = Running;
        _save.IsEnabled = !Running && Dropped().Count > 0;
    }

    private async Task SaveAsync()
    {
        if (_tracks is not { } tracks || Running || Dropped() is not { Count: > 0 } dropped)
            return;
        if (Blocked?.Invoke() is { } reason)
        {
            _status.Text = reason;
            return;
        }
        var ended = new TaskCompletionSource();
        Saving = ended.Task;
        _run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _bar.Value = 0;
        _status.Text = "正在保存";
        Refresh();
        var replaced = false;
        var failure = "";
        try
        {
            var chosen = Chosen(_chapters);
            await tracks.SaveAsync(_path, chosen.Where(i => !i.IsChapter).Select(i => i.Id).ToHashSet(),
                chosen.Where(i => i.IsChapter).Select(i => i.Id).ToHashSet(), Chosen(_audio).Select(i => i.Id).ToHashSet(),
                App.Current.Settings.Value.EffectiveWorkingDirectory,
                p => Dispatcher.UIThread.Post(() =>
                {
                    if (!Running || _closed)
                        return;
                    _bar.Value = p;
                    _status.Text = $"正在保存  {p:P0}";
                }), () => Replacing?.Invoke(), _run.Token);
            replaced = true;
            Log.Info("Edit", $"已从 {_path} 删除 {dropped.Count} 项");
        }
        catch (OperationCanceledException)
        {
            failure = "已取消，原文件未改动";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Error("Edit", $"保存 {_path} 的音视轨失败：{e.Message}");
            failure = $"保存失败，原文件未改动：{e.Message}";
        }
        finally
        {
            _run.Dispose();
            _run = null;
            ended.TrySetResult();
        }
        if (_closed)
            return;
        Refresh();
        Saved?.Invoke(replaced);
        if (replaced)
            await LoadAsync($"已保存，删除了 {dropped.Count} 项");
        else
            _status.Text = failure;
    }
}
