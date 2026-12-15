using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using DoushaMediaCenter.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// The transcode list: jobs with state, progress, worker and error. Files dropped here are added with the chosen
/// preset in one step; "加入转码…" picks files and lets the preset be changed first.
/// </summary>
public partial class TranscodePanel : UserControl
{
    private static readonly string[] VideoExtensions =
        [".mkv", ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".ts", ".m2ts", ".mts", ".webm", ".flv", ".mpg", ".mpeg", ".vob", ".rmvb", ".3gp"];

    private readonly TranscodeService _service;
    private readonly ObservableCollection<JobRow> _rows = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public TranscodePanel() : this(App.Current.Transcode)
    {
    }

    /// <summary>The job last clicked (null when nothing is selected); the player and metadata follow it.</summary>
    public event Action<TranscodeJobRecord?>? JobSelected;

    /// <summary>Every job in the list, in order.</summary>
    public IEnumerable<TranscodeJobRecord> AllJobs => _rows.Select(r => r.Record);

    public TranscodePanel(TranscodeService service)
    {
        InitializeComponent();
        _service = service;
        Jobs.ItemsSource = _rows;
        // Click selects one job; Ctrl adds or removes one, Shift a range. The player and metadata show the job
        // picked last; when that one is deselected, another selected job (or none).
        Jobs.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.OfType<JobRow>().LastOrDefault() is { } added)
                Show(added);
            else if (_shown == null || e.RemovedItems.Contains(_shown))
                Show(SelectedRows().LastOrDefault());
        };

        _refresh.Tick += (_, _) =>
        {
            _refresh.Stop();
            Reload();
        };
        // Store writes happen on any thread; coalesce them into one reload.
        service.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        // Also tick now and then: "x 秒前" texts and worker names change without store writes.
        new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Reload()).Start();
        App.Current.Adoptions.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });

        ConfirmItem.Click += (_, _) => ForSelected(r => r.State == JobState.Pending, service.Confirm);
        RetryItem.Click += (_, _) => ForSelected(r => r.State is JobState.Failed or JobState.Canceled, service.Retry);
        CancelItem.Click += (_, _) => ForSelected(r => !r.Record.IsFinished, service.Cancel);
        RemoveItem.Click += (_, _) => ForSelected(r => r.Record.IsFinished, service.Remove);
        UploadItem.Click += (_, _) => ForSelected(r => CanUpload(r),
            service.UploadToBucket);
        VmafItem.Click += (_, _) => ForSelected(r => r.CanConfirmVmaf, StartVmaf);
        // Stage icons: running -> pause, paused -> resume, failed -> retry.
        Jobs.AddHandler(TappedEvent, (_, e) =>
        {
            if (e.Source is not StageIcon { DataContext: StageVm { State: StageState.Running or StageState.Paused or StageState.Failed } vm } icon
                || icon.FindAncestorOfType<ListBoxItem>()?.DataContext is not JobRow row)
                return;
            e.Handled = true;
            _ = Task.Run(() =>
            {
                try
                {
                    service.ToggleStage(row.Id, vm.Stage);
                }
                catch (Exception ex)
                {
                    Log.Error("Transcode", ex.Message);
                }
            });
        });
        CopyErrorItem.Click += async (_, _) =>
        {
            var text = string.Join("\n\n", SelectedRows().Where(r => r.Error != null)
                .Select(r => $"{r.FileName}: {r.Error}" + (r.Record.ErrorLog is { } log ? "\n" + log : "")));
            if (text.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
        };
        JobMenu.Opening += (_, _) => FillPresetMenu();
        // Output settings of the video under the pointer (the last one selected).
        SettingsItem.Click += (_, _) =>
        {
            if (SelectedRows().LastOrDefault() is { } row && TopLevel.GetTopLevel(this) is Window owner)
                new TranscodeSettingsWindow(row.Record).Show(owner);
        };
        // Test encodes and the CRF of each rung (written to the plan until 开始).
        CrfItem.Click += (_, _) =>
        {
            if (SelectedRows().LastOrDefault() is { } row && TopLevel.GetTopLevel(this) is Window owner)
                new CrfWindow(row.Record).Show(owner);
        };
        LibraryItem.Click += (_, _) =>
        {
            var shas = SelectedRows().Select(r => r.Record.Sha256).ToHashSet();
            if (shas.Count > 0 && TopLevel.GetTopLevel(this) is Window owner)
                _ = AddMediaChooser.StartAsync(owner, App.Current.Libraries, null, null, preselect: shas);
        };

        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (e.DataTransfer.TryGetFiles() is not { } items)
                return;
            await AddDroppedAsync(items.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
        });

        Reload();
    }

    /// <summary>
    /// Dropped files or folders open the import window; its 确定 adds them with the default preset and selects the
    /// first one. Nothing is archived or uploaded until the user's 开始.
    /// </summary>
    public async Task AddDroppedAsync(IReadOnlyList<string> paths)
    {
        if (!await StorageRequiredDialog.CheckAsync(this))
            return;
        var files = VideoFiles(paths);
        if (files.Count == 0)
            return;
        ImportWindow.Append(files, TopLevel.GetTopLevel(this) as Window,
            chosen => AddAsync(chosen, _service.Settings.Value.FindPreset(null), confirm: false));
    }

    /// <summary>The files given and the videos inside the folders given.</summary>
    private static List<string> VideoFiles(IReadOnlyList<string> paths) => paths.SelectMany(p => Directory.Exists(p)
            ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories)
                .Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            : File.Exists(p) ? [p] : [])
        .ToList();

    private async Task AddAsync(IReadOnlyList<string> paths, TranscodePreset preset, bool confirm)
    {
        if (!await StorageRequiredDialog.CheckAsync(this))
            return;
        var files = VideoFiles(paths);
        if (files.Count == 0)
            return;
        Summary.Text = $"正在读取 {files.Count} 个文件的信息…";
        var ids = (await Task.WhenAll(files.Select(f => _service.AddFileAsync(f, preset, confirm)))).OfType<string>().ToList();
        Log.Info("Transcode", $"Added {ids.Count} of {files.Count} file(s) with preset {preset.Name}");
        Summary.Text = "";
        Reload();
        if (ids.Count == 0)
            Summary.Text = "没有可加入的视频";
        if (ids.Count > 0 && _rows.FirstOrDefault(r => r.Id == ids[0]) is { } first)
        {
            Jobs.SelectedItems?.Clear();
            Jobs.SelectedItem = first;
            Jobs.ScrollIntoView(first);
        }
    }

    private void FillPresetMenu()
    {
        PresetItem.Items.Clear();
        foreach (var preset in _service.Settings.Value.Presets)
        {
            var item = new MenuItem { Header = preset.Name };
            item.Click += (_, _) => ForSelected(r => r.State is JobState.Pending or JobState.Failed or JobState.Canceled,
                id => _service.ChangePreset(id, preset));
            PresetItem.Items.Add(item);
        }
        var editable = SelectedRows().Any(r => r.State is JobState.Pending or JobState.Failed or JobState.Canceled);
        PresetItem.IsEnabled = editable;
        SettingsItem.IsEnabled = SelectedRows().Any();
        ConfirmItem.IsEnabled = SelectedRows().Any(r => r.State == JobState.Pending);
        RetryItem.IsEnabled = SelectedRows().Any(r => r.State is JobState.Failed or JobState.Canceled);
        CancelItem.IsEnabled = SelectedRows().Any(r => !r.Record.IsFinished);
        RemoveItem.IsEnabled = SelectedRows().Any(r => r.Record.IsFinished);
        CopyErrorItem.IsEnabled = SelectedRows().Any(r => r.Error != null);
        LibraryItem.IsEnabled = SelectedRows().Count > 0;
        // Any job state; the window locates the file itself and is read-only once the encode is confirmed.
        CrfItem.IsEnabled = SelectedRows().LastOrDefault() != null;
        UploadItem.IsEnabled = SelectedRows().Any(CanUpload);
        VmafItem.IsEnabled = SelectedRows().Any(r => r.CanConfirmVmaf);
    }

    private void ConfirmVmaf(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is JobRow row)
            _ = Task.Run(() =>
            {
                try
                {
                    StartVmaf(row.Id);
                }
                catch (Exception ex)
                {
                    Log.Error("Transcode", ex.Message);
                }
            });
    }

    private void StartVmaf(string jobId) => VmafConfirmTask.Start(App.Current.Tasks, _service, jobId);

    private JobRow? _shown;

    /// <summary>Only confirmed jobs leave this computer.</summary>
    private static bool CanUpload(JobRow r) => r.Record.Stage(JobStage.Confirm).State == StageState.Done
                                               && r.Record.Stage(JobStage.Bucket).State is not (StageState.Done or StageState.Running);

    private void Show(JobRow? row)
    {
        _shown = row;
        JobSelected?.Invoke(row?.Record);
    }

    /// <summary>Selects exactly the jobs of these files (none when empty), e.g. following the 媒体库 selection.</summary>
    public void SelectFiles(IReadOnlySet<string> shas)
    {
        var rows = _rows.Where(r => shas.Contains(r.Record.Sha256)).ToList();
        if (rows.Count == 0 && SelectedRows().Count == 0)
            return;
        Jobs.SelectedItems?.Clear();
        foreach (var row in rows)
            Jobs.SelectedItems?.Add(row);
        if (rows.Count > 0)
            Jobs.ScrollIntoView(rows[0]);
    }

    private List<JobRow> SelectedRows() => Jobs.SelectedItems?.OfType<JobRow>().ToList() ?? [];

    /// <summary>Runs an action off the UI thread for each selected job that qualifies.</summary>
    private void ForSelected(Func<JobRow, bool> applies, Action<string> action)
    {
        var ids = SelectedRows().Where(applies).Select(r => r.Id).ToList();
        _ = Task.Run(() =>
        {
            foreach (var id in ids)
            {
                try
                {
                    action(id);
                }
                catch (Exception e)
                {
                    Log.Error("Transcode", e.Message);
                }
            }
        });
    }

    private void Reload()
    {
        IReadOnlyList<TranscodeJobRecord> jobs;
        Dictionary<string, string> workers;
        IReadOnlyDictionary<string, (string OutputId, IReadOnlyList<OutputVmaf> Vmaf)> vmaf;
        try
        {
            jobs = _service.Store.List();
            vmaf = _service.Store.ListVmaf();
            workers = App.Current.Workers.ListWorkers().ToDictionary(w => w.Id, w => w.Name);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Summary.Text = "读取转码列表失败：" + e.Message;
            return;
        }

        // Update rows in place so selection and scroll position survive.
        var byId = _rows.ToDictionary(r => r.Id);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var measured = vmaf.TryGetValue(job.Id, out var v) ? v : default;
            if (byId.Remove(job.Id, out var row))
            {
                row.Update(job, workers, measured);
                var index = _rows.IndexOf(row);
                if (index != i)
                    _rows.Move(index, i);
            }
            else
            {
                _rows.Insert(i, new JobRow(job, workers, measured));
            }
        }
        foreach (var gone in byId.Values)
            _rows.Remove(gone);
        // The shown job went away (selected or not): let the player and metadata let go of it.
        if (_shown != null && byId.ContainsKey(_shown.Id))
            Show(SelectedRows().LastOrDefault());

        EmptyText.IsVisible = _rows.Count == 0;
        if (!Summary.Text?.StartsWith("正在") ?? true)
            Summary.Text = string.Join(" · ", jobs.GroupBy(j => j.State).OrderBy(g => g.Key)
                .Select(g => $"{JobRow.StateName(g.Key)} {g.Count()}"));
    }
}

/// <summary>One job as shown in the list; updated in place on reload.</summary>
public sealed class JobRow : INotifyPropertyChanged
{
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#8A8A8A"));
    private static readonly IBrush Busy = new SolidColorBrush(Color.Parse("#3B82F6"));
    private static readonly IBrush Done = new SolidColorBrush(Color.Parse("#30A46C"));
    private static readonly IBrush Bad = new SolidColorBrush(Color.Parse("#E5484D"));

    private TranscodeJobRecord _record;
    private string? _worker;
    private (string? OutputId, IReadOnlyList<OutputVmaf>? Vmaf) _output;

    public JobRow(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers,
        (string? OutputId, IReadOnlyList<OutputVmaf>? Vmaf) output)
    {
        _output = output;
        _record = record;
        _worker = record.WorkerId is { } id ? workers.GetValueOrDefault(id) : null;
        SyncStages();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TranscodeJobRecord Record => _record;
    public string Id => _record.Id;
    public JobState State => _record.State;
    public string FileName => _record.FileName;
    public string Preset => _record.Preset;
    public string StateText => StateName(_record.State);
    public string? Error => _record.Error;
    public bool IsBusy => _record.State is JobState.Archiving or JobState.Running;
    public bool IsIndeterminate => IsBusy && _record.Progress == null;
    public double Percent => _record.Progress ?? 0;

    public IBrush StateBrush => _record.State switch
    {
        JobState.Archiving or JobState.Running => Busy,
        JobState.Completed => Done,
        JobState.Failed => Bad,
        _ => Muted,
    };

    public string Detail
    {
        get
        {
            var parts = new List<string> { Library.Size.Format(_record.SourceSize) };
            if (IsBusy && _record.Phase is { } phase)
                parts.Add($"{PhaseName(phase)} {_record.Progress ?? 0:0.#}%" + Speed(phase, _record.Speed));
            if (_worker != null && _record.State == JobState.Running)
                parts.Add(_worker);
            if (_record.Attempts > 1)
                parts.Add($"第 {_record.Attempts} 次");
            parts.Add(_record.FinishedAt is { } end ? $"结束 {end.ToLocalTime():MM-dd HH:mm}"
                : _record.ClaimedAt is { } claimed && _record.State == JobState.Running ? $"开始 {claimed.ToLocalTime():HH:mm}"
                : $"加入 {_record.CreatedAt.ToLocalTime():MM-dd HH:mm}");
            return string.Join(" · ", parts);
        }
    }

    private bool VmafRunning => _output.OutputId is { } id && VmafConfirmTask.IsRunning(id);

    /// <summary>The output's VMAF, or that it is being measured; null when blank.</summary>
    public string? VmafText => _output.Vmaf is { Count: > 0 } list ? OutputVmaf.Describe(list) : VmafRunning ? "正在确认 VMAF" : null;

    public string? VmafTip => _output.Vmaf is { Count: > 0 } list
        ? string.Join("\n", list.Select(v => $"{v.VideoId}：最低 {v.Min:0.0} · 平均 {v.Mean:0.0} · 最高 {v.Max:0.0}")) : null;

    public bool CanConfirmVmaf => _output is { OutputId: not null, Vmaf: null or { Count: 0 } } && !VmafRunning;

    public IReadOnlyList<StageVm> StageItems { get; private set; } = [];

    public bool ShowCanceled => _record.State == JobState.Canceled && _record.Stages.All(s => s.State != StageState.Failed);

    /// <summary>The stage shown in the bar under the row: Process > Transcode > Bucket > Archive, running or paused.</summary>
    private StageRecord? Active => new[] { JobStage.Process, JobStage.Transcode, JobStage.Bucket, JobStage.Archive }
        .Select(s => _record.Stages.FirstOrDefault(r => r.Stage == s))
        .FirstOrDefault(r => r is { State: StageState.Running or StageState.Paused });

    public bool HasActive => Active != null;
    public double ActivePercent => Active?.Progress ?? 0;
    public bool ActiveIndeterminate => Active is { Progress: null, State: StageState.Running };
    public double ActiveOpacity => Active?.State == StageState.Paused ? 0.5 : 1;

    public string SizeText => Active switch
    {
        null => "",
        { Stage: JobStage.Transcode } => _record.Duration is { } d ? FormatTime(d) : "--:--:--",
        { Total: { } total } => Library.Size.Format(total),
        _ => "",
    };

    public string RemainText
    {
        get
        {
            if (Active is not { Progress: { } p, Speed: > 0 and var speed } a)
                return "--:--:--";
            var left = 1 - Math.Clamp(p, 0, 100) / 100;
            if (a.Stage == JobStage.Transcode)
                return _record.Duration is { } d && speed > 0 ? FormatTime(d * left / speed) : "--:--:--";
            return a.Total is { } total ? FormatTime(total * left / speed) : "--:--:--";
        }
    }

    public string SpeedText => Active switch
    {
        null => "",
        { SpeedIsMultiplier: true, Speed: { } x } => $"{x:0.00}x",
        { Speed: > 0 and var bytes } => Library.Size.Format((long)bytes) + "/s",
        _ => "0B/s",
    };

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Min(Math.Max(seconds, 0), 99 * 3600 + 3599));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    private void SyncStages()
    {
        if (StageItems.Count == 0)
            StageItems = Enum.GetValues<JobStage>().Select(s => new StageVm(s)).ToList();
        foreach (var item in StageItems)
            item.Set(_record.Stages.FirstOrDefault(r => r.Stage == item.Stage));
    }

    public void Update(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers,
        (string? OutputId, IReadOnlyList<OutputVmaf>? Vmaf) output)
    {
        _output = output;
        _record = record;
        _worker = record.WorkerId is { } id ? workers.GetValueOrDefault(id) : null;
        SyncStages();
        // Everything derives from the record.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public static string StateName(JobState state) => state switch
    {
        JobState.Pending => "待开始",
        JobState.Archiving => "归档上传中",
        JobState.Queued => "等待转码节点",
        JobState.Running => "转码中",
        JobState.Completed => "已完成",
        JobState.Failed => "失败",
        JobState.Canceled => "已取消",
        _ => state.ToString(),
    };

    private static string PhaseName(string phase) => phase switch
    {
        "Archiving" => "归档",
        "Uploading" => "上传",
        "Downloading" => "下载",
        "Transcoding" => "转码",
        "Merging" => "合并",
        _ => phase,
    };

    /// <summary>ffmpeg speed factor while transcoding, bytes per second while transferring.</summary>
    private static string Speed(string phase, double? speed) => speed is not { } value ? ""
        : phase == "Transcoding" ? $" · {value:0.00}×"
        : $" · {Library.Size.Format((long)value)}/s";
}

/// <summary>One stage icon of a job row; kept per row and updated in place so animations survive reloads.</summary>
public sealed class StageVm : INotifyPropertyChanged
{
    private StageRecord? _record;

    public StageVm(JobStage stage) => Stage = stage;

    public event PropertyChangedEventHandler? PropertyChanged;

    public JobStage Stage { get; }
    public StageState State => _record?.State ?? StageState.NotStarted;
    public double? Progress => _record?.Progress;

    public static string StageName(JobStage stage) => stage switch
    {
        JobStage.Archive => "归档",
        JobStage.Confirm => "开始",
        JobStage.Bucket => "分发桶",
        JobStage.Transcode => "转码",
        _ => "资源处理",
    };

    public string Tip
    {
        get
        {
            var state = State switch
            {
                StageState.Running => "进行中",
                StageState.Paused => "已暂停",
                StageState.Done => "完成",
                StageState.Failed => "失败",
                _ => "未开始",
            };
            var text = $"{StageName(Stage)}：{state}";
            if (_record is { State: StageState.Running or StageState.Paused, Phase: { } phase })
                text += $"（{phase}）";
            if (_record is { State: StageState.Failed, Error: { } error })
                text += "\n" + error;
            return text;
        }
    }

    public void Set(StageRecord? record)
    {
        _record = record;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
