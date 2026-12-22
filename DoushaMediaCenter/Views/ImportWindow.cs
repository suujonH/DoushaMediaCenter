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
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;
using LibSize = DoushaMediaCenter.Library.Size;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Files dropped on the transcode list, before they are added: each is read (hash, metadata, frame sizes), the bit rate
/// chart of the selected one shows (live while its packets are read). Below it, a test of some spans or a full measuring encode at
/// a chosen quality, CRF, frame rate and CPU/GPU adds that result's per-frame bit rate and VMAF to the chart; results are kept per
/// (file, quality, CRF, CPU/GPU; a converted frame rate is part of the quality). The list is multi-select: the context menu runs a GPU test or a full encode on all
/// selected files. Each row remembers its chosen CRF in memory only (forgotten on close); a full result can be set
/// ("设置") as the file's transcode, which is the only choice that is saved.
/// 确定 adds the listed files to the transcode list and drops the other kept encodes of files that have a setting;
/// closing adds nothing.
/// </summary>
public sealed class ImportWindow : ChromeWindow
{
    private static ImportWindow? _current;

    private readonly ObservableCollection<ImportRow> _rows = [];
    private readonly ListBox _list;
    private readonly BitratePanel _panel = new() { Margin = new Avalonia.Thickness(12, 0, 0, 0) };
    internal static readonly Color[] Palette =
        [Color.Parse("#EF4444"), Color.Parse("#10B981"), Color.Parse("#A855F7"), Color.Parse("#F59E0B"), Color.Parse("#EC4899"), Color.Parse("#14B8A6")];

    private readonly ComboBox _quality = new() { MinWidth = 130 };
    private readonly NumericUpDown _crf = new() { Minimum = 0, Maximum = 51, Increment = 1, FormatString = "0.#", Width = 100 };
    private readonly ComboBox _fps = new() { MinWidth = 90 };
    private readonly CheckBox _capped = new() { Content = "上限", MinWidth = 0 };
    private readonly NumericUpDown _cap = new()
    {
        Minimum = 100, Maximum = 200000, Increment = 100, FormatString = "0", Width = 80, ShowButtonSpinner = false, IsEnabled = false,
    };
    private readonly ComboBox _encoder = new() { ItemsSource = new[] { "GPU", "CPU" }, SelectedIndex = 0, Width = 80 };
    private readonly SplitButton _test = new() { Content = "测试" };
    private readonly MenuItem _testAll = new() { Header = "测试全部" };
    private readonly Button _full = new() { Content = "转码整片", MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
    /// <summary>Everything this window is working on, as one thin line under the list.</summary>
    private readonly ProgressBar _overall = new()
    {
        Height = 2, MinHeight = 2, MinWidth = 0, Minimum = 0, Maximum = 1, IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom,
    };
    // What the line counts: the work since the window was last idle.
    private readonly HashSet<QualityProbeTask> _batch = [];
    private readonly HashSet<ImportRow> _batchRows = [];
    private readonly TextBlock _probeStatus = new() { Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Spacing = 2 };
    // Curves unticked on the chart (the files' own ones by hash), and the tasks started from this window.
    private readonly HashSet<QualityKey> _hidden = [];
    private readonly HashSet<string> _hiddenSources = [];
    private readonly List<QualityProbeTask> _probes = [];
    private bool _fillingQuality;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<ImportRow, PacketSizes?> _packets = [];
    private readonly HashSet<ImportRow> _loadingPackets = [];
    // 片头 / 片尾 for every file of this window; never saved.
    private EdgeSkip _skip;
    private readonly TextBlock _summary = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 };
    private ImportRow? _shown;
    private int _tick;
    private bool _closed;
    private readonly Action _adoptionsChanged;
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
        Width = 1360;
        Height = 680;
        MinWidth = 800;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list = new ListBox
        {
            ItemsSource = _rows,
            SelectionMode = SelectionMode.Multiple,
            Background = Brushes.Transparent,
            ItemTemplate = new FuncDataTemplate<ImportRow>((_, _) => RowView()),
        };
        _list.SelectionChanged += (_, e) =>
        {
            // The shown file is the last one added to the selection; when it was removed, the last still selected.
            _shown = e.AddedItems.OfType<ImportRow>().LastOrDefault()
                     ?? (_shown != null && !SelectedRows().Contains(_shown) ? SelectedRows().LastOrDefault() : _shown);
            RefreshChart();
            FillQuality();
        };

        _quality.SelectionChanged += (_, _) =>
        {
            if (_fillingQuality)
                return;
            if (_several.Count > 1)
            {
                // Each at its CRF and cap for that quality, as with one file.
                if (_quality.SelectedItem is SizeLimit size)
                    SetSeveral((row, c) => ChoiceAt(row, size) is { } at ? c with { Quality = at, Crf = at.Rung.Crf, Cap = at.Rung.MaxKbps } : c);
                ShowSeveral(all: false);
                ShowResults();
                return;
            }
            if (_quality.SelectedItem is QualityChoice q)
            {
                _fillingQuality = true;
                _crf.Value = (decimal)q.Rung.Crf;
                ShowCap(_shown, q, q.Rung.MaxKbps);
                _fillingQuality = false;
            }
            RememberChoice();
            ShowResults();
        };
        _crf.ValueChanged += (_, _) =>
        {
            if (_fillingQuality)
                return;
            if (_several.Count > 1 && _crf.Value is { } crf)
                SetSeveral((_, c) => c with { Crf = (double)crf });
            RememberChoice();
        };
        _fps.SelectionChanged += (_, _) =>
        {
            if (_fillingQuality)
                return;
            if (_several.Count > 1 && _fps.SelectedItem is FrameRateOption fps)
                SetSeveral((row, c) => c with { Rate = FrameRates.For(fps, row.SourceFrameRate.Fps, row.SourceFrameRate.Variable) });
            RememberChoice();
        };
        _capped.IsCheckedChanged += (_, _) =>
        {
            _cap.IsEnabled = _capped.IsChecked == true;
            if (_fillingQuality)
                return;
            if (_several.Count > 1)
            {
                // Ticked, those without one get the one they would get alone.
                var on = _capped.IsChecked == true;
                SetSeveral((row, c) => c with { Cap = !on ? 0 : c.Cap > 0 ? c.Cap : SuggestedCap(row, c.Quality) });
                ShowSeveral(all: false);
            }
            RememberChoice();
        };
        _cap.ValueChanged += (_, _) =>
        {
            if (_fillingQuality)
                return;
            if (_several.Count > 1 && _capped.IsChecked == true && _cap.Value is { } cap)
                SetSeveral((_, c) => c with { Cap = (int)cap });
            RememberChoice();
        };
        _encoder.SelectionChanged += (_, _) => UpdateFull();
        _test.Click += (_, _) => StartProbe(ProbeScope.Sample);
        var testSettings = new MenuItem { Header = "设置…" };
        testSettings.Click += (_, _) => _ = EditTestSettingsAsync();
        _testAll.Click += (_, _) => _ = TestAllAsync(_shown is { } row ? [row] : []);
        _test.Flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, Items = { _testAll, testSettings } };
        _full.Click += (_, _) =>
        {
            if (CurrentKey() is { } key && QualityProbeTask.Find(key) is { Scope: ProbeScope.Full } task)
                task.Cancel();
            else
                StartProbe(ProbeScope.Full);
        };
        UpdateTestTip();
        Label(_encoder, "GPU：NVENC，CRF 数值作为 CQ，快，仅供参考；CPU：与转码节点相同的参数，慢");
        var controls = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 6,
            Children = { Label(new TextBlock { Text = "质量" }), _quality, Label(new TextBlock { Text = "CRF" }), _crf, Label(new TextBlock { Text = "帧率" }), _fps,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children = { Label(_capped, "限制最高码率；不勾选则只由 CRF 决定"), _cap, Label(new TextBlock { Text = "kbps" }) },
                },
                _encoder, _test, _full },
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

        // Delete takes the selected files off the list.
        _list.KeyDown += (_, e) =>
        {
            var selected = SelectedRows();
            if (e.Key != Avalonia.Input.Key.Delete || selected.Count == 0)
                return;
            e.Handled = true;
            var index = selected.Min(r => _rows.IndexOf(r));
            foreach (var row in selected)
            {
                _rows.Remove(row);
                if (row.Sha256 is { } sha)
                    _taken.Add(sha);
            }
            _list.SelectedIndex = Math.Min(index, _rows.Count - 1);
            UpdateSummary();
        };
        var testItem = new MenuItem { Header = "测试全部" };
        var fullItem = new MenuItem { Header = "转码整片…" };
        testItem.Click += (_, _) => _ = TestAllAsync(SelectedRows());
        fullItem.Click += (_, _) => _ = FullSelectedAsync();
        var cancelItem = new MenuItem { Header = "取消" };
        cancelItem.Click += (_, _) => CancelWork(SelectedRows());
        var menu = new ContextMenu { ItemsSource = new[] { testItem, fullItem, cancelItem } };
        menu.Opening += (_, _) =>
        {
            testItem.IsEnabled = fullItem.IsEnabled = SelectedRows().Any(Eligible);
            cancelItem.IsEnabled = SelectedRows().Any(r => r.Sha256 is { } sha && QualityProbeTask.ActiveOf(sha).Count > 0);
        };
        _list.ContextMenu = menu;

        _ok = new Button { Content = "确定", IsDefault = true, Padding = new Avalonia.Thickness(18, 5), Classes = { "accent" } };
        _cancel = new Button { Content = "取消", IsCancel = true, Padding = new Avalonia.Thickness(16, 5) };
        _ok.Click += (_, _) => _ = ConfirmAsync();
        _cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _cancel, _ok } };
        var bottom = new DockPanel { Margin = new Avalonia.Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_summary);

        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("500,*"), RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Avalonia.Thickness(12, 4, 12, 12),
        };
        var left = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var edges = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Avalonia.Thickness(0, 6, 0, 0),
            Children =
            {
                EdgeButton("片头", () => _skip.Intro, v => _skip = _skip with { Intro = v }),
                EdgeButton("片尾", () => _skip.Outro, v => _skip = _skip with { Outro = v }),
            },
        };
        Grid.SetRow(edges, 1);
        left.Children.Add(_list);
        left.Children.Add(_overall);
        left.Children.Add(edges);
        root.Children.Add(left);
        root.Children.Add(right);
        Grid.SetRow(bottom, 1);
        Grid.SetColumnSpan(bottom, 2);
        root.Children.Add(bottom);
        Content = root;

        _panel.Placeholder = "把文件拖进来后在这里显示码率图";
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
        _adoptionsChanged = () => Dispatcher.UIThread.Post(() =>
        {
            if (_closed)
                return;
            ShowResults();
            foreach (var row in _rows)
                _ = RefreshSettingAsync(row);
        });
        App.Current.Adoptions.Changed += _adoptionsChanged;
    }

    private Button _ok = null!;
    private Button _cancel = null!;
    private bool _confirming;
    /// <summary>Adoptions started from this window and not finished yet; 确定 waits for them.</summary>
    private readonly List<Task> _adopting = [];
    private readonly HashSet<string> _adoptingShas = [];

    /// <summary>A button showing a length ("片头 1:30"); a click opens a box to type it in.</summary>
    private Button EdgeButton(string name, Func<double> get, Action<double> set)
    {
        var box = new TextBox { Width = 110, PlaceholderText = "2 或 1:30" };
        var flyout = new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            Content = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = $"{name}时长（分钟，或 分:秒）", FontSize = 12 }, box } },
        };
        var button = new Button { Flyout = flyout, Padding = new Avalonia.Thickness(10, 4) };
        ToolTip.SetTip(button, $"显示的码率和 VMAF 不含{name}，对列表中的全部文件生效；测试数据和大小不变");
        Show();
        flyout.Opened += (_, _) =>
        {
            box.Text = BitrateMath.FormatTime(get());
            box.Focus();
            box.SelectAll();
        };
        flyout.Closed += (_, _) =>
        {
            // Nothing or something unreadable: empty means 0, anything else keeps the old value.
            var value = string.IsNullOrWhiteSpace(box.Text) ? 0 : EdgeSkip.ParseLength(box.Text) ?? get();
            if (Math.Abs(value - get()) < 0.001)
                return;
            set(value);
            Show();
            // The task list shows the numbers of these files' tests too.
            var files = _rows.Select(r => r.Sha256).ToHashSet();
            foreach (var task in App.Current.Tasks.Tasks.OfType<QualityProbeTask>().Where(t => files.Contains(t.Key.Sha256)))
                task.Skip = _skip;
            foreach (var row in _rows)
            {
                _ = RefreshSettingAsync(row);
                _ = RefreshSourceAsync(row);
            }
            RefreshChart();
            ShowResults();
        };
        // Enter and Esc belong to the box, not to the window's 确定 and 取消.
        box.KeyDown += (_, e) =>
        {
            if (e.Key is not (Avalonia.Input.Key.Enter or Avalonia.Input.Key.Escape))
                return;
            if (e.Key == Avalonia.Input.Key.Escape)
                box.Text = BitrateMath.FormatTime(get());
            e.Handled = true;
            flyout.Hide();
        };
        return button;

        void Show() => button.Content = $"{name} {BitrateMath.FormatTime(get())}";
    }

    private Control RowView()
    {
        var name = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ImportRow.Name)));
        name.Bind(ToolTip.TipProperty, new ReflectionBinding(nameof(ImportRow.Name)));
        var status = new TextBlock { FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
        status.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(ImportRow.StatusText)));
        status.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.HasStatus)));
        var bar = new ProgressBar { Height = 3, Minimum = 0, Maximum = 1, Margin = new Avalonia.Thickness(0, 2, 0, 0) };
        bar.Bind(Avalonia.Controls.Primitives.RangeBase.ValueProperty, new ReflectionBinding(nameof(ImportRow.Progress)));
        bar.Bind(ProgressBar.IsIndeterminateProperty, new ReflectionBinding(nameof(ImportRow.IsIndeterminate)));
        bar.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.IsBusy)));
        // Every quality the file can have, the set one on its own line, and under them what the set encode measured; a click on that jumps to its
        // quality and CRF. Test results stay out of the list.
        var tags = new ItemsControl
        {
            Margin = new Avalonia.Thickness(0, 4, 0, 2), ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = 4 }),
            ItemTemplate = new FuncDataTemplate<IReadOnlyList<RowTag>>((line, _) =>
            {
                var panel = new WrapPanel { ItemSpacing = 4, LineSpacing = 4 };
                foreach (var tag in line ?? [])
                    panel.Children.Add(LibraryPanel.QualityTag(tag.Text, tag.Gpu switch { null => LibraryPanel.LocalBrush, true => LibraryPanel.GpuBrush, _ => LibraryPanel.CpuBrush }));
                return panel;
            }),
        };
        tags.Bind(ItemsControl.ItemsSourceProperty, new ReflectionBinding(nameof(ImportRow.Tags)));
        var result = new Button
        {
            Background = Brushes.Transparent, BorderThickness = new Avalonia.Thickness(0), Padding = new Avalonia.Thickness(0),
            FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#3B82F6")),
        };
        result.Bind(ContentControl.ContentProperty, new ReflectionBinding(nameof(ImportRow.ResultText)));
        result.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.HasResult)));
        result.Click += (_, _) =>
        {
            if (result.DataContext is not ImportRow { Setting: { } setting } row)
                return;
            row.ChosenQuality = setting.Quality;
            row.ChosenCrf = setting.Crf;
            _list.SelectedItems?.Clear();
            _list.SelectedItem = row;
            if (row == _shown)
                FillQuality();
        };
        ToolTip.SetTip(result, "码率：每秒码率的中位数（平均码率）");
        var facts = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,92"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto"), ColumnSpacing = 6, RowSpacing = 1,
            Margin = new Avalonia.Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top,
        };
        (string Title, string Property, string Tip)[] lines =
        [
            ("大小", nameof(ImportRow.SizeText), "文件大小"), ("时长", nameof(ImportRow.DurationText), "时长"),
            ("帧率", nameof(ImportRow.FrameRateText), "源帧率"), ("平均", nameof(ImportRow.AverageText), "源平均码率（不含片头片尾）"),
            ("中位", nameof(ImportRow.MedianText), "源每秒码率的中位数（不含片头片尾）"),
        ];
        for (var i = 0; i < lines.Length; i++)
        {
            var title = new TextBlock { Text = lines[i].Title + ":", FontSize = 12, Opacity = 0.7 };
            var value = new TextBlock { FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
            value.Bind(TextBlock.TextProperty, new ReflectionBinding(lines[i].Property));
            foreach (var (text, column) in new[] { (title, 0), (value, 1) })
            {
                ToolTip.SetTip(text, lines[i].Tip);
                Grid.SetRow(text, i);
                Grid.SetColumn(text, column);
                facts.Children.Add(text);
            }
        }
        Grid.SetColumn(facts, 1);
        var spinner = new BusyIcon { Margin = new Avalonia.Thickness(8, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        spinner.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.IsWorking)));
        Grid.SetColumn(spinner, 2);
        // Takes the spinner's place once an encode is set.
        var done = Icons.Of(Material.Icons.MaterialIconKind.Check, 20, new SolidColorBrush(Color.Parse("#22A55B")));
        done.IsHitTestVisible = false;
        done.Margin = new Avalonia.Thickness(6, 0, 0, 0);
        done.VerticalAlignment = VerticalAlignment.Center;
        done.Bind(Avalonia.Visual.IsVisibleProperty, new ReflectionBinding(nameof(ImportRow.IsDone)));
        Grid.SetColumn(done, 2);
        var left = new StackPanel { Spacing = 1, Children = { name, tags, result, status, bar } };
        return new Grid
        {
            // The sign keeps its place, so that the facts stand in line.
            ColumnDefinitions = new ColumnDefinitions("*,Auto,26"), Margin = new Avalonia.Thickness(2, 4), Children = { left, facts, spinner, done },
        };
    }

    private IReadOnlyList<ImportRow> SelectedRows() => _list.SelectedItems?.OfType<ImportRow>().ToList() ?? [];

    private static bool Eligible(ImportRow r) => r is { Settled: true, Duration: > 0, Sha256: not null, Missing: false };

    /// <summary>"4,800 (5,176) kbps": the median per second, then the average; only the average without a median.</summary>
    internal static string RateText(double? median, double average) =>
        median is { } m ? $"{m:N0} ({average:N0}) kbps" : $"{average:N0} kbps";

    /// <summary>The source's median and average bit rate in the list without 片头 and 片尾, from its packet sizes; the recorded average when they are 0.</summary>
    private async Task RefreshSourceAsync(ImportRow row)
    {
        if (row is not { Settled: true, Sha256: { } sha, Duration: > 0 and var duration })
            return;
        var turn = ++row.SourceTurn;
        double? median = null, kbps = null, main = null;
        var variable = row.SourceFrameRate.Variable;
        var filtered = _skip.Skipped(duration).Count > 0;
        var (start, end) = _skip.Window(duration);
        var known = _packets.GetValueOrDefault(row);
        try
        {
            (median, kbps, main) = await Task.Run(() =>
            {
                if ((known ?? PacketSizeStore.Default.Load(sha)) is not { Samples.Length: > 0 } data)
                    return ((double?)null, (double?)null, (double?)null);
                return (BitrateMath.MedianKbps(data.Samples.Select(s => (s.PtsMs / 1000.0, (long)s.Size)), start, Math.Min(end, data.DurationSeconds)),
                    filtered ? BitrateMath.Summarize(BitrateMath.Cut(data, start, end)).AverageKbps : null,
                    variable ? BitrateMath.MainFrameRate(data.Samples.Select(s => s.PtsMs).ToList()) : null);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning("Import", $"Could not read the packet sizes of {row.Name}: {e.Message}");
        }
        if (_closed || turn != row.SourceTurn)
            return;
        row.FilteredKbps = kbps is > 0 ? kbps : null;
        row.MedianKbps = median;
        // Variable by the letter only: a few frames of another rate do not make it so for the user.
        if (main != null)
        {
            row.SourceFrameRate = (main, false);
            if (row == _shown || _several.Contains(row))
                FillQuality();
        }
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
            var row = new ImportRow(full, App.Current.Transcode.FileNameOf(full));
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
        _summary.Text = Addable().Count == 0 ? "没有可加入的视频" : "";
    }

    /// <summary>Adds the listed files (those still reading are added once read) and closes.</summary>
    private async Task ConfirmAsync()
    {
        if (_confirming)
            return;
        _confirming = true;
        var paths = Addable();
        var add = _add;
        // Files with a setting keep only the set encode; the others lose nothing.
        var shas = _rows.Select(r => r.Sha256).OfType<string>().Distinct().ToList();
        if (_adopting.Count > 0)
        {
            // A just-chosen encode must be recorded before the others are dropped.
            _ok.IsEnabled = _cancel.IsEnabled = false;
            _summary.Text = "正在保存设置…";
            try
            {
                await Task.WhenAll(_adopting.ToArray());
            }
            catch (Exception)
            {
                // Each adoption reports its own failure.
            }
        }
        Close();
        if (shas.Count > 0)
            _ = Task.Run(() => App.Current.Adoptions.DropOtherEncodes(shas));
        if (paths.Count > 0 && add != null)
            _ = add(paths);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        App.Current.Adoptions.Changed -= _adoptionsChanged;
        _timer.Stop();
        if (ReferenceEquals(_current, this))
            _current = null;
        if (_byUser)
            DropTried();
    }

    // Files taken off the list.
    private readonly HashSet<string> _taken = [];
    private bool _byUser;

    /// <summary>Whether the open import window lists the file. Any thread.</summary>
    internal static bool Lists(string sha256) =>
        Dispatcher.UIThread.Invoke(() => _current?._rows.Any(r => r.Sha256 == sha256) == true);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // When the program ends, what was encoded is there again the next time.
        _byUser = !e.Cancel && e.CloseReason == WindowCloseReason.WindowClosing;
    }

    /// <summary>Encodes that were only tried go once the window is closed; what was measured stays.</summary>
    private void DropTried()
    {
        var listed = _rows.Select(r => r.Sha256).OfType<string>().ToHashSet();
        // 确定 adds the listed ones; a 设置 that is still being saved needs its encode.
        var files = (_confirming ? _taken.Except(listed) : _taken.Union(listed)).Except(_adoptingShas).ToList();
        _ = Task.Run(() => files.ForEach(App.Current.Adoptions.DropUnused));
    }

    private void OnTick()
    {
        if (_closed)
            return;
        _tick++;
        foreach (var row in _rows.ToList())
        {
            Advance(row);
            // Packaging and uploading a set encode go on in the background and do not count.
            row.IsWorking = row.IsBusy
                            || (row.Sha256 is { } sha && (_adoptingShas.Contains(sha) || QualityProbeTask.IsRunning(sha)));
        }
        UpdateOverall();
        // Live data changes every second; settled data is read once.
        if (_tick % 3 == 0 || (_shown != null && !_packets.ContainsKey(_shown)))
            RefreshChart();
        // Progress of running tests.
        if (_tick % 3 == 0 && _probes.Any(t => t.IsActive))
            ShowResults();
    }

    private void UpdateOverall()
    {
        _batch.UnionWith(_probes.Where(t => t.IsActive));
        _batchRows.UnionWith(_rows.Where(r => r.IsBusy));
        _batchRows.IntersectWith(_rows);
        _overall.IsVisible = _batch.Any(t => t.IsActive) || _batchRows.Any(r => r.IsBusy);
        if (!_overall.IsVisible)
        {
            _batch.Clear();
            _batchRows.Clear();
            return;
        }
        // Reading a file counts like encoding a minute of it.
        const double reading = 60;
        var total = _batch.Sum(t => t.Weight) + reading * _batchRows.Count;
        var done = _batch.Sum(t => t.Weight * (t.IsActive ? t.Progress ?? 0 : 1)) + _batchRows.Sum(r => reading * (r.IsBusy ? r.Progress : 1));
        _overall.Value = done / total;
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
        long? bitRate = null;
        (double? Fps, bool Variable) rate = default;
        try
        {
            (duration, bitRate, rate) = await Task.Run(() =>
            {
                var service = App.Current.Transcode;
                return (service.RecordedDuration(sha)?.TotalSeconds, service.RecordedBitRate(sha), service.RecordedFrameRate(sha));
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Import", $"Could not read the duration of {row.Name}: {e.Message}");
        }
        if (_closed)
            return;
        // The same file from another place is the same entry.
        if (_rows.FirstOrDefault(r => r != row && r.Settled && r.Sha256 == sha) is { } same)
        {
            var selected = SelectedRows().Contains(row);
            _rows.Remove(row);
            if (selected)
                _list.SelectedItem = same;
            UpdateSummary();
            return;
        }
        row.Duration ??= duration;
        row.SourceBitRate = bitRate;
        row.SourceFrameRate = rate;
        row.Resolving = false;
        row.Settled = true;
        row.SettledAt = DateTime.UtcNow;
        row.SetProgress(false, 0, false,
            row.Group is { State: TaskState.Failed } failed ? $"读取失败：{failed.Error}" : "");
        _ = RefreshSettingAsync(row);
        _ = RefreshTagsAsync(row);
        _ = RefreshSourceAsync(row);
        if (row == _shown)
            RefreshChart();
        if (row == _shown || SelectedRows().Contains(row))
            FillQuality();
    }

    /// <summary>Reads the file's saved setting and the bit rate and size of its encode, for the list.</summary>
    private async Task RefreshSettingAsync(ImportRow row)
    {
        if (row is not { Settled: true, Sha256: { } sha })
            return;
        var turn = ++row.SettingTurn;
        var current = row.Setting;
        var skip = _skip;
        RowSetting? setting;
        try
        {
            setting = await Task.Run(() =>
            {
                if (App.Current.Adoptions.Store.Get(sha) is not { State: not AdoptionState.Failed } a)
                    return null;
                if (current?.Id == a.Id && current.Skip == skip)
                    return current;
                var record = QualityStore.Default.Load(new QualityKey(sha, a.Quality, a.Crf, a.Encoder));
                return new RowSetting(a.Id, a.Quality, a.Crf, a.Encoder == ProbeEncoder.Gpu, RowSetting.Describe(record, skip), skip);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Import", $"Could not read the setting of {row.Name}: {e.Message}");
            return;
        }
        // A newer read is on its way.
        if (_closed || turn != row.SettingTurn)
            return;
        row.Setting = setting;
    }

    private async Task RefreshTagsAsync(ImportRow row)
    {
        await LoadQualitiesAsync(row);
        if (!_closed)
            row.RefreshTags();
    }

    // ---- bit rate chart ----

    private void RefreshChart()
    {
        if (_closed)
            return;
        var row = _shown;
        _panel.SetSkip(_skip, row?.Duration ?? 0);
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
        _ = RefreshSourceAsync(row);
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
            TaskState.Completed => "",
            TaskState.Canceled => "帧统计已取消",
            _ => $"帧统计失败：{task.Error}",
        });
        _ = RefreshSourceAsync(row);
        if (row == _shown)
            RefreshChart();
    }

    // ---- quality tests ----

    private sealed record QualityChoice(TranscodePlan Plan, VideoRung Rung, string Id, string Name)
    {
        public override string ToString() => Name;

        /// <summary><see cref="Id"/> without cap and frame rate, which are chosen apart from the quality.</summary>
        public string Base { get; } = BaseOf(Id);

        /// <summary>The same quality at another frame rate (null keeps the source's) and cap (0: none).</summary>
        public QualityChoice At(double? fps, int maxKbps)
        {
            var rung = Rung with { Fps = fps, MaxKbps = maxKbps };
            return this with { Rung = rung, Id = QualityProbe.QualityId(Plan, rung) };
        }
    }

    private static string BaseOf(string qualityId) => QualityProbe.Split(qualityId).Quality;

    /// <summary>What a file is to be encoded with.</summary>
    /// <param name="Quality">As in its plan: without the frame rate and cap chosen.</param>
    private sealed record RowChoice(QualityChoice Quality, double Crf, int Cap, FrameRateOption Rate)
    {
        public QualityChoice Full => Quality.At(Rate.Fps, Cap);

        public SizeLimit Size => new(TranscodePlanner.Box(Quality.Rung), Quality.Rung.Codec);
    }

    /// <summary>The selected files whose options are shown at the bottom and changed together; empty with one file.</summary>
    private IReadOnlyList<ImportRow> _several = [];

    /// <summary>What was chosen for the file, else what its plan has. Null until its qualities are loaded, and without any.</summary>
    /// <param name="previous">Rung to open with when nothing was chosen.</param>
    private static RowChoice? ChoiceOf(ImportRow row, string? previous = null)
    {
        if (row.Qualities is not { Count: > 0 } list)
            return null;
        var (wanted, cap, fps) = row.ChosenQuality is { } quality ? QualityProbe.Split(quality) : (null, 0, null);
        var choices = list.Select(ToChoice).ToList();
        var chosen = wanted == null ? null : choices.FirstOrDefault(c => c.Base == wanted);
        var q = chosen ?? choices.FirstOrDefault(c => c.Rung.Id == previous) ?? choices[0];
        // The row's chosen CRF and cap apply to its chosen quality only.
        return new RowChoice(q, chosen != null && row.ChosenCrf is { } crf ? crf : q.Rung.Crf, chosen != null ? cap : q.Rung.MaxKbps, RateOf(row, fps));
    }

    private static QualityChoice ToChoice((TranscodePlan Plan, VideoRung Rung) q) =>
        new(q.Plan, q.Rung, QualityProbe.QualityId(q.Plan, q.Rung), QualityProbe.QualityName(q.Rung));

    /// <summary>动态 and the source's own rate are the same encode: which of them was picked is only known in the row.</summary>
    private static FrameRateOption RateOf(ImportRow row, double? fps)
    {
        var rates = RatesOf(row);
        return rates.FirstOrDefault(r => r.Fps == fps && (fps != null || r == row.ChosenRate)) ?? FrameRates.DefaultOf(rates);
    }

    private static QualityChoice? ChoiceAt(ImportRow row, SizeLimit limit) =>
        row.Qualities is { Count: > 0 } list && TranscodePlanner.AtMost(list.Select(x => x.Rung).ToList(), limit.Box, limit.Codec) is { } rung
            ? ToChoice((list[0].Plan, rung)) : null;

    private void SetSeveral(Func<ImportRow, RowChoice, RowChoice> change)
    {
        foreach (var row in _several)
            if (ChoiceOf(row) is { } c)
            {
                var now = change(row, c);
                (row.ChosenQuality, row.ChosenCrf, row.ChosenRate) = (now.Full.Id, now.Crf, now.Rate);
            }
    }

    /// <summary>What the selected files have in common; an option that differs is blank.</summary>
    /// <param name="all">False: only CRF and cap, which follow the other options.</param>
    private void ShowSeveral(bool all = true)
    {
        var choices = _several.Select(r => (Row: r, Choice: ChoiceOf(r))).Where(c => c.Choice != null).Select(c => (c.Row, Choice: c.Choice!)).ToList();
        _fillingQuality = true;
        if (all)
        {
            _quality.ItemsSource = _several.SelectMany(r => r.Qualities ?? []).Select(q => new SizeLimit(TranscodePlanner.Box(q.Rung), q.Rung.Codec)).Distinct()
                .OrderByDescending(s => s.Box).ThenByDescending(s => s.Codec, StringComparer.Ordinal).ToList();
            _quality.SelectedItem = Shared.Of(choices.Select(c => c.Choice.Size));
            var rates = Shared.Of(_several.Select(r => string.Join('|', RatesOf(r)))) != null ? RatesOf(_several[0]) : FrameRates.Several;
            _fps.ItemsSource = rates;
            var rate = Shared.Of(choices.Select(c => c.Choice.Rate.Name));
            _fps.SelectedItem = rates.FirstOrDefault(r => r.Name == rate);
        }
        _crf.Value = (decimal?)Shared.OfValues(choices.Select(c => c.Choice.Crf));
        _capped.IsChecked = Shared.OfValues(choices.Select(c => c.Choice.Cap > 0));
        _cap.Value = _capped.IsChecked == null ? null
            : Shared.OfValues(choices.Select(c => c.Choice.Cap > 0 ? c.Choice.Cap : SuggestedCap(c.Row, c.Choice.Quality)));
        _fillingQuality = false;
    }

    /// <summary>The quality of the shown file, without frame rate and cap.</summary>
    private QualityChoice? ShownQuality => _several.Count > 1 ? _shown is { } row ? ChoiceOf(row)?.Quality : null : _quality.SelectedItem as QualityChoice;

    private double? ShownCrf => _several.Count > 1 ? _shown is { } row ? ChoiceOf(row)?.Crf : null : (double?)_crf.Value;

    /// <summary>The quality of the shown file at its frame rate and cap; null while the cap is ticked but empty.</summary>
    private QualityChoice? Selected => _several.Count > 1 ? _shown is { } row ? ChoiceOf(row)?.Full : null :
        _quality.SelectedItem is QualityChoice q && (_capped.IsChecked == true ? (int?)_cap.Value : 0) is { } cap
            ? q.At((_fps.SelectedItem as FrameRateOption)?.Fps, cap) : null;

    /// <summary>Unticked, the box still shows the cap that ticking it brings.</summary>
    private void ShowCap(ImportRow? row, QualityChoice q, int maxKbps)
    {
        _capped.IsChecked = maxKbps > 0;
        _cap.Value = maxKbps > 0 ? maxKbps : SuggestedCap(row, q);
    }

    private static int SuggestedCap(ImportRow? row, QualityChoice q) => PresetCap(row, q) is > 0 and var preset ? preset : 6000;

    private static int PresetCap(ImportRow? row, QualityChoice q) =>
        q.Rung.MaxKbps > 0 ? q.Rung.MaxKbps : row?.PresetCaps.GetValueOrDefault(q.Rung.Id) ?? 0;

    /// <summary>The cap chosen for this file at this quality, else the one of its plan.</summary>
    private static int CapOf(ImportRow row, QualityChoice q) =>
        row.ChosenQuality is { } chosen && QualityProbe.Split(chosen) is var c && c.Quality == q.Base ? c.MaxKbps : q.Rung.MaxKbps;

    /// <summary>Where the text of a check box begins (its template: a 20 wide box, then the padding).</summary>
    private static readonly Avalonia.Thickness BesideBox = new(28, 8, 0, 7);

    private static T Label<T>(T control, string? tip = null) where T : Control
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        if (tip != null)
            ToolTip.SetTip(control, tip);
        return control;
    }

    /// <summary>The file's rungs (its job's plan, else the default preset's), highest first; cached on the row, empty on failure.</summary>
    private async Task<IReadOnlyList<(TranscodePlan Plan, VideoRung Rung)>> LoadQualitiesAsync(ImportRow row)
    {
        if (row.Qualities != null)
            return row.Qualities;
        if (row.Sha256 is not { } sha)
            return [];
        try
        {
            (row.Qualities, var last, row.PresetCaps) = await Task.Run<(IReadOnlyList<(TranscodePlan, VideoRung)>, (string Quality, double Crf)?, Dictionary<string, int>)>(() =>
            {
                var service = App.Current.Transcode;
                var preset = service.CreatePlan(sha, service.Settings.Value.FindPreset(null));
                var plan = PlanCrf.Read(service.Store.FindActive(sha)?.Plan ?? preset);
                if (plan == null)
                    return ([], null, []);
                var setting = App.Current.Adoptions.Store.Get(sha);
                // The frame rate and the cap are chosen apart from the quality.
                var rungs = plan.Video.Select(r => r with { Fps = null }).ToList();
                var own = setting == null ? null : setting.Rung with { Fps = null };
                // The preset may have changed since; what the file was made with can still be chosen.
                if (own != null && rungs.All(r => BaseOf(QualityProbe.QualityId(plan, r)) != BaseOf(QualityProbe.QualityId(plan, own)))
                    && QualityProbe.QualityId(plan, setting!.Rung) == setting.Quality)
                    rungs.Add(own);
                return (rungs.OrderByDescending(r => (long)r.Width * r.Height).Select(r => (plan, r)).ToList(),
                    AdoptionService.LastChoice(setting, QualityStore.Default.List(sha)),
                    PlanCrf.Read(preset)?.Video.ToDictionary(v => v.Id, v => v.MaxKbps) ?? []);
            });
            // Opens where the file was left, so its results show at once.
            if (row.ChosenQuality == null && last is { } choice
                && row.Qualities.Any(q => BaseOf(QualityProbe.QualityId(q.Plan, q.Rung)) == BaseOf(choice.Quality)))
                (row.ChosenQuality, row.ChosenCrf) = (choice.Quality, choice.Crf);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            row.Qualities = [];
            if (!_closed && row == _shown)
                _probeStatus.Text = "无法生成编码计划：" + e.Message;
        }
        return row.Qualities;
    }

    private int _fillTurn;

    /// <summary>Shows the options of the selected file, or what those of several have in common.</summary>
    private async void FillQuality()
    {
        var turn = ++_fillTurn;
        var row = _shown;
        var several = SelectedRows().Where(Eligible).ToList();
        if (several.Count > 1)
        {
            foreach (var one in several)
                await LoadQualitiesAsync(one);
            if (_closed || turn != _fillTurn)
                return;
            several.RemoveAll(r => r.Qualities is not { Count: > 0 });
            if (several.Count > 1)
            {
                _several = several;
                ShowSeveral();
                ShowReady(row, Selected != null);
                return;
            }
        }
        if (row is not { Settled: true, Sha256: not null } || row.Missing)
        {
            SetQuality(row, []);
            return;
        }
        var qualities = await LoadQualitiesAsync(row);
        if (_closed || turn != _fillTurn)
            return;
        SetQuality(row, qualities);
    }

    private void SetQuality(ImportRow? row, IReadOnlyList<(TranscodePlan Plan, VideoRung Rung)> qualities)
    {
        _several = [];
        var previous = (_quality.SelectedItem as QualityChoice)?.Rung.Id;
        var choices = qualities.Select(ToChoice).ToList();
        var choice = row != null && choices.Count > 0 ? ChoiceOf(row, previous) : null;
        _fillingQuality = true;
        _quality.ItemsSource = choices;
        _quality.SelectedItem = choices.FirstOrDefault(c => c.Id == choice?.Quality.Id);
        if (choice != null)
        {
            _crf.Value = (decimal)choice.Crf;
            ShowCap(row, choice.Quality, choice.Cap);
        }
        var rates = row is { Settled: true } ? RatesOf(row) : [];
        _fps.ItemsSource = rates;
        _fps.SelectedItem = choice?.Rate ?? (rates.Count > 0 ? FrameRates.DefaultOf(rates) : null);
        _fillingQuality = false;
        ShowReady(row, choices.Count > 0 && row is { Duration: > 0 });
    }

    private void ShowReady(ImportRow? row, bool ready)
    {
        _test.IsEnabled = ready;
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

    private static IReadOnlyList<FrameRateOption> RatesOf(ImportRow row) =>
        FrameRates.Of(row.SourceFrameRate.Fps, row.SourceFrameRate.Variable);

    private ProbeEncoder Encoder => _encoder.SelectedIndex == 1 ? ProbeEncoder.Cpu : ProbeEncoder.Gpu;

    private QualityKey? CurrentKey() =>
        _shown is { Sha256: { } sha } && Selected is { } q && ShownCrf is { } v
            ? new QualityKey(sha, q.Id, v, Encoder)
            : null;

    /// <summary>Remembers the bottom quality, frame rate, cap and CRF as the shown file's choice (memory only); see <see cref="SetSeveral"/> for more than one.</summary>
    private void RememberChoice()
    {
        if (_several.Count < 2 && _shown is { } row && Selected is { } q && _crf.Value is { } v)
        {
            row.ChosenRate = _fps.SelectedItem as FrameRateOption;
            row.ChosenQuality = q.Id;
            row.ChosenCrf = (double)v;
        }
        UpdateFull();
    }

    /// <summary>The full-encode button cancels while the current key is queued or running, and is off once it has a full result.</summary>
    private void UpdateFull()
    {
        var key = CurrentKey();
        var ready = key != null && _shown is { Duration: > 0, Missing: false };
        var done = false;
        if (key != null)
        {
            try
            {
                done = QualityStore.Default.HasFull(key) && (QualityStore.Default.HasEncode(key) || App.Current.Adoptions.IsUploaded(key));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                done = false;
            }
        }
        var task = key != null ? QualityProbeTask.Find(key) : null;
        var cancels = task is { Scope: ProbeScope.Full };
        _full.Content = cancels ? "取消" : "转码整片";
        ToolTip.SetTip(_full, cancels ? null : "在本机把整个文件编码一遍，测准确的体积和 VMAF，并保留编码结果");
        _full.IsEnabled = cancels || (ready && !done && task == null);
    }

    private void Choose(ImportRow row, string quality, double crf)
    {
        row.ChosenQuality = quality;
        row.ChosenCrf = crf;
        if (row == _shown || _several.Contains(row))
            FillQuality();
    }

    private static QualityTestSettings TestSettings => App.Current.AppSettings.Value.QualityTest.Normalized();

    private async Task EditTestSettingsAsync()
    {
        if (await QualityTestDialog.ShowAsync(this, TestSettings, ShownCrf ?? 0) is not { } settings)
            return;
        App.Current.AppSettings.Value.QualityTest = settings;
        App.Current.AppSettings.Save();
        UpdateTestTip();
    }

    private void UpdateTestTip()
    {
        var s = TestSettings;
        ToolTip.SetTip(_test, $"用当前 CRF，在片中均匀取 {s.Spans} 段、每段 {s.SpanSeconds:0.#} 秒编码，测码率和 VMAF");
        ToolTip.SetTip(_testAll, s.Crfs.Count > 0 ? $"CRF {string.Join("、", s.Crfs)}" : "设置里没有勾选 CRF，只测当前的 CRF");
    }

    private void StartProbe(ProbeScope scope)
    {
        if (_shown is { } row && Selected is { } q && ShownCrf is { } value)
            StartProbeFor(row, q, value, Encoder, scope);
    }

    private QualityProbeTask? StartProbeFor(ImportRow row, QualityChoice q, double crf, ProbeEncoder encoder, ProbeScope scope, bool choose = true,
        bool set = false)
    {
        if (row.Sha256 is not { } sha || row.Duration is not { } duration || duration <= 0)
            return null;
        var key = new QualityKey(sha, q.Id, crf, encoder);
        // A full measurement already answers a test of the same key.
        if (scope == ProbeScope.Sample && QualityStore.Default.Load(key) is { Scope: ProbeScope.Full })
        {
            _hidden.Remove(key);
            if (choose)
                Choose(row, q.Id, crf);
            ShowResults();
            return null;
        }
        var task = QualityProbeTask.Start(App.Current.Tasks, key, row.Path, row.Name, q.Plan, q.Rung, scope, duration, TestSettings, _skip, set);
        if (!_probes.Contains(task))
        {
            _probes.Add(task);
            _ = FollowAsync(task, choose);
        }
        _hidden.Remove(key);
        ShowResults();
        return task;
    }

    /// <summary>
    /// The sizes the files can be encoded at, largest first; the first one of the bottom quality's codec is the one to start with.
    /// </summary>
    private async Task<(List<SizeLimit> All, SizeLimit? Largest)> SizesAsync(IReadOnlyList<ImportRow> rows, string codec)
    {
        var all = new HashSet<SizeLimit>();
        foreach (var row in rows)
            foreach (var (_, rung) in await LoadQualitiesAsync(row))
                all.Add(new SizeLimit(TranscodePlanner.Box(rung), rung.Codec));
        var sorted = all.OrderByDescending(s => s.Box).ThenByDescending(s => s.Codec == codec).ToList();
        return (sorted, sorted.FirstOrDefault(s => s.Codec == codec) ?? sorted.FirstOrDefault());
    }

    /// <summary>The file's quality within the limit, or null when it has none.</summary>
    private async Task<QualityChoice?> WithinAsync(ImportRow row, SizeLimit limit)
    {
        var list = await LoadQualitiesAsync(row);
        if (list.Count == 0 || TranscodePlanner.AtMost(list.Select(x => x.Rung).ToList(), limit.Box, limit.Codec) is not { } rung)
            return null;
        var plan = list[0].Plan;
        return new QualityChoice(plan, rung, QualityProbe.QualityId(plan, rung), QualityProbe.QualityName(rung));
    }

    /// <summary>
    /// 测试全部 for the given files: CPU/GPU as chosen; the bottom quality for one file, for several the one chosen for each, else its best size; at every CRF of the test settings (none set: each file's own CRF)
    /// and each file's own chosen frame rate and cap.
    /// </summary>
    private async Task TestAllAsync(IReadOnlyList<ImportRow> rows)
    {
        if (ShownQuality is not { } current)
            return;
        var encoder = Encoder;
        var crfs = TestSettings.Crfs;
        var skipped = 0;
        var files = rows.Where(Eligible).ToList();
        var limit = files.Count > 1 ? (await SizesAsync(files, current.Rung.Codec)).Largest : null;
        limit ??= new SizeLimit(TranscodePlanner.Box(current.Rung), current.Rung.Codec);
        foreach (var row in files)
        {
            var q = await WithinAsync(row, limit);
            if (_closed)
                return;
            if (q == null)
            {
                skipped++;
                continue;
            }
            q = q.At(row.ChosenQuality is { } chosen ? FrameRates.Split(chosen).Fps : null, CapOf(row, q));
            var own = row.ChosenQuality == q.Id && row.ChosenCrf is { } c ? c : q.Rung.Crf;
            if (files.Count > 1 && row.ChosenQuality != null && ChoiceOf(row) is { } choice)
                (q, own) = (choice.Full, choice.Crf);
            foreach (var crf in crfs.Count > 0 ? crfs.Select(x => (double)x) : [own])
                StartProbeFor(row, q, crf, encoder, ProbeScope.Sample, choose: false);
        }
        if (skipped > 0)
            _probeStatus.Text = $"{skipped} 个文件没有可用的质量，已跳过";
        ShowResults();
    }

    /// <summary>
    /// Right-click 取消: the files' tests and whole-file encodes that wait or run go, with what was done of them. Finished encodes
    /// and measurements stay.
    /// </summary>
    private void CancelWork(IReadOnlyList<ImportRow> rows)
    {
        foreach (var task in rows.Select(r => r.Sha256).OfType<string>().SelectMany(QualityProbeTask.ActiveOf))
            task.Cancel();
        ShowResults();
    }

    /// <summary>Right-click 转码整片: asks for the largest size, one CRF and the cap, encodes every selected file at them and sets each encode once it is done.</summary>
    private async Task FullSelectedAsync()
    {
        if (ShownQuality is not { } current)
            return;
        var rows = SelectedRows().Where(Eligible).ToList();
        if (rows.Count == 0)
            return;
        var encoder = Encoder;
        var (sizes, largest) = await SizesAsync(rows, current.Rung.Codec);
        if (_closed || largest == null)
            return;
        // One file: the quality picked below it. Several: the one they share, else the largest any of them has.
        var chosenFor = rows.Select(r => ChoiceOf(r)).OfType<RowChoice>().ToList();
        var size = rows.Count > 1 ? Shared.Of(chosenFor.Select(c => c.Size)) ?? largest : new SizeLimit(TranscodePlanner.Box(current.Rung), current.Rung.Codec);
        var rates = rows.Count > 1 ? FrameRates.Several : RatesOf(rows[0]);
        var rate = rows.Count > 1 ? rates.FirstOrDefault(r => r.Name == Shared.Of(chosenFor.Select(c => c.Rate.Name))) ?? FrameRates.Current
            : rates.FirstOrDefault(r => rows[0] == _shown && r == _fps.SelectedItem as FrameRateOption) ?? FrameRates.DefaultOf(rates);
        var caps = new Dictionary<SizeLimit, SizeCap>();
        foreach (var at in sizes)
        {
            var own = new List<(int, int)>();
            foreach (var row in rows)
                if (await WithinAsync(row, at) is { } q)
                    // As shown below the list, also when it was not chosen for the file yet.
                    own.Add((row == _shown && rows.Count == 1 && Selected is { } s && s.Base == q.Base ? s.Rung.MaxKbps : CapOf(row, q), PresetCap(row, q)));
            caps[at] = SizeCap.Of(own);
        }
        if (_closed)
            return;
        if (await FullEncodeDialog.ShowAsync(this, $"{rows.Count} 个文件 · {EncoderName(encoder)}", sizes, sizes.Contains(size) ? size : largest,
                (decimal)((rows.Count > 1 ? Shared.OfValues(chosenFor.Select(c => c.Crf)) : null) ?? ShownCrf ?? current.Rung.Crf), _crf.Maximum, caps, rates, rate) is not { } chosen)
            return;
        var skipped = 0;
        foreach (var row in rows)
        {
            var q = await WithinAsync(row, chosen.Size);
            if (_closed)
                return;
            if (q == null)
            {
                skipped++;
                continue;
            }
            _ = FullAndSetAsync(row, q.At(FrameRates.Resolve(chosen.Rate.Fps, row.SourceFrameRate.Fps, row.SourceFrameRate.Variable), chosen.MaxKbps ?? CapOf(row, q)),
                chosen.Crf, encoder);
        }
        if (skipped > 0)
            _probeStatus.Text = $"{skipped} 个文件没有可用的质量，已跳过";
        ShowResults();
    }

    /// <summary>Encodes the whole file (unless that encode is there already) and sets it; also when the window was closed meanwhile.</summary>
    private async Task FullAndSetAsync(ImportRow row, QualityChoice q, double crf, ProbeEncoder encoder)
    {
        var key = new QualityKey(row.Sha256!, q.Id, crf, encoder);
        try
        {
            // A short test of the same key goes first.
            if (QualityProbeTask.Find(key) is { Scope: ProbeScope.Sample } test)
            {
                if (await test.Completion == TaskState.Canceled)
                    return;
            }
            if (App.Current.Adoptions.IsUploaded(key))
            {
                if (!_closed)
                    Choose(row, q.Id, crf);
                return;
            }
            if (!QualityStore.Default.HasFull(key) || !QualityStore.Default.HasEncode(key))
            {
                if (_closed || StartProbeFor(row, q, crf, encoder, ProbeScope.Full, set: true) is not { } task || await task.Completion != TaskState.Completed)
                    return;
            }
            else
            {
                if (!_closed)
                    Choose(row, q.Id, crf);
                if (App.Current.Adoptions.Store.Get(key.Sha256) is { State: not AdoptionState.Failed } set
                    && set.EncodePath == QualityStore.Default.EncodePathOf(key))
                    return;  // set already
            }
            await AdoptAsync(row, q, key);
            // 确定 drops the encodes that were not set; this one came later.
            if (_closed && _current == null)
                await Task.Run(() => App.Current.Adoptions.DropOtherEncodes([key.Sha256]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Import", $"Could not set the encode of {row.Name}: {e.Message}");
        }
        finally
        {
            if (QualityProbeTask.Find(key) is not { IsActive: true })
                QualityStore.Default.Pending.Remove(key);
        }
    }

    /// <param name="choose">Make its CRF the file's choice once done; not for one of several, which would keep changing it.</param>
    private async Task FollowAsync(QualityProbeTask task, bool choose)
    {
        var state = await task.Completion;
        if (_closed)
        {
            if (state == TaskState.Completed && task.Scope == ProbeScope.Full)
                await Task.Run(() => App.Current.Adoptions.DropUnused(task.Key.Sha256));
            return;
        }
        _probes.Remove(task);
        var row = _rows.FirstOrDefault(r => r.Sha256 == task.Key.Sha256);
        if (state == TaskState.Failed)
            _probeStatus.Text = $"{row?.Name}：CRF {task.Key.Crf:0.#} {EncoderName(task.Key.Encoder)}{FrameRates.Label(task.Fps)} 失败：{task.Error}";
        else if (state == TaskState.Completed && row != null && choose)
            Choose(row, task.Key.Quality, task.Key.Crf);
        ShowResults();
    }

    private static string EncoderName(ProbeEncoder encoder) => encoder == ProbeEncoder.Gpu ? "GPU" : "CPU";

    private static string RateOf(ImportRow row, QualityKey key) => FrameRates.LabelOf(key.Quality, row.SourceFrameRate.Fps, row.SourceFrameRate.Variable);

    // The list is filled again all the time.
    private readonly Dictionary<(QualityKey, DateTimeOffset), string> _rates = [];

    /// <summary>A whole-file encode says itself what it has; a test covers only pieces.</summary>
    private string RateOf(ImportRow row, QualityRecord r)
    {
        if (r.Scope != ProbeScope.Full)
            return RateOf(row, r.Key);
        if (!_rates.TryGetValue((r.Key, r.Created), out var rate))
            _rates[(r.Key, r.Created)] = rate = FrameRates.LabelOf(r);
        return rate;
    }

    private string Describe(ImportRow row, QualityRecord r) =>
        $"CRF {r.Key.Crf:0.#} · {EncoderName(r.Key.Encoder)}{RateOf(row, r)} · {(r.Scope == ProbeScope.Full ? "整片" : $"{r.CoveredSeconds:0.#} 秒")} · {QualityProbe.CapText(r.MaxKbps)} · "
        + $"{_skip.Kbps(r):N0} kbps{(r.Capped ? "（达上限）" : "")} · {(r.Scope == ProbeScope.Full ? "" : "约 ")}{LibSize.Format(r.EstBytes)}"
        + (r.Scope == ProbeScope.Full && r.VmafRange is { } range ? $" · VMAF {range.Min:0.0}/{range.Mean:0.0}/{range.Max:0.0}"
            : r.MeanVmaf is { } v ? $" · VMAF {v:0.0}" : "");

    /// <summary>Average bit rate, estimated size and VMAF of the part done so far.</summary>
    private string LiveText(QualityRecord part) =>
        $" · {_skip.Kbps(part):N0} kbps · 约 {LibSize.Format(part.EstBytes)}"
        + (part.VmafRange is { } v ? $" · VMAF {v.Min:0.0}/{v.Mean:0.0}/{v.Max:0.0}" : "");

    /// <param name="cap">Name the cap too.</param>
    internal static ChartOverlay Overlay(QualityRecord record, Color color, bool cap = false) =>
        new($"CRF {record.Key.Crf:0.#} {EncoderName(record.Key.Encoder)}{FrameRates.Label(FrameRates.Split(record.Key.Quality).Fps)}{(cap ? " · " + QualityProbe.CapText(record.MaxKbps) : "")}", color,
            record.Frames.Select(f => (f.Time, f.Size)).ToList(),
            record.Frames.Where(f => !float.IsNaN(f.Vmaf)).Select(f => (f.Time, f.Vmaf)).ToList(),
            record.Spans);

    /// <summary>
    /// Lists the results of the selected file at the selected quality and every frame rate and cap (running ones first) and draws those not
    /// unticked. With results to compare, the file's own curve can be unticked too.
    /// </summary>
    private void ShowResults()
    {
        _results.Children.Clear();
        var row = _shown;
        if (row?.Sha256 is not { } sha || ShownQuality is not { } q)
        {
            _panel.ShowSource = true;
            _panel.SetOverlays([]);
            UpdateFull();
            return;
        }
        // Also those an earlier import window started.
        foreach (var task in QualityProbeTask.ActiveOf(sha).Except(_probes).ToList())
        {
            _probes.Add(task);
            _ = FollowAsync(task, choose: false);
        }
        var live = new List<(QualityRecord Record, TextBlock Text)>();
        foreach (var task in _probes.Where(t => t.IsActive && t.Key.Sha256 == sha && BaseOf(t.Key.Quality) == q.Base))
        {
            var text = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = BesideBox };
            var part = task.Scope == ProbeScope.Full ? task.Live.Take()?.Record : null;
            if (part != null)
                part = _skip.Apply(part);
            if (part != null)
                live.Add((part, text));
            text.Text = $"CRF {task.Key.Crf:0.#} · {EncoderName(task.Key.Encoder)}{RateOf(row, task.Key)} · {(task.Scope == ProbeScope.Full ? "整片" : "测试")} · {QualityProbe.CapText(QualityProbe.Split(task.Key.Quality).MaxKbps)} · "
                        + (task.Progress is { } p ? $"{p:P0} · {task.Message}" : task.Message ?? "排队中…")
                        + (part != null ? LiveText(part) : "");
            _results.Children.Add(text);
        }
        List<QualityRecord> records;
        try
        {
            records = QualityStore.Default.List(sha).Where(r => BaseOf(r.Key.Quality) == q.Base)
                .OrderBy(r => r.Key.Crf).ThenBy(r => r.Key.Encoder).ThenBy(r => FrameRates.Split(r.Key.Quality).Fps).ThenBy(r => r.MaxKbps).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            records = [];
            _probeStatus.Text = "读取测试结果失败：" + e.Message;
        }
        AdoptionRecord? adoption = null;
        try
        {
            adoption = App.Current.Adoptions.Store.Get(sha);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Log.Warning("Import", $"Could not read the setting of {row.Name}: {e.Message}");
        }
        var overlays = new List<ChartOverlay>();
        var caps = records.Concat(live.Select(l => l.Record)).Select(r => r.MaxKbps).Distinct().Count() > 1;
        if (records.Count + live.Count > 0)
        {
            var source = new CheckBox { IsChecked = !_hiddenSources.Contains(sha), Content = BitratePanel.SourceName, FontSize = 12 };
            source.IsCheckedChanged += (_, _) =>
            {
                if (source.IsChecked == true)
                    _hiddenSources.Remove(sha);
                else
                    _hiddenSources.Add(sha);
                _panel.ShowSource = source.IsChecked == true;
            };
            _results.Children.Insert(0, source);
        }
        _panel.ShowSource = records.Count + live.Count == 0 || !_hiddenSources.Contains(sha);
        for (var i = 0; i < records.Count; i++)
        {
            // Results follow 片头 / 片尾 at once, also those measured before.
            var record = _skip.Apply(records[i]);
            var color = Palette[i % Palette.Length];
            var box = new CheckBox { IsChecked = !_hidden.Contains(record.Key), Content = Describe(row, record), FontSize = 12 };
            box.Foreground = new SolidColorBrush(color);
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true)
                    _hidden.Remove(record.Key);
                else
                    _hidden.Add(record.Key);
                ShowResults();
            };
            _results.Children.Add(record.Scope == ProbeScope.Full ? FullRow(box, row, q.At(FrameRates.Split(record.Key.Quality).Fps, record.MaxKbps), record, adoption) : box);
            if (box.IsChecked == true)
                overlays.Add(Overlay(record, color, caps));
        }
        // The finished part of a running whole-file encode, growing segment by segment.
        for (var i = 0; i < live.Count; i++)
        {
            var color = Palette[(records.Count + i) % Palette.Length];
            live[i].Text.Foreground = new SolidColorBrush(color);
            overlays.Add(Overlay(live[i].Record, color, caps));
        }
        if (records.Count == 0 && _results.Children.Count == 0)
            _results.Children.Add(new TextBlock { Text = "还没有测试结果", Opacity = 0.5, FontSize = 12 });
        _panel.SetOverlays(overlays);
        UpdateFull();
    }

    /// <summary>A full result: its check box, and 设置 on the right to make it the file's transcode.</summary>
    private Control FullRow(CheckBox box, ImportRow row, QualityChoice q, QualityRecord record, AdoptionRecord? adoption)
    {
        var same = adoption != null && adoption.Quality == record.Key.Quality
                   && QualityProbe.CrfText(adoption.Crf) == QualityProbe.CrfText(record.Key.Crf) && adoption.Encoder == record.Key.Encoder;
        var adopted = same && adoption!.State != AdoptionState.Failed;
        var hasEncode = QualityStore.Default.HasEncode(record.Key);
        var button = new Button
        {
            Content = adopted ? "已设置" : "设置", IsEnabled = !adopted && hasEncode, FontSize = 12,
            Padding = new Avalonia.Thickness(8, 1), Margin = new Avalonia.Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetShowOnDisabled(button, true);
        ToolTip.SetTip(button, adopted ? AdoptionText(adoption!.State)
            : !hasEncode ? "没有保留整片编码结果"
            : same ? adoption!.Error
            : "设为这个文件的转码结果：点「确定」并归入媒体库后上传");
        if (row.Sha256 is { } rowSha && _adoptingShas.Contains(rowSha))
            button.IsEnabled = false;
        button.Click += (_, _) =>
        {
            button.IsEnabled = false;
            _ = AdoptAsync(row, q, record.Key);
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(button, 1);
        grid.Children.Add(box);
        grid.Children.Add(button);
        return grid;
    }

    private async Task AdoptAsync(ImportRow row, QualityChoice q, QualityKey key)
    {
        if (row.Sha256 is not { } sha || !_adoptingShas.Add(sha))
            return;
        _probeStatus.Text = "正在设置…";
        var task = App.Current.Adoptions.AdoptAsync(new AdoptRequest(sha, row.Path, row.Name, q.Plan, q.Rung, key));
        _adopting.Add(task);
        try
        {
            await task;
            if (!_closed)
                _probeStatus.Text = "已设置";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning("Import", $"设置失败 {row.Name}：{e.Message}");
            if (!_closed)
                _probeStatus.Text = $"{row.Name} 设置失败：{e.Message}";
        }
        finally
        {
            _adopting.Remove(task);
            _adoptingShas.Remove(sha);
        }
        if (!_closed)
            ShowResults();
    }

    private static string AdoptionText(AdoptionState state) => state switch
    {
        AdoptionState.Packaging => "正在打包",
        AdoptionState.Ready => "确定并归入媒体库后上传",
        AdoptionState.Uploading => "正在上传",
        AdoptionState.Uploaded => "已上传",
        AdoptionState.Superseded => "已由转码节点的结果替换",
        _ => "",
    };
}

/// <summary>What several files have in common.</summary>
internal static class Shared
{
    /// <summary>The value all of them have; null when they differ or there are none.</summary>
    public static T? Of<T>(IEnumerable<T> values) where T : class => values.Distinct().Take(2).ToList() is [var one] ? one : null;

    public static T? OfValues<T>(IEnumerable<T> values) where T : struct => values.Distinct().Take(2).ToList() is [var one] ? one : null;
}

/// <summary>The encode set as a file's transcode, as the list shows it.</summary>
/// <param name="Text">Its bit rate, size and VMAF; empty when they were not measured.</param>
/// <param name="Skip">The filter its bit rate and VMAF were read with.</param>
internal sealed record RowSetting(string Id, string Quality, double Crf, bool Gpu, string Text, EdgeSkip Skip)
{
    internal static string Describe(QualityRecord? record, EdgeSkip skip) =>
        record is { Scope: ProbeScope.Full } ? $"{ImportWindow.RateText(skip.MedianKbps(record), skip.Kbps(record))} · {LibSize.Format(record.EstBytes)}"
            + (skip.Apply(record).MeanVmaf is { } v ? $" · VMAF {v:0.0}" : "") : "";
}

/// <summary>A quality and codec a file can be encoded to.</summary>
/// <param name="Gpu">How the encode set for it was made; null when none is set.</param>
internal sealed record RowTag(string Text, bool? Gpu)
{
    /// <summary>The highest quality first, H.265 before H.264. The set one has its CRF in brackets and a line for its quality; those above it
    /// share a line, and so do those below.</summary>
    public static IReadOnlyList<IReadOnlyList<RowTag>> Of(IReadOnlyCollection<(TranscodePlan Plan, VideoRung Rung)> qualities, RowSetting? setting)
    {
        var (set, fps) = setting == null ? (null, null) : FrameRates.Split(setting.Quality);
        var tags = qualities.Select(q => (Height: StreamTag.QualityOf(q.Rung.Id, q.Rung.Height), Codec: StreamTag.CodecName(q.Rung.Codec),
            IsSet: set != null && QualityProbe.QualityId(q.Plan, q.Rung) == set)).ToList();
        // The preset is another one since.
        if (set != null && !tags.Any(t => t.IsSet) && QualityProbe.SizeOf(set) is { Height: > 0 } size)
        {
            // A cropped picture is lower than the quality it belongs to.
            var height = qualities.Where(q => q.Rung.Height == size.Height).Select(q => StreamTag.QualityOf(q.Rung.Id, q.Rung.Height)).FirstOrDefault(size.Height);
            tags.RemoveAll(t => t.Height == height && t.Codec == size.Codec);
            tags.Add((height, size.Codec, true));
        }
        var own = tags.Where(t => t.IsSet).Select(t => (int?)t.Height).FirstOrDefault();
        return tags.OrderByDescending(t => t.Height).ThenByDescending(t => t.Codec, StringComparer.Ordinal)
            .GroupBy(t => own is { } o ? t.Height.CompareTo(o) : 0)
            .Select(g => (IReadOnlyList<RowTag>)g.Select(t => t.IsSet
                ? new RowTag($"{t.Height}p: {t.Codec} ({QualityProbe.CrfText(setting!.Crf)}){FrameRates.Label(fps)}", setting.Gpu)
                : new RowTag($"{t.Height}p: {t.Codec}", null)).ToList()).ToList();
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
    private bool _isWorking;
    private bool _isIndeterminate;
    private MetadataGroup? _group;
    private RowSetting? _setting;
    private long? _sourceBitRate;
    private double? _filteredKbps, _medianKbps;
    private (double? Fps, bool Variable) _frameRate;

    public ImportRow(string path, string name)
    {
        Path = path;
        Name = name;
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
            if (Set(ref _duration, value, nameof(DurationText)))
                Raise(nameof(Duration));
        }
    }

    private const string Unknown = "—";

    public string DurationText => _duration is { } d && d > 0 ? BitrateMath.FormatTime(d) : Unknown;

    public string FrameRateText => _frameRate switch
    {
        ({ } fps, var variable) when fps > 0 => fps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + (variable ? " (可变)" : ""),
        (_, true) => "(可变)",
        _ => Unknown,
    };

    public string AverageText => KbpsText(_filteredKbps ?? _sourceBitRate / 1000.0);

    public string MedianText => KbpsText(_medianKbps);

    private static string KbpsText(double? kbps) => kbps is > 0 and var v ? $"{v:N0} kbps" : Unknown;

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (Set(ref _statusText, value))
                Raise(nameof(HasStatus));
        }
    }

    public bool HasStatus => _statusText.Length > 0;

    /// <summary>What it can be encoded to, a line per quality; what is set has a color.</summary>
    internal IReadOnlyList<IReadOnlyList<RowTag>> TagLines { get; private set; } = [];

    public System.Collections.IEnumerable Tags => TagLines;

    internal void RefreshTags()
    {
        TagLines = RowTag.Of(Qualities ?? [], _setting);
        Raise(nameof(Tags));
    }

    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }
    /// <summary>Being read, tested, encoded or set; shows the spinner.</summary>
    public bool IsWorking
    {
        get => _isWorking;
        internal set
        {
            if (Set(ref _isWorking, value))
                Raise(nameof(IsDone));
        }
    }

    /// <summary>An encode is set as the file's transcode and nothing is being worked on; shows the green tick.</summary>
    public bool IsDone => !_isWorking && _setting != null;

    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }
    public MetadataGroup? Group { get => _group; internal set => _group = value; }

    /// <summary>The set encode, e.g. "1,600 (1,715) kbps · 494.7 MB · VMAF 95.8"; empty when the file has no setting.</summary>
    public string ResultText => _setting?.Text ?? "";

    public bool HasResult => ResultText.Length > 0;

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
    /// <summary>The caps of the default preset by rung Id, for a file whose plan has none.</summary>
    internal Dictionary<string, int> PresetCaps { get; set; } = [];
    /// <summary>Bit/s of the source.</summary>
    internal long? SourceBitRate { get => _sourceBitRate; set => Set(ref _sourceBitRate, value, nameof(AverageText)); }
    /// <summary>The source's frame rate (the average when variable); null when unknown.</summary>
    internal (double? Fps, bool Variable) SourceFrameRate { get => _frameRate; set => Set(ref _frameRate, value, nameof(FrameRateText)); }
    /// <summary>The source's bit rate without 片头 and 片尾; null when there is no such filter.</summary>
    internal double? FilteredKbps { get => _filteredKbps; set => Set(ref _filteredKbps, value, nameof(AverageText)); }
    /// <summary>The source's median bit rate per second, filtered too; null until its packet sizes are known.</summary>
    internal double? MedianKbps { get => _medianKbps; set => Set(ref _medianKbps, value, nameof(MedianText)); }
    internal int SourceTurn { get; set; }
    // The quality (with cap and converted frame rate) and CRF picked for this file; memory only.
    internal string? ChosenQuality { get; set; }
    internal double? ChosenCrf { get; set; }
    /// <summary>The frame rate picked; <see cref="ChosenQuality"/> holds it only when it converts.</summary>
    internal FrameRateOption? ChosenRate { get; set; }

    /// <summary>The saved setting; null when the file has none.</summary>
    internal RowSetting? Setting
    {
        get => _setting;
        set
        {
            if (!Set(ref _setting, value, nameof(ResultText)))
                return;
            Raise(nameof(HasResult));
            Raise(nameof(IsDone));
            if (Qualities != null)
                RefreshTags();
        }
    }

    internal int SettingTurn { get; set; }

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
