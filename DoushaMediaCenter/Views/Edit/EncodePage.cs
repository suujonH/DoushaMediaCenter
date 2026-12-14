using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// 编码: edit the CRF of each video rung of the job's plan (written at once), test-encode short spans with the worker's
/// exact arguments and compare the frames. Locked once the encode is confirmed. The window calls <see cref="Shutdown"/> on close.
/// </summary>
public sealed class EncodePage : UserControl
{
    private sealed record Item(double Start, double End);

    private readonly TranscodeJobRecord _job;
    private readonly string _source;
    private readonly MediaGeometry _geometry;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CompareView _compare = new();

    private readonly StackPanel _rungPanel = new() { Spacing = 6 };
    private readonly CheckBox _shift = new() { Content = "同编码档位一起调整", IsChecked = true };
    private readonly TextBlock _lockText = new() { Text = LockedText, Opacity = 0.7, IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _spanList = new() { Height = 160 };
    private readonly TextBox _timeBox = new() { PlaceholderText = "时间，如 12:30", Width = 120 };
    private readonly Button _addSpan = new() { Content = "添加" };
    private readonly Button _autoSpans = new() { Content = "自动选取" };
    private readonly TextBox _crfBox = new() { Width = 140 };
    private readonly Button _start = new() { Content = "开始测试", Classes = { "accent" } };
    private readonly Button _cancel = new() { Content = "取消", IsVisible = false };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
    private readonly StackPanel _results = new() { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };

    private const string LockedText = "已确认编码，CRF 不能再修改";

    private readonly List<(VideoRung Rung, RadioButton Pick, NumericUpDown Crf)> _rungRows = [];
    private List<(double Start, double End)> _spans = [];
    private TranscodePlan? _plan;
    private Dictionary<string, double> _crfs = [];
    private EncodeTestResult? _result;
    private string? _testedRungId;
    private CancellationTokenSource? _runCts;
    private bool _locked;
    private bool _syncing;
    private bool _closed;

    private EditService Svc => App.Current.Edit;
    private TranscodeStore Store => App.Current.Transcode.Store;
    private double Duration => _geometry.Duration;

    public EncodePage(TranscodeJobRecord job, string source, MediaGeometry geometry)
    {
        _job = job;
        _source = source;
        _geometry = geometry;
        Content = Build();
        Wire();
        _spans = EncodeSpans.Auto(Duration);
        LoadJob(initial: true);
        Store.ContentChanged += OnStoreChanged;
        Refresh();
    }

    // ---- layout ----

    private static TextBlock Title(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private Control Build()
    {
        _spanList.ItemTemplate = new FuncDataTemplate<Item>((item, _) => item == null ? null : SpanRow(item));
        _spanList.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(PaddingProperty, new Thickness(0)) },
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _cancel, _start },
        };
        var bottom = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0), Children = { _status, _bar, buttons } };
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);

        var spanButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _timeBox, _addSpan, _autoSpans } };
        var hint = new TextBlock { Text = "逗号分隔，最多 4 个", FontSize = 12, Opacity = 0.6 };
        var scroll = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 12, Margin = new Thickness(0, 0, 12, 0),
                Children =
                {
                    new StackPanel { Spacing = 6, Children = { Title("档位"), _rungPanel, _shift, _lockText } },
                    new StackPanel { Spacing = 6, Children = { Title("测试片段"), _spanList, spanButtons } },
                    new StackPanel { Spacing = 6, Children = { Title("CRF"), _crfBox, hint } },
                },
            },
        };
        var left = new DockPanel { Children = { bottom, scroll } };

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(12, 0) };
        Grid.SetRow(_compare, 1);
        right.Children.Add(_results);
        right.Children.Add(_compare);
        Grid.SetColumn(right, 1);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("320,*"), Margin = new Thickness(12, 8, 0, 0) };
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private Control SpanRow(Item item)
    {
        var close = new Button
        {
            Content = "✕", FontSize = 11, Padding = new Thickness(4, 0), MinHeight = 0, MinWidth = 0,
            Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, _) =>
        {
            if (_runCts != null)
                return;
            _spans.RemoveAll(s => s.Start == item.Start && s.End == item.End);
            Refresh();
        };
        var title = new TextBlock { Text = $"{Short(item.Start)} – {Short(item.End)}", VerticalAlignment = VerticalAlignment.Center };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent, Margin = new Thickness(10, 6),
            Children = { title, close },
        };
        Grid.SetColumn(close, 1);
        return grid;
    }

    private void Wire()
    {
        _addSpan.Click += (_, _) => AddSpan();
        _autoSpans.Click += (_, _) =>
        {
            _spans = EncodeSpans.Auto(Duration);
            Refresh();
        };
        _start.Click += (_, _) => _ = RunAsync();
        _cancel.Click += (_, _) => _runCts?.Cancel();
    }

    /// <summary>Stops the running test; called when the window closes.</summary>
    public void Shutdown()
    {
        if (_closed)
            return;
        _closed = true;
        _lifetime.Cancel();
        _runCts?.Cancel();
        Store.ContentChanged -= OnStoreChanged;
        _compare.Shutdown();
    }

    private static string Short(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 100}"
            : $"{t.Minutes}:{t.Seconds:00}.{t.Milliseconds / 100}";
    }

    // ---- plan ----

    private void OnStoreChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed)
            LoadJob(initial: false);
    });

    private string? SelectedRungId => _rungRows.FirstOrDefault(r => r.Pick.IsChecked == true).Rung?.Id;

    private void LoadJob(bool initial)
    {
        var job = Store.Get(_job.Id);
        if (job == null)
        {
            _locked = true;
            _plan = null;
            _lockText.Text = "任务已删除";
            Refresh();
            return;
        }
        _locked = !TranscodeService.CanEditPlan(job);
        _lockText.Text = LockedText;
        var plan = PlanCrf.Read(job.Plan);
        if (plan == null || plan.Video.Count == 0)
        {
            _plan = null;
            _status.Text = "这个任务没有视频档位";
            _rungPanel.Children.Clear();
            _rungRows.Clear();
            Refresh();
            return;
        }
        _plan = plan;
        _crfs = plan.Video.ToDictionary(v => v.Id, v => v.Crf);

        var same = !initial && _rungRows.Count == plan.Video.Count
            && _rungRows.Select(r => r.Rung.Id).SequenceEqual(plan.Video.Select(v => v.Id));
        if (same)
        {
            _syncing = true;
            for (var i = 0; i < _rungRows.Count; i++)
            {
                _rungRows[i] = (plan.Video[i], _rungRows[i].Pick, _rungRows[i].Crf);
                _rungRows[i].Crf.Value = (decimal)plan.Video[i].Crf;
            }
            _syncing = false;
        }
        else
        {
            var wanted = SelectedRungId;
            RebuildRows(plan.Video, wanted);
        }
        ShowResults();
        Refresh();
    }

    private void RebuildRows(IReadOnlyList<VideoRung> rungs, string? wanted)
    {
        _rungPanel.Children.Clear();
        _rungRows.Clear();
        var pickIndex = wanted == null ? -1 : rungs.ToList().FindIndex(r => r.Id == wanted);
        if (pickIndex < 0)
            pickIndex = PlanCrf.DefaultRung(rungs);
        for (var i = 0; i < rungs.Count; i++)
        {
            var rung = rungs[i];
            var limit = rung.MaxKbps > 0 ? $"上限 {rung.MaxKbps} kbps" : "不限码率";
            var pick = new RadioButton { GroupName = "rung", Content = $"{rung.Id} · {rung.Width}×{rung.Height} · {limit}" };
            var crf = new NumericUpDown
            {
                Minimum = 0, Maximum = 51, Increment = 0.5m, FormatString = "0.#", Width = 110, Value = (decimal)rung.Crf,
            };
            pick.IsCheckedChanged += (_, _) =>
            {
                if (pick.IsChecked == true)
                    OnRungPicked(rung);
            };
            crf.ValueChanged += (_, e) => OnCrfEdited(rung, e.NewValue);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { pick, crf } };
            Grid.SetColumn(crf, 1);
            _rungPanel.Children.Add(row);
            _rungRows.Add((rung, pick, crf));
        }
        if (pickIndex >= 0)
            _rungRows[pickIndex].Pick.IsChecked = true;
    }

    private void OnRungPicked(VideoRung rung) =>
        _crfBox.Text = EncodeCrfs.Format(EncodeCrfs.Around(_crfs.GetValueOrDefault(rung.Id, rung.Crf)));

    private void OnCrfEdited(VideoRung rung, decimal? value)
    {
        if (_syncing || _locked || value is not { } raw)
            return;
        var v = PlanCrf.Clamp((double)raw);
        if ((decimal)v != raw)
        {
            _syncing = true;
            _rungRows.First(r => r.Rung.Id == rung.Id).Crf.Value = (decimal)v;
            _syncing = false;
        }
        Write(new Dictionary<string, double> { [rung.Id] = v });
    }

    private void UseCrf(double crf)
    {
        if (_testedRungId == null || _plan == null || _locked)
            return;
        Write(PlanCrf.Shift(_plan.Video, _crfs, _testedRungId, crf, _shift.IsChecked == true));
    }

    private void Write(Dictionary<string, double> crfs)
    {
        var ok = App.Current.Transcode.SetVideoCrfs(_job.Id, crfs);
        _status.Text = ok ? "已写入任务" : "已确认编码，未修改";
        // Read back so the boxes show what the database holds.
        LoadJob(initial: false);
    }

    // ---- spans ----

    private void AddSpan()
    {
        if (_runCts != null)
            return;
        if (EncodeSpans.ParseTime(_timeBox.Text) is not { } t || t > Duration)
        {
            _status.Text = "时间格式不对";
            return;
        }
        var before = _spans.Count;
        _spans = EncodeSpans.AddAt(_spans, t, Duration);
        if (_spans.Count == before)
            _status.Text = "与已有片段重叠或已满 8 个";
        _timeBox.Text = "";
        Refresh();
    }

    // ---- test ----

    private async Task RunAsync()
    {
        if (_runCts != null || _plan == null)
            return;
        var id = SelectedRungId;
        var row = _rungRows.FirstOrDefault(r => r.Rung.Id == id);
        if (row.Rung is not { } rung)
            return;
        if (EncodeCrfs.Parse(_crfBox.Text) is not { } crfs)
        {
            _status.Text = "CRF 列表无效（1–4 个 0–51 的数）";
            return;
        }
        if (_spans.Count == 0)
        {
            _status.Text = "没有测试片段";
            return;
        }
        var request = EncodeTestRequest.For(_plan, rung with { Crf = _crfs.GetValueOrDefault(rung.Id, rung.Crf) }, crfs, _spans.ToList());
        BeginRun();
        _status.Text = "";
        try
        {
            var result = await Svc.EncodeTestAsync(_job.Sha256, _source, request, RunProgress(), _runCts!.Token);
            if (_closed)
                return;
            _result = result;
            _testedRungId = rung.Id;
            ShowResults();
            _compare.Show(result);
            _status.Text = "完成";
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
                _status.Text = "已取消";
        }
        catch (Exception e)
        {
            Log.Error("Edit", $"试编码 {_job.FileName} 失败：{e.Message}");
            if (!_closed)
                _status.Text = $"失败：{e.Message}";
        }
        finally
        {
            EndRun();
        }
    }

    private Progress<EngineProgress> RunProgress() => new(p =>
    {
        _bar.IsIndeterminate = p.Done == null;
        _bar.Value = p.Done ?? 0;
        _status.Text = p.Done is { } done ? $"{p.Text}  {done:P0}" : p.Text;
    });

    private void BeginRun()
    {
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _bar.IsVisible = true;
        _bar.IsIndeterminate = true;
        Refresh();
    }

    private void EndRun()
    {
        _runCts?.Dispose();
        _runCts = null;
        _bar.IsVisible = false;
        if (!_closed)
            Refresh();
    }

    // ---- results ----

    private void ShowResults()
    {
        _results.Children.Clear();
        if (_result == null)
            return;
        _results.Children.Add(Title($"{_testedRungId} 的测试结果（估算仅视频）"));
        var current = _testedRungId == null ? (double?)null : _crfs.GetValueOrDefault(_testedRungId);
        var cap = _plan?.Video.FirstOrDefault(r => r.Id == _testedRungId)?.MaxKbps ?? 0;
        foreach (var m in _result.Encodes)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = $"CRF {m.Crf:0.#}", MinWidth = 80, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = cap > 0 && m.Kbps >= cap - 1 ? $"{m.Kbps:N0} kbps（达上限）" : $"{m.Kbps:N0} kbps", MinWidth = 150, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = $"约 {Library.Size.Format(m.EstBytes)}", MinWidth = 110, VerticalAlignment = VerticalAlignment.Center });
            if (current == m.Crf)
                row.Children.Add(new TextBlock { Text = "当前", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
            else
            {
                var use = new Button { Content = "用这个", IsVisible = !_locked, Padding = new Thickness(10, 2) };
                var crf = m.Crf;
                use.Click += (_, _) => UseCrf(crf);
                row.Children.Add(use);
            }
            _results.Children.Add(row);
        }
    }

    private void Refresh()
    {
        var running = _runCts != null;
        foreach (var (_, pick, crf) in _rungRows)
        {
            pick.IsEnabled = !running;
            crf.IsEnabled = !_locked && !running;
        }
        _shift.IsVisible = !_locked;
        _lockText.IsVisible = _locked;
        _spanList.IsEnabled = _timeBox.IsEnabled = _addSpan.IsEnabled = _autoSpans.IsEnabled = _crfBox.IsEnabled = !running;
        _start.IsVisible = !running;
        _start.IsEnabled = _plan != null && _spans.Count > 0;
        _cancel.IsVisible = running;
        _spanList.ItemsSource = _spans.Select(s => new Item(s.Start, s.End)).ToList();
    }
}
