using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 码率图 panel: the bit rate chart of the selected video's main stream and of its whole-file encodes. Files added before frame sizes were kept
/// have none; 统计 reads the whole file once (a task that goes on when another video is selected).
/// </summary>
public sealed class BitrateView : UserControl
{
    private readonly BitratePanel _panel = new();
    private readonly ProgressBar _bar = new() { Height = 4, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, MinWidth = 200 };
    private readonly TextBlock _status = new() { Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(10, 0) };
    private readonly Button _count = new() { Content = "统计", IsVisible = false };
    private readonly Button _cancel = new() { Content = "取消" };
    private readonly Grid _progressRow = new() { IsVisible = false, Margin = new Avalonia.Thickness(0, 8, 0, 0) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _sha256;
    private string _fileName = "";
    private PacketSizesTask? _task;
    /// <summary>By file: the curves unticked below the chart, until the program ends.</summary>
    private static readonly Dictionary<string, HashSet<string>> Hidden = new(StringComparer.OrdinalIgnoreCase);
    private int _curvesTurn;
    // Bumped on every new selection; older loads stop touching the view.
    private int _version;

    public BitrateView()
    {
        _progressRow.ColumnDefinitions = new ColumnDefinitions("200,*,Auto");
        Grid.SetColumn(_status, 1);
        Grid.SetColumn(_cancel, 2);
        _progressRow.Children.Add(_bar);
        _progressRow.Children.Add(_status);
        _progressRow.Children.Add(_cancel);
        _cancel.Click += (_, _) => _task?.Cancel();
        _count.Click += (_, _) => StartCount();
        _timer.Tick += (_, _) => ShowLive();

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Children = { _count } };
        var root = new DockPanel { Margin = new Avalonia.Thickness(12, 4, 12, 12) };
        DockPanel.SetDock(_progressRow, Avalonia.Controls.Dock.Bottom);
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(_progressRow);
        root.Children.Add(bottom);
        root.Children.Add(_panel);
        Content = root;
        Show(null, null);
    }

    /// <summary>Shows the chart of this file (null: nothing selected).</summary>
    public void Show(string? sha256, string? fileName)
    {
        if (sha256 != null && string.Equals(sha256, _sha256, StringComparison.OrdinalIgnoreCase))
            return;
        _sha256 = sha256;
        _fileName = fileName ?? "";
        var version = ++_version;
        Detach();
        _count.IsVisible = false;
        _panel.ShowCurves([], []);
        _panel.Show(null);
        _panel.Placeholder = "正在读取…";
        ((Control)Content!).IsVisible = sha256 != null;
        if (sha256 != null)
        {
            _ = LoadAsync(sha256, version);
            _ = LoadCurvesAsync(sha256);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        App.Current.Adoptions.Changed += OnAdoptionsChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        App.Current.Adoptions.Changed -= OnAdoptionsChanged;
    }

    /// <summary>A whole-file encode may have been added.</summary>
    private void OnAdoptionsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_sha256 is { } sha)
            _ = LoadCurvesAsync(sha);
    });

    /// <summary>The whole-file encodes of the file, best quality first.</summary>
    private async Task LoadCurvesAsync(string sha)
    {
        var turn = ++_curvesTurn;
        IReadOnlyList<ChartOverlay> curves;
        try
        {
            curves = await Task.Run(() => Curves(QualityStore.Default.List(sha)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Packets", $"Could not read the encodes of {_fileName}: {e.Message}");
            return;
        }
        if (turn != _curvesTurn || sha != _sha256)
            return;
        if (!Hidden.TryGetValue(sha, out var hidden))
            Hidden[sha] = hidden = [];
        _panel.ShowCurves(curves, hidden);
    }

    internal static IReadOnlyList<ChartOverlay> Curves(IEnumerable<QualityRecord> records)
    {
        var names = new Dictionary<string, int>();
        return records.Where(r => r.Scope == ProbeScope.Full)
            .Select(r => (Record: r, Size: QualityProbe.SizeOf(r.Key.Quality)))
            .OrderByDescending(x => x.Size.Height).ThenByDescending(x => x.Size.Codec, StringComparer.Ordinal)
            .ThenBy(x => x.Record.Key.Crf).ThenBy(x => x.Record.Key.Encoder).ThenBy(x => x.Record.Created)
            .Select((x, i) =>
            {
                var curve = ImportWindow.Overlay(x.Record, ImportWindow.Palette[i % ImportWindow.Palette.Length]);
                var name = $"{x.Size.Name} {curve.Name}";
                // The same but for the cap or the preset.
                var same = names[name] = names.GetValueOrDefault(name) + 1;
                return curve with { Name = same > 1 ? $"{name} ({same})" : name };
            }).ToList();
    }

    private bool Current(int version) => version == _version;

    private async Task LoadAsync(string sha, int version)
    {
        try
        {
            var data = await Task.Run(() => PacketSizeStore.Default.Load(sha));
            if (!Current(version))
                return;
            if (data != null)
            {
                _panel.Show(data);
                return;
            }

            if (PacketSizesTask.Find(sha) is { } running)
            {
                Attach(running, version);
                return;
            }

            var group = App.Current.Tasks.Tasks.OfType<MetadataGroup>().FirstOrDefault(g => g.IsActive && g.Sha256 == sha);
            if (group != null)
            {
                _panel.Placeholder = "正在获取元数据，完成后显示";
                await group.Completion;
                if (!Current(version))
                    return;
                data = await Task.Run(() => PacketSizeStore.Default.Load(sha));
                if (!Current(version))
                    return;
                if (data != null)
                {
                    _panel.Show(data);
                    return;
                }
            }

            _panel.Placeholder = "还没有逐帧数据";
            _count.IsVisible = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Error("Packets", $"读取 {_fileName} 的码率数据失败：{e.Message}");
            if (Current(version))
                _panel.Placeholder = $"读取失败：{e.Message}";
        }
    }

    /// <summary>Reads the whole file (local copy or local archive) for its frame sizes.</summary>
    private async void StartCount()
    {
        if (_sha256 is not { } sha)
            return;
        var version = _version;
        _count.IsVisible = false;
        var path = await Task.Run(() => App.Current.Transcode.LocateSource(sha));
        if (!Current(version))
            return;
        if (path == null)
        {
            _panel.Placeholder = "找不到本地文件或本地归档，无法统计码率";
            return;
        }
        Attach(PacketSizesTask.Start(App.Current.Tasks, sha, path, _fileName), version);
    }

    private async void Attach(PacketSizesTask task, int version)
    {
        _task = task;
        _progressRow.IsVisible = true;
        _panel.Placeholder = "正在统计帧大小…";
        task.PropertyChanged += OnTaskChanged;
        UpdateProgress();
        _timer.Start();
        var state = await task.Completion;
        if (!Current(version))
            return;
        Detach();
        if (state == TaskState.Completed && task.Result != null)
            _panel.Show(task.Result);
        else
        {
            _panel.Placeholder = state == TaskState.Canceled ? "已取消" : $"统计失败：{task.Error}";
            _count.IsVisible = true;
        }
    }

    /// <summary>Stops following the running count; the count itself goes on.</summary>
    private void Detach()
    {
        _timer.Stop();
        if (_task != null)
            _task.PropertyChanged -= OnTaskChanged;
        _task = null;
        _progressRow.IsVisible = false;
    }

    private void OnTaskChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrackedTask.Progress) or nameof(TrackedTask.Message))
            Dispatcher.UIThread.Post(UpdateProgress);
    }

    private void ShowLive()
    {
        if (_task?.Live.Build() is { } snapshot)
            _panel.Show(snapshot, axisSeconds: null, live: true);
    }

    private void UpdateProgress()
    {
        if (_task is not { } task)
            return;
        _bar.IsIndeterminate = task.Progress == null;
        _bar.Value = task.Progress ?? 0;
        _status.Text = task.Message == null ? "统计帧大小" : $"统计帧大小 · {task.Message}";
    }
}
