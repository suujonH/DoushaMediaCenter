using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using LibSize = DoushaMediaCenter.Library.Size;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Files dropped on the transcode list, before they are added: each is read (hash, metadata, frame sizes), the bit rate
/// chart of the selected one shows (live while its packets are read). Below it, a 10 s test or a full measuring encode at
/// a chosen quality, CRF and CPU/GPU adds that result's per-frame bit rate and VMAF to the chart; results are kept per
/// (file, quality, CRF, CPU/GPU).
/// 确定 adds the listed files to the transcode list; closing adds nothing.
/// </summary>
public sealed class ImportWindow : ChromeWindow
{
    private static ImportWindow? _current;

    private readonly ObservableCollection<ImportRow> _rows = [];
    private readonly ListBox _list;
    private readonly BitratePanel _panel = new() { Margin = new Avalonia.Thickness(12, 0, 0, 0) };
    private static readonly Color[] Palette =
        [Color.Parse("#EF4444"), Color.Parse("#10B981"), Color.Parse("#A855F7"), Color.Parse("#F59E0B"), Color.Parse("#EC4899"), Color.Parse("#14B8A6")];

    private readonly ComboBox _quality = new() { MinWidth = 260 };
    private readonly NumericUpDown _crf = new() { Minimum = 0, Maximum = 51, Increment = 1, FormatString = "0.#", Width = 110 };
    private readonly ComboBox _encoder = new() { ItemsSource = new[] { "GPU", "CPU" }, SelectedIndex = 0, Width = 80 };
    private readonly Button _test = new() { Content = "测试 10 秒" };
    private readonly Button _full = new() { Content = "转码整片" };
    private readonly TextBlock _probeStatus = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Spacing = 2 };
    // Results drawn on the chart, and the tasks started from this window.
    private readonly HashSet<QualityKey> _drawn = [];
    private readonly List<QualityProbeTask> _probes = [];
    private bool _fillingQuality;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<ImportRow, PacketSizes?> _packets = [];
    private readonly HashSet<ImportRow> _loadingPackets = [];
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
    private ImportRow? _shown;
    private int _tick;
    private bool _closed;
    private Func<IReadOnlyList<string>, Task>? _add;

    /// <summary>
    /// Shows the import window (one per app) and appends the files not listed yet; <paramref name="add"/> gets the
    /// listed files on 确定.
    /// </summary>
    public static void Append(IReadOnlyList<string> paths, Window? owner, Func<IReadOnlyList<string>, Task> add)
    {
        var window = _current;
        if (window == null)
        {
            window = new ImportWindow();
            _current = window;
            if (owner != null)
                window.Show(owner);
            else
                window.Show();
        }
        else
        {
            window.Activate();
        }
        window._add = add;
        window.AddPaths(paths);
    }

    private ImportWindow()
    {
        Title = "导入";
        Width = 1200;
        Height = 680;
        MinWidth = 800;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list = new ListBox
        {
            ItemsSource = _rows,
            SelectionMode = SelectionMode.Single,
            Background = Brushes.Transparent,
            ItemTemplate = new FuncDataTemplate<ImportRow>((_, _) => RowView()),
        };
        _list.SelectionChanged += (_, _) =>
        {
            _shown = _list.SelectedItem as ImportRow;
            RefreshChart();
            FillQuality();
        };

        _quality.SelectionChanged += (_, _) =>
        {
            if (_fillingQuality)
                return;
            if (_quality.SelectedItem is QualityChoice q)
                _crf.Value = (decimal)q.Rung.Crf;
            ShowResults();
        };
        _test.Click += (_, _) => StartProbe(ProbeScope.Sample);
        _full.Click += (_, _) => StartProbe(ProbeScope.Full);
        ToolTip.SetTip(_test, "在片中均匀取 4 段、共 10 秒编码，测码率和 VMAF");
        ToolTip.SetTip(_full, "在本机把整个文件编码一遍，测准确的体积和 VMAF（只测量，不保留编码结果）");
        Label(_encoder, "GPU：NVENC，CRF 数值作为 CQ，快，仅供参考；CPU：与 Worker 相同的参数，慢");
        var controls = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 6,
            Children = { Label(new TextBlock { Text = "质量" }), _quality, Label(new TextBlock { Text = "CRF" }), _crf, _encoder, _test, _full },
        };
        var probe = new StackPanel
        {
            Margin = new Avalonia.Thickness(12, 10, 0, 0),
            Spacing = 6,
            Children = { controls, _probeStatus, new ScrollViewer { MaxHeight = 150, Content = _results } },
        };
        var right = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Grid.SetRow(probe, 1);
        right.Children.Add(_panel);
        right.Children.Add(probe);
        Grid.SetColumn(right, 1);

        // Delete takes a file off the list.
        _list.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Delete || _list.SelectedItem is not ImportRow row)
                return;
            e.Handled = true;
            var index = _rows.IndexOf(row);
            _rows.Remove(row);
            _list.SelectedIndex = Math.Min(index, _rows.Count - 1);
            UpdateSummary();
        };
        var tip = new TextBlock { Text = "Delete 键从列表移除", FontSize = 11, Opacity = 0.5, Margin = new Avalonia.Thickness(0, 4, 0, 0) };
        var left = new DockPanel();
        DockPanel.SetDock(tip, Avalonia.Controls.Dock.Bottom);
        left.Children.Add(tip);
        left.Children.Add(_list);

        var ok = new Button { Content = "确定", IsDefault = true, Padding = new Avalonia.Thickness(18, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Avalonia.Thickness(16, 5) };
        ok.Click += (_, _) => Confirm();
        cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, ok } };
        var bottom = new DockPanel { Margin = new Avalonia.Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_summary);

        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("340,*"), RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Avalonia.Thickness(12, 4, 12, 12),
        };
        root.Children.Add(left);
        root.Children.Add(right);
        Grid.SetRow(bottom, 1);
        Grid.SetColumnSpan(bottom, 2);
        root.Children.Add(bottom);
        Content = root;

        _panel.Placeholder = "把文件拖进来后在这里显示码率图";
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    private static Control RowView()
    {
        var name = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ImportRow.Name)));
        var detail = new TextBlock { FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
        detail.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ImportRow.DetailText)));
        var status = new TextBlock { FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ImportRow.StatusText)));
        var bar = new ProgressBar { Height = 3, Minimum = 0, Maximum = 1, Margin = new Avalonia.Thickness(0, 2, 0, 0) };
        bar.Bind(Avalonia.Controls.Primitives.RangeBase.ValueProperty, new ReflectionBinding(nameof(ImportRow.Progress)));
        bar.Bind(ProgressBar.IsIndeterminateProperty, new ReflectionBinding(nameof(ImportRow.IsIndeterminate)));
        bar.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.IsBusy)));
        return new StackPanel { Spacing = 1, Margin = new Avalonia.Thickness(2, 4), Children = { name, detail, status, bar } };
    }

    private void AddPaths(IReadOnlyList<string> paths)
    {
        ImportRow? firstNew = null;
        foreach (var path in paths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (_rows.Any(r => string.Equals(r.Path, full, StringComparison.OrdinalIgnoreCase)))
                continue;
            var row = new ImportRow(full);
            _rows.Add(row);
            firstNew ??= row;
            if (!row.Missing)
                _ = RecordAsync(row);
        }
        if (_list.SelectedItem == null && firstNew != null)
            _list.SelectedItem = firstNew;
        UpdateSummary();
    }

    /// <summary>Reads the file (hash, metadata, frame sizes) without adding it anywhere; the window follows the progress.</summary>
    private async Task RecordAsync(ImportRow row)
    {
        try
        {
            var sha = await App.Current.Files.EnsureRecordedAsync(row.Path);
            if (_closed)
                return;
            if (sha == null)
            {
                row.Unreadable = true;
                row.SetProgress(false, 0, false, "不是可读取的视频");
                UpdateSummary();
                return;
            }
            row.Sha256 ??= sha;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!_closed)
                row.SetProgress(false, 0, false, "读取失败：" + e.Message);
        }
    }

    private IReadOnlyList<string> Addable() => _rows.Where(r => !r.Missing && !r.Unreadable).Select(r => r.Path).ToList();

    private void UpdateSummary()
    {
        var count = Addable().Count;
        _summary.Text = count == 0 ? "没有可加入的视频" : $"确定后将 {count} 个视频加入转码列表";
    }

    /// <summary>Adds the listed files (those still reading are added once read) and closes.</summary>
    private void Confirm()
    {
        var paths = Addable();
        var add = _add;
        Close();
        if (paths.Count > 0 && add != null)
            _ = add(paths);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        _timer.Stop();
        if (ReferenceEquals(_current, this))
            _current = null;
    }

    private void OnTick()
    {
        if (_closed)
            return;
        _tick++;
        foreach (var row in _rows)
            Advance(row);
        // Live data changes every second; settled data is read once.
        if (_tick % 3 == 0 || (_shown != null && !_packets.ContainsKey(_shown)))
            RefreshChart();
        // Progress of running tests.
        if (_tick % 3 == 0 && _probes.Any(t => t.IsActive))
            ShowResults();
    }

    // ---- per-file state ----

    private void Advance(ImportRow row)
    {
        if (row.Missing)
            return;
        row.Group ??= App.Current.Files.Active(row.Path);
        if (row.Group != null)
            row.SeenGroup = true;
        if (row.Group is { IsActive: true } group)
        {
            row.SetProgress(true, group.Progress ?? 0, group.Progress == null, group.Message ?? "等待中");
            row.Sha256 ??= group.Sha256;
            row.Duration ??= group.Probe?.Duration;
            return;
        }
        if (row.Resolving || row.Settled)
            return;
        if (row.Sha256 == null)
        {
            row.Resolving = true;
            _ = ResolveHashAsync(row);
            if (!row.SeenGroup && row.Age > TimeSpan.FromSeconds(3))
                row.SetStatus("等待读取…");
            return;
        }
        // A cached hash can show up before the group does; wait a little for it.
        if (!row.SeenGroup && row.Age < TimeSpan.FromSeconds(3))
            return;
        row.Resolving = true;
        _ = SettleAsync(row);
    }

    private async Task ResolveHashAsync(ImportRow row)
    {
        string? sha = null;
        try
        {
            sha = await Task.Run(() => App.Current.Files.RecordedHash(row.Path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            row.SetStatus("读取失败：" + e.Message);
        }
        if (_closed)
            return;
        if (sha != null)
            row.Sha256 ??= sha;
        row.Resolving = false;
    }

    private async Task SettleAsync(ImportRow row)
    {
        var sha = row.Sha256!;
        double? duration = null;
        try
        {
            duration = await Task.Run(() => App.Current.Transcode.RecordedDuration(sha)?.TotalSeconds);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Import", $"Could not read the duration of {row.Name}: {e.Message}");
        }
        if (_closed)
            return;
        row.Duration ??= duration;
        row.Resolving = false;
        row.Settled = true;
        row.SettledAt = DateTime.UtcNow;
        row.SetProgress(false, 0, false,
            row.Group is { State: TaskState.Failed } failed ? $"读取失败：{failed.Error}" : "已读取");
        if (row == _shown)
        {
            RefreshChart();
            FillQuality();
        }
    }

    // ---- bit rate chart ----

    private void RefreshChart()
    {
        if (_closed)
            return;
        var row = _shown;
        if (row == null)
        {
            _panel.Placeholder = "把文件拖进来后在这里显示码率图";
            return;
        }
        if (row.Group is { IsActive: true } group)
        {
            var snapshot = group.LivePackets.Build();
            if (snapshot != null)
                _panel.Show(snapshot, group.Probe?.Duration, live: true);
            else
                _panel.Placeholder = group.Hash is { IsActive: true } ? "正在计算 SHA-256，随后统计帧大小" : "等待统计帧大小…";
            return;
        }
        if (row.Backfill is { IsActive: true } backfill)
        {
            if (backfill.Live.Build() is { } live)
                _panel.Show(live, row.Duration, live: true);
            else
                _panel.Placeholder = "正在统计帧大小…";
            return;
        }
        if (row is { Settled: true, Sha256: { } sha })
        {
            if (_packets.TryGetValue(row, out var data))
            {
                if (data != null)
                    _panel.Show(data);
                else
                    _panel.Placeholder = "没有帧数据";
            }
            else
            {
                _panel.Placeholder = "读取中…";
                if (_loadingPackets.Add(row))
                    _ = LoadPacketsAsync(row, sha);
            }
            return;
        }
        _panel.Placeholder = row.Missing ? "文件不存在" : "等待读取…";
    }

    private async Task LoadPacketsAsync(ImportRow row, string sha)
    {
        PacketSizes? data = null;
        try
        {
            data = await Task.Run(() => PacketSizeStore.Default.Load(sha));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Import", $"Could not read the packet sizes of {row.Name}: {e.Message}");
        }
        if (_closed)
            return;
        _loadingPackets.Remove(row);
        // Read before frame sizes were kept (the hash was known, so nothing was read again): count them now.
        if (data == null && row.Backfill == null && !row.Missing)
        {
            StartBackfill(row, sha);
            return;
        }
        _packets[row] = data;
        if (row == _shown)
            RefreshChart();
    }

    private async void StartBackfill(ImportRow row, string sha)
    {
        var task = PacketSizesTask.Start(App.Current.Tasks, sha, row.Path, row.Name);
        row.Backfill = task;
        void OnChanged(object? s, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(TrackedTask.Progress) or nameof(TrackedTask.Message))
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && task.IsActive)
                        row.SetProgress(true, task.Progress ?? 0, task.Progress == null, "统计帧大小 · " + (task.Message ?? ""));
                });
        }
        task.PropertyChanged += OnChanged;
        row.SetProgress(true, 0, true, "统计帧大小…");
        var state = await task.Completion;
        task.PropertyChanged -= OnChanged;
        if (_closed)
            return;
        _packets[row] = state == TaskState.Completed ? task.Result : null;
        row.SetProgress(false, 0, false, state switch
        {
            TaskState.Completed => "已读取",
            TaskState.Canceled => "已读取（帧统计已取消）",
            _ => $"已读取（帧统计失败：{task.Error}）",
        });
        if (row == _shown)
            RefreshChart();
    }

    // ---- quality tests ----

    private sealed record QualityChoice(TranscodePlan Plan, VideoRung Rung, string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private static T Label<T>(T control, string? tip = null) where T : Control
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        if (tip != null)
            ToolTip.SetTip(control, tip);
        return control;
    }

    /// <summary>Fills 质量 with the selected file's rungs (its job's plan, else the default preset's), highest first.</summary>
    private async void FillQuality()
    {
        var row = _shown;
        if (row is not { Settled: true, Sha256: { } sha } || row.Missing)
        {
            SetQuality(row, []);
            return;
        }
        if (row.Qualities == null)
        {
            try
            {
                row.Qualities = await Task.Run(() =>
                {
                    var service = App.Current.Transcode;
                    var json = service.Store.FindActive(sha)?.Plan ?? service.CreatePlan(sha, service.Settings.Value.FindPreset(null));
                    var plan = PlanCrf.Read(json);
                    return plan == null ? [] : (IReadOnlyList<(TranscodePlan, VideoRung)>)plan.Video
                        .OrderByDescending(r => (long)r.Width * r.Height).Select(r => (plan, r)).ToList();
                });
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                row.Qualities = [];
                _probeStatus.Text = "无法生成编码计划：" + e.Message;
            }
        }
        if (_closed || row != _shown)
            return;
        SetQuality(row, row.Qualities);
    }

    private void SetQuality(ImportRow? row, IReadOnlyList<(TranscodePlan Plan, VideoRung Rung)> qualities)
    {
        var previous = (_quality.SelectedItem as QualityChoice)?.Rung.Id;
        var choices = qualities.Select(q => new QualityChoice(q.Plan, q.Rung, QualityProbe.QualityId(q.Plan, q.Rung), QualityProbe.QualityName(q.Rung))).ToList();
        _fillingQuality = true;
        _quality.ItemsSource = choices;
        _quality.SelectedItem = choices.FirstOrDefault(c => c.Rung.Id == previous) ?? choices.FirstOrDefault();
        _fillingQuality = false;
        if (_quality.SelectedItem is QualityChoice q)
            _crf.Value = (decimal)q.Rung.Crf;
        var ready = choices.Count > 0 && row is { Duration: > 0 };
        _test.IsEnabled = _full.IsEnabled = ready;
        if (row == null)
            _probeStatus.Text = "";
        else if (!row.Settled)
            _probeStatus.Text = "读取完成后可以测试";
        else if (row.Duration is not > 0)
            _probeStatus.Text = "时长未知，无法测试";
        else if (_probeStatus.Text?.StartsWith("无法") != true)
            _probeStatus.Text = "";
        ShowResults();
    }

    private ProbeEncoder Encoder => _encoder.SelectedIndex == 1 ? ProbeEncoder.Cpu : ProbeEncoder.Gpu;

    private void StartProbe(ProbeScope scope)
    {
        if (_shown is not { Sha256: { } sha, Duration: > 0 } row || _quality.SelectedItem is not QualityChoice q || _crf.Value is not { } value)
            return;
        var key = new QualityKey(sha, q.Id, (double)value, Encoder);
        // A full measurement already answers a 10 s test of the same key.
        if (scope == ProbeScope.Sample && QualityStore.Default.Load(key) is { Scope: ProbeScope.Full })
        {
            _drawn.Add(key);
            ShowResults();
            return;
        }
        var task = QualityProbeTask.Start(App.Current.Tasks, key, row.Path, row.Name, q.Plan, q.Rung, scope, row.Duration.Value);
        if (!_probes.Contains(task))
        {
            _probes.Add(task);
            _ = FollowAsync(task);
        }
        _drawn.Add(key);
        ShowResults();
    }

    private async Task FollowAsync(QualityProbeTask task)
    {
        var state = await task.Completion;
        if (_closed)
            return;
        _probes.Remove(task);
        if (state == TaskState.Failed)
            _probeStatus.Text = $"CRF {task.Key.Crf:0.#} {Name(task.Key.Encoder)} 失败：{task.Error}";
        ShowResults();
    }

    private static string Name(ProbeEncoder encoder) => encoder == ProbeEncoder.Gpu ? "GPU" : "CPU";

    private static string Describe(QualityRecord r) =>
        $"CRF {r.Key.Crf:0.#} · {Name(r.Key.Encoder)} · {(r.Scope == ProbeScope.Full ? "整片" : "10 秒")} · "
        + $"{r.Kbps:N0} kbps{(r.Capped ? "（达上限）" : "")} · {(r.Scope == ProbeScope.Full ? "" : "约 ")}{LibSize.Format(r.EstBytes)}"
        + (r.MeanVmaf is { } v ? $" · VMAF {v:0.0}" : "");

    /// <summary>Lists the results of the selected file at the selected quality (running ones first) and draws the ticked ones.</summary>
    private void ShowResults()
    {
        _results.Children.Clear();
        var row = _shown;
        if (row?.Sha256 is not { } sha || _quality.SelectedItem is not QualityChoice q)
        {
            _panel.SetOverlays([]);
            return;
        }
        foreach (var task in _probes.Where(t => t.IsActive && t.Key.Sha256 == sha && t.Key.Quality == q.Id))
        {
            var text = new TextBlock { Opacity = 0.8 };
            text.Text = $"CRF {task.Key.Crf:0.#} · {Name(task.Key.Encoder)} · {(task.Scope == ProbeScope.Full ? "整片" : "10 秒")} · "
                        + (task.Progress is { } p ? $"{p:P0} {task.Message}" : task.Message ?? "排队中…");
            _results.Children.Add(text);
        }
        List<QualityRecord> records;
        try
        {
            records = QualityStore.Default.List(sha, q.Id).OrderBy(r => r.Key.Crf).ThenBy(r => r.Key.Encoder).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            records = [];
            _probeStatus.Text = "读取测试结果失败：" + e.Message;
        }
        var overlays = new List<ChartOverlay>();
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            var color = Palette[i % Palette.Length];
            var box = new CheckBox { IsChecked = _drawn.Contains(record.Key), Content = Describe(record), FontSize = 12 };
            box.Foreground = new SolidColorBrush(color);
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true)
                    _drawn.Add(record.Key);
                else
                    _drawn.Remove(record.Key);
                ShowResults();
            };
            _results.Children.Add(box);
            if (box.IsChecked == true)
                overlays.Add(new ChartOverlay($"CRF {record.Key.Crf:0.#} {Name(record.Key.Encoder)}", color,
                    record.Frames.Select(f => (f.Time, f.Size)).ToList(),
                    record.Frames.Where(f => !float.IsNaN(f.Vmaf)).Select(f => (f.Time, f.Vmaf)).ToList(),
                    record.Spans));
        }
        if (records.Count == 0 && _results.Children.Count == 0)
            _results.Children.Add(new TextBlock { Text = "还没有测试结果", Opacity = 0.5, FontSize = 12 });
        _panel.SetOverlays(overlays);
    }
}

/// <summary>One dropped file; all members on the UI thread.</summary>
public sealed class ImportRow : INotifyPropertyChanged
{
    private string _statusText = "";
    private string? _sha256;
    private double? _duration;
    private double _progress;
    private bool _isBusy;
    private bool _isIndeterminate;
    private MetadataGroup? _group;

    public ImportRow(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        CreatedAt = DateTime.UtcNow;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                SizeText = LibSize.Format(info.Length);
            }
            else
            {
                Missing = true;
                _statusText = "文件不存在";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SizeText = "";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }
    public string Name { get; }
    public string SizeText { get; } = "";

    public string? Sha256 { get => _sha256; internal set => _sha256 = value; }

    /// <summary>Seconds.</summary>
    public double? Duration
    {
        get => _duration;
        internal set
        {
            if (Set(ref _duration, value, nameof(DetailText)))
                Raise(nameof(Duration));
        }
    }

    public string DetailText => _duration is { } d && d > 0 ? $"{SizeText} · {BitrateMath.FormatTime(d)}" : SizeText;
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }
    public MetadataGroup? Group { get => _group; internal set => _group = value; }

    // State driven by the window.
    internal bool Missing { get; }
    internal bool Unreadable { get; set; }
    internal PacketSizesTask? Backfill { get; set; }
    internal bool SeenGroup { get; set; }
    internal bool Resolving { get; set; }
    internal bool Settled { get; set; }
    internal DateTime CreatedAt { get; }
    internal DateTime SettledAt { get; set; }
    internal TimeSpan Age => DateTime.UtcNow - CreatedAt;
    internal IReadOnlyList<(TranscodePlan Plan, VideoRung Rung)>? Qualities { get; set; }

    internal void SetStatus(string text) => StatusText = text;

    internal void SetProgress(bool busy, double progress, bool indeterminate, string status)
    {
        IsBusy = busy;
        Progress = progress;
        IsIndeterminate = indeterminate;
        StatusText = status;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
