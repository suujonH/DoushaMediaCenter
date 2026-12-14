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

    /// <summary>A file was replaced by its processed version (new hash): the job to show again.</summary>
    public event Action<TranscodeJobRecord>? JobReplaced;

    /// <summary>The edit window is about to open (the main player should pause).</summary>
    public event Action? EditOpening;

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

        ConfirmItem.Click += (_, _) => ForSelected(r => r.State == JobState.Pending && !r.EditPending, service.Confirm);
        RetryItem.Click += (_, _) => ForSelected(r => r.State is JobState.Failed or JobState.Canceled && !r.EditPending, service.Retry);
        CancelItem.Click += (_, _) => ForSelected(r => !r.Record.IsFinished, service.Cancel);
        RemoveItem.Click += (_, _) => ForSelected(r => r.Record.IsFinished, service.Remove);
        UploadItem.Click += (_, _) => ForSelected(r => r.Record.Stage(JobStage.Bucket).State is not (StageState.Done or StageState.Running) && !r.EditPending,
            service.UploadToBucket);
        DiscardEditItem.Click += async (_, _) =>
        {
            var rows = SelectedRows().Where(r => r.EditPending && !EditWindow.IsOpen(r.Record.Sha256)).ToList();
            if (rows.Count == 0 || TopLevel.GetTopLevel(this) is not Window owner)
                return;
            var text = rows.Count == 1 ? $"放弃「{rows[0].FileName}」的编辑？选区和训练结果都会删除。" : $"放弃 {rows.Count} 个文件的编辑？选区和训练结果都会删除。";
            if (!await new ConfirmDialog("放弃编辑", text, "放弃").ShowDialog<bool>(owner))
                return;
            var shas = rows.Select(r => r.Record.Sha256).ToList();
            _ = Task.Run(() => shas.ForEach(App.Current.Edit.Sessions.Delete));
        };
        // Saving or discarding edits greys rows out or back in.
        App.Current.Edit.Sessions.Changed += _ => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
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
        ProcessItem.Click += (_, _) =>
        {
            if (SelectedRows().LastOrDefault() is { } row && TopLevel.GetTopLevel(this) is Window owner)
            {
                EditOpening?.Invoke();
                new EditWindow(row.Record, job => JobReplaced?.Invoke(job)).Show(owner);
            }
        };
        LibraryItem.Click += (_, _) =>
        {
            var shas = SelectedRows().Select(r => r.Record.Sha256).ToHashSet();
            if (shas.Count > 0 && TopLevel.GetTopLevel(this) is Window owner)
                new AddMediaWindow(App.Current.Libraries, null, null, preselect: shas).Show(owner);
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
    /// Adds dropped files or folders with the default preset and selects the first one added. Only archiving starts
    /// by itself; 确认编码 is always the user's.
    /// </summary>
    public Task AddDroppedAsync(IReadOnlyList<string> paths) =>
        AddAsync(paths, _service.Settings.Value.FindPreset(null), confirm: false);

    private async Task AddAsync(IReadOnlyList<string> paths, TranscodePreset preset, bool confirm)
    {
        if (!await StorageRequiredDialog.CheckAsync(this))
            return;
        // Folders add the videos inside them.
        var files = paths.SelectMany(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories)
                    .Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                : File.Exists(p) ? [p] : [])
            .ToList();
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
        ConfirmItem.IsEnabled = SelectedRows().Any(r => r.State == JobState.Pending && !r.EditPending);
        RetryItem.IsEnabled = SelectedRows().Any(r => r.State is JobState.Failed or JobState.Canceled && !r.EditPending);
        DiscardEditItem.IsVisible = SelectedRows().Any(r => r.EditPending);
        DiscardEditItem.IsEnabled = SelectedRows().Any(r => r.EditPending && !EditWindow.IsOpen(r.Record.Sha256));
        CancelItem.IsEnabled = SelectedRows().Any(r => !r.Record.IsFinished);
        RemoveItem.IsEnabled = SelectedRows().Any(r => r.Record.IsFinished);
        CopyErrorItem.IsEnabled = SelectedRows().Any(r => r.Error != null);
        LibraryItem.IsEnabled = SelectedRows().Count > 0;
        // Any job state; the window locates the file itself (no NAS access here).
        ProcessItem.IsEnabled = SelectedRows().LastOrDefault() != null;
        UploadItem.IsEnabled = SelectedRows().Any(r => r.Record.Stage(JobStage.Bucket).State is not (StageState.Done or StageState.Running) && !r.EditPending);
    }

    private JobRow? _shown;

    private void Show(JobRow? row)
    {
        _shown = row;
        JobSelected?.Invoke(row?.Record);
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
        try
        {
            jobs = _service.Store.List();
            workers = App.Current.Workers.ListWorkers().ToDictionary(w => w.Id, w => w.Name);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Summary.Text = "读取转码列表失败：" + e.Message;
            return;
        }

        var sessions = App.Current.Edit.Sessions;
        bool pending(string sha)
        {
            try
            {
                return sessions.HasPendingEdits(sha);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Update rows in place so selection and scroll position survive.
        var byId = _rows.ToDictionary(r => r.Id);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (byId.Remove(job.Id, out var row))
            {
                row.Update(job, workers, pending(job.Sha256));
                var index = _rows.IndexOf(row);
                if (index != i)
                    _rows.Move(index, i);
            }
            else
            {
                _rows.Insert(i, new JobRow(job, workers, pending(job.Sha256)));
            }
        }
        foreach (var gone in byId.Values)
            _rows.Remove(gone);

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

    public JobRow(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers, bool editPending)
    {
        _record = record;
        EditPending = editPending;
        _worker = record.WorkerId is { } id ? workers.GetValueOrDefault(id) : null;
        SyncStages();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TranscodeJobRecord Record => _record;
    /// <summary>Edits not output yet: shown grey, not queued until output or discarded.</summary>
    public bool EditPending { get; private set; }
    public double RowOpacity => EditPending ? 0.45 : 1;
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
            if (EditPending)
                parts.Insert(0, "编辑未输出");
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

    public void Update(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers, bool editPending)
    {
        _record = record;
        EditPending = editPending;
        _worker = record.WorkerId is { } id ? workers.GetValueOrDefault(id) : null;
        SyncStages();
        // Everything derives from the record.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public static string StateName(JobState state) => state switch
    {
        JobState.Pending => "待确认",
        JobState.Archiving => "归档上传中",
        JobState.Queued => "等待 Worker",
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
        JobStage.Confirm => "已确认",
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
