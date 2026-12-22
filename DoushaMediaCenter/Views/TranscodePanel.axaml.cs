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
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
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

    /// <summary>Every job in order, also those the 媒体库 choice leaves out of the list.</summary>
    public IEnumerable<TranscodeJobRecord> AllJobs => _jobs;

    private IReadOnlyList<TranscodeJobRecord> _jobs = [];

    // What 媒体库 limits the list to; null = everything.
    private LibraryScope? _scope;

    /// <summary>The user wants the whole list back.</summary>
    public event Action? ShowAllRequested;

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

        _refresh.Tick += async (_, _) =>
        {
            if (_reading)
                return;
            _refresh.Stop();
            await ReloadAsync();
        };
        // Store writes happen on any thread; coalesce them into one reload.
        service.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        // Also tick now and then: "x 秒前" texts and worker names change without store writes.
        new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => _ = ReloadAsync()).Start();
        App.Current.Libraries.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });
        App.Current.Adoptions.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_refresh.IsEnabled)
                _refresh.Start();
        });

        ShowAllButton.Click += (_, _) => ShowAll();
        DeleteItem.Click += async (_, _) => await DeleteAsync();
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
        // The shown job clicked again: 媒体库 may have moved on to something else.
        Jobs.AddHandler(TappedEvent, (_, e) =>
        {
            if (_shown != null && (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext == _shown)
                JobSelected?.Invoke(_shown.Record);
        });
        JobMenu.Opening += (_, _) =>
        {
            DeleteItem.IsEnabled = SelectedRows().Count > 0;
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
            chosen => AddAsync(chosen, _service.Settings.Value.FindPreset(null), confirm: true));
    }

    /// <summary>The import window for files that are in 媒体库 already.</summary>
    public void SetBitrate(IReadOnlyList<string> paths) => _ = AddDroppedAsync(paths);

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
        // What was just added must be seen.
        if (ids.Count > 0 && _rows.All(r => r.Id != ids[0]))
            ShowAll();
        if (ids.Count > 0 && _rows.FirstOrDefault(r => r.Id == ids[0]) is { } first)
        {
            Jobs.SelectedItems?.Clear();
            Jobs.SelectedItem = first;
            Jobs.ScrollIntoView(first);
        }
    }

    /// <summary>删除 of the selected videos, with their library items.</summary>
    private async Task DeleteAsync()
    {
        var files = SelectedRows().Select(r => r.Record).DistinctBy(r => r.Sha256).ToList();
        if (files.Count > 0 && TopLevel.GetTopLevel(this) is Window owner)
            await DeleteVideos.FilesAsync(owner, files.Count == 1 ? $"“{files[0].FileName}”" : $"选中的 {files.Count} 个视频", files.Select(f => f.Sha256).ToList());
    }

    private JobRow? _shown;

    private void Show(JobRow? row)
    {
        _shown = row;
        JobSelected?.Invoke(row?.Record);
    }

    /// <summary>
    /// Lists only the jobs of these files (null = all), following the 媒体库 choice. <paramref name="file"/>, the video
    /// chosen there, is selected (nothing is, when it has no job).
    /// </summary>
    public void ShowOnly(LibraryScope? scope, string? file = null)
    {
        _scope = scope;
        ShowAllButton.IsVisible = scope != null;
        Reload();
        if (file != null)
        {
            if (_shown?.Record.Sha256 == file && SelectedRows().Count == 1)
                return;
            Jobs.SelectedItems?.Clear();
            if (_rows.FirstOrDefault(r => r.Record.Sha256 == file) is { } chosen)
            {
                Jobs.SelectedItem = chosen;
                Jobs.ScrollIntoView(chosen);
            }
        }
    }

    public void ClearSelection() => Jobs.SelectedItems?.Clear();

    private void ShowAll()
    {
        ShowOnly(null);
        ShowAllRequested?.Invoke();
    }

    private List<JobRow> SelectedRows() => Jobs.SelectedItems?.OfType<JobRow>().ToList() ?? [];

    /// <summary>Size bars by output id. Outputs never change, so each is read once.</summary>
    private readonly Dictionary<string, IReadOnlyList<StreamBar>> _bars = [];
    private readonly HashSet<string> _barsRequested = [];

    private async Task LoadBarsAsync(List<(string Sha, string Output)> wanted)
    {
        var reader = new StreamBarReader(App.Current.Database, QualityStore.Default, Library.PacketSizeStore.Default);
        var read = await Task.Run(() =>
        {
            var list = new List<(string Output, IReadOnlyList<StreamBar> Bars)>();
            foreach (var (sha, output) in wanted)
            {
                try
                {
                    list.Add((output, reader.Read(sha, output)));
                }
                catch (Exception e)
                {
                    Log.Warning("Transcode", $"读取流媒体大小失败：{e.Message}");
                }
            }
            return list;
        });
        foreach (var (output, bars) in read)
            _bars[output] = bars;
        if (read.Count > 0)
            Reload();
    }

    private sealed record JobContent(IReadOnlyList<TranscodeJobRecord> Jobs, IReadOnlyDictionary<string, (string OutputId, IReadOnlyList<OutputVmaf> Vmaf)> Vmaf,
        IReadOnlyDictionary<string, (string? OutputId, IReadOnlyList<StreamTag> Tags)> Streams, IReadOnlySet<string> Filed, Dictionary<string, string> Workers);

    private bool _reading;

    private JobContent Read() => new(_service.Store.List(), _service.Store.ListVmaf(), _service.Store.ListStreams(), App.Current.Libraries.Store.FiledFiles(),
        App.Current.Workers.ListWorkers().ToDictionary(w => w.Id, w => w.Name));

    /// <summary>Reads in the background: a read waits while something is being saved.</summary>
    private async Task ReloadAsync()
    {
        if (_reading)
            return;
        _reading = true;
        try
        {
            Show(await Task.Run(Read));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Summary.Text = "读取转码列表失败：" + e.Message;
        }
        finally
        {
            _reading = false;
        }
    }

    private void Reload()
    {
        try
        {
            Show(Read());
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            Summary.Text = "读取转码列表失败：" + e.Message;
        }
    }

    private void Show(JobContent content)
    {
        (_jobs, var vmaf, var streams, var filed, var workers) = content;
        var jobs = _scope is { } scope ? _jobs.Where(j => scope.Contains(j.Sha256)).ToList() : _jobs;

        var wanted = new List<(string Sha, string Output)>();
        // Update rows in place so selection and scroll position survive.
        var byId = _rows.ToDictionary(r => r.Id);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var waits = _service.WaitsForLibrary(job, filed);
            var measured = vmaf.TryGetValue(job.Id, out var v) ? v : default;
            IReadOnlyList<StreamTag> tags = [];
            IReadOnlyList<StreamBar> bars = [];
            if (streams.TryGetValue(job.Sha256, out var stream))
            {
                tags = stream.Tags;
                if (stream.OutputId is { } output)
                {
                    if (_bars.TryGetValue(output, out var known))
                        bars = known;
                    else if (_barsRequested.Add(output))
                        wanted.Add((job.Sha256, output));
                }
            }
            if (byId.Remove(job.Id, out var row))
            {
                row.Update(job, workers, measured, tags, bars, EncodeRate(job), waits);
                var index = _rows.IndexOf(row);
                if (index != i)
                    _rows.Move(index, i);
            }
            else
            {
                _rows.Insert(i, new JobRow(job, workers, measured, tags, bars, EncodeRate(job), waits));
            }
        }
        foreach (var gone in byId.Values)
            _rows.Remove(gone);
        // The shown job went away (selected or not): let the player and metadata let go of it.
        if (_shown != null && byId.ContainsKey(_shown.Id))
            Show(SelectedRows().LastOrDefault());

        if (wanted.Count > 0)
            _ = LoadBarsAsync(wanted);
        EmptyText.IsVisible = _rows.Count == 0;
        EmptyText.Text = _scope != null && _jobs.Count > 0 ? "这里没有视频" : "把视频文件拖到这里";
        if (!Summary.Text?.StartsWith("正在") ?? true)
            Summary.Text = JobSummary.Of(jobs, j => _service.WaitsForLibrary(j, filed));
    }

    /// <summary>How fast the job is encoded on this computer right now; null if it is not, or a worker does it (Running).</summary>
    private static (double? Speed, double? Fps) EncodeRate(TranscodeJobRecord job) =>
        job.State != JobState.Running && job.Stage(JobStage.Transcode).State == StageState.Running
            && QualityProbeTask.ActiveOf(job.Sha256).FirstOrDefault(t => t.Scope == ProbeScope.Full) is { } task ? (task.Live.Rate, task.Fps) : default;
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
    private (double? Speed, double? Fps) _rate;
    private bool _waits;

    /// <param name="rate">Realtime multiplier of the last second and converted frame rate, when encoded on this computer.</param>
    /// <param name="waits">Goes on once the file is in a library.</param>
    public JobRow(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers,
        (string? OutputId, IReadOnlyList<OutputVmaf>? Vmaf) output, IReadOnlyList<StreamTag> streams, IReadOnlyList<StreamBar> bars,
        (double? Speed, double? Fps) rate = default, bool waits = false)
    {
        _rate = rate;
        _waits = waits;
        _output = output;
        Streams = streams;
        Bars = bars;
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
            var parts = new List<string>();
            if (_waits)
                parts.Add(StreamingTarget.Waiting);
            // The bars, or archiving and uploading under the progress bar, show a size already.
            if (!HasBars && Active is not { Stage: not JobStage.Transcode, Total: not null })
                parts.Add(Library.Size.Format(_record.SourceSize));
            if (IsBusy && _record.Phase is { } phase)
                parts.Add($"{PhaseName(phase)} {_record.Progress ?? 0:0.#}%" + Speed(phase, _record.Speed));
            if (_worker != null && _record.State == JobState.Running)
                parts.Add(_worker);
            if (_record.Attempts > 1)
                parts.Add($"第 {_record.Attempts} 次");
            if (_record.FrameRate is > 0 and var fps)
                parts.Add(fps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "fps");
            if (_record.FinishedAt == null && _record.ClaimedAt is { } claimed && _record.State == JobState.Running)
                parts.Add($"开始 {claimed.ToLocalTime():HH:mm}");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>The output's VMAF; null when blank or shown with the bars.</summary>
    public string? VmafText => HasBars ? null : _output.Vmaf is { Count: > 0 } list ? OutputVmaf.Describe(list) : null;

    public string? VmafTip => _output.Vmaf is { Count: > 0 } list
        ? string.Join("\n", list.Select(v => $"{v.VideoId}：最低 {v.Min:0.0} · 平均 {v.Mean:0.0} · 最高 {v.Max:0.0}")) : null;

    /// <summary>What the file's current stream offers, shown as tags under the row.</summary>
    public IReadOnlyList<StreamTag> Streams { get; private set; }

    public bool HasStreams => Streams.Count > 0;

    /// <summary>Sizes of the original and the current stream's renditions.</summary>
    public IReadOnlyList<StreamBar> Bars { get; private set; }

    public bool HasBars => Bars.Count > 0;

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

    /// <summary>The last second's. Only an encode's own speed is an average, which the remaining time goes by.</summary>
    public string SpeedText => Active switch
    {
        null => "",
        { SpeedIsMultiplier: true } a => RateText(a.State == StageState.Paused ? 0 : _rate.Speed ?? a.Speed ?? 0, _rate.Fps ?? _record.FrameRate),
        { Speed: > 0 and var bytes } => Library.Size.Format((long)bytes) + "/s",
        _ => "0B/s",
    };

    /// <summary>"72fps(3.02x)", or "3.02x" when the source's frame rate is unknown.</summary>
    internal static string RateText(double speed, double? frameRate) =>
        frameRate is > 0 and var fps ? $"{speed * fps:0}fps({speed:0.00}x)" : $"{speed:0.00}x";

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Min(Math.Max(seconds, 0), 99 * 3600 + 3599));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    private void SyncStages()
    {
        var waiting = !_waits ? (JobStage?)null
            : _record.Stage(JobStage.Transcode).State == StageState.Done ? JobStage.Process
            : _record.Stage(JobStage.Bucket).State == StageState.Done ? JobStage.Transcode : JobStage.Bucket;
        if (StageItems.Count == 0)
            StageItems = Enum.GetValues<JobStage>().Select(s => new StageVm(s)).ToList();
        foreach (var item in StageItems)
            item.Set(_record.Stages.FirstOrDefault(r => r.Stage == item.Stage), item.Stage == waiting);
    }

    public void Update(TranscodeJobRecord record, IReadOnlyDictionary<string, string> workers,
        (string? OutputId, IReadOnlyList<OutputVmaf>? Vmaf) output, IReadOnlyList<StreamTag> streams, IReadOnlyList<StreamBar> bars,
        (double? Speed, double? Fps) rate = default, bool waits = false)
    {
        _rate = rate;
        _waits = waits;
        _output = output;
        Streams = streams;
        Bars = bars;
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
    private bool _waits;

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
                _ => _waits ? StreamingTarget.Waiting : "未开始",
            };
            var text = $"{StageName(Stage)}：{state}";
            if (_record is { State: StageState.Running or StageState.Paused, Phase: { } phase })
                text += $"（{phase}）";
            if (_record is { State: StageState.Failed, Error: { } error })
                text += "\n" + error;
            return text;
        }
    }

    /// <param name="waits">Starts once the file is in a library.</param>
    public void Set(StageRecord? record, bool waits = false)
    {
        _waits = waits;
        _record = record;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
