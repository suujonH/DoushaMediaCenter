using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Views;

/// <summary>Bit rate chart of one file's main video stream; computes the packet sizes when the library has none yet.</summary>
public sealed class BitrateWindow : ChromeWindow
{
    private static readonly Dictionary<string, BitrateWindow> OpenWindows = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _sha256;
    private readonly string _fileName;
    private readonly BitratePanel _panel = new();
    private readonly ProgressBar _bar = new() { Height = 4, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center, MinWidth = 200 };
    private readonly TextBlock _status = new() { Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(10, 0) };
    private readonly Button _cancel = new() { Content = "取消" };
    private readonly Grid _progressRow = new() { IsVisible = false, Margin = new Avalonia.Thickness(0, 8, 0, 0) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PacketSizesTask? _task;
    private bool _closed;

    /// <summary>Opens the window for this hash, or activates the one already open.</summary>
    public static void Open(string sha256, string fileName, Window? owner)
    {
        if (OpenWindows.TryGetValue(sha256, out var existing))
        {
            existing.Activate();
            return;
        }
        var window = new BitrateWindow(sha256, fileName);
        OpenWindows[sha256] = window;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }

    private BitrateWindow(string sha256, string fileName)
    {
        _sha256 = sha256;
        _fileName = fileName;
        Title = $"码率图 · {fileName}";
        Width = 1100;
        Height = 520;
        MinWidth = 600;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _progressRow.ColumnDefinitions = new ColumnDefinitions("200,*,Auto");
        Grid.SetColumn(_status, 1);
        Grid.SetColumn(_cancel, 2);
        _progressRow.Children.Add(_bar);
        _progressRow.Children.Add(_status);
        _progressRow.Children.Add(_cancel);
        _cancel.Click += (_, _) => _task?.Cancel();

        var root = new DockPanel { Margin = new Avalonia.Thickness(12, 4, 12, 12) };
        DockPanel.SetDock(_progressRow, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(_progressRow);
        root.Children.Add(_panel);
        Content = root;
        Opened += (_, _) => _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var sha = _sha256;
        try
        {
            var data = await Task.Run(() => PacketSizeStore.Default.Load(sha));
            if (_closed)
                return;
            if (data != null)
            {
                _panel.Show(data);
                return;
            }

            var group = App.Current.Tasks.Tasks.OfType<MetadataGroup>().FirstOrDefault(g => g.IsActive && g.Sha256 == sha);
            if (group != null)
            {
                _panel.Placeholder = "正在获取元数据，完成后显示";
                await group.Completion;
                if (_closed)
                    return;
                data = await Task.Run(() => PacketSizeStore.Default.Load(sha));
                if (_closed)
                    return;
                if (data != null)
                {
                    _panel.Show(data);
                    return;
                }
            }

            var path = await Task.Run(() => App.Current.Transcode.LocateSource(sha));
            if (_closed)
                return;
            if (path == null)
            {
                _panel.Placeholder = "找不到本地文件或本地归档，无法统计码率";
                return;
            }

            var task = PacketSizesTask.Start(App.Current.Tasks, sha, path, _fileName);
            _task = task;
            _progressRow.IsVisible = true;
            _panel.Placeholder = "正在统计帧大小…";
            task.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(TrackedTask.Progress) or nameof(TrackedTask.Message))
                    Dispatcher.UIThread.Post(UpdateProgress);
            };
            UpdateProgress();
            _timer.Tick += (_, _) =>
            {
                if (_closed)
                    return;
                var snapshot = task.Live.Build();
                if (snapshot != null)
                    _panel.Show(snapshot, axisSeconds: null, live: true);
                else
                    _panel.Placeholder = "正在统计帧大小…";
            };
            _timer.Start();

            var state = await task.Completion;
            _timer.Stop();
            if (_closed)
                return;
            _progressRow.IsVisible = false;
            if (state == TaskState.Completed && task.Result != null)
                _panel.Show(task.Result);
            else if (state == TaskState.Canceled)
                _panel.Placeholder = "已取消";
            else
                _panel.Placeholder = $"统计失败：{task.Error}";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Packets", $"打开 {_fileName} 的码率图失败：{e.Message}");
            if (!_closed)
                _panel.Placeholder = $"打开失败：{e.Message}";
        }
    }

    private void UpdateProgress()
    {
        if (_closed || _task is not { } task)
            return;
        _bar.IsIndeterminate = task.Progress == null;
        _bar.Value = task.Progress ?? 0;
        _status.Text = task.Message == null ? "统计帧大小" : $"统计帧大小 · {task.Message}";
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        OpenWindows.Remove(_sha256);
        _timer.Stop();
        if (_task is { IsActive: true } task)
            task.Cancel();
    }
}
