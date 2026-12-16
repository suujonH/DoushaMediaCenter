using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

public enum TaskKind
{
    Metadata,
    Hash,
    Probe,
    Analyze,
    Extract,
    Save,
    Upload,
    Scrape,
    Download,
    Transcode,
    Encode,
}

public enum TaskState
{
    Queued,
    Running,
    Completed,
    Failed,
    Canceled,

    /// <summary>Not run because a task it depends on failed or was canceled.</summary>
    Skipped,
}

public enum TaskPriority
{
    Normal,
    High,
}

/// <summary>
/// A unit of background work shown in the task center. Leaf tasks implement <see cref="ExecuteAsync"/> and declare
/// the resource pools they need (<see cref="Pools"/>) and the sibling tasks they wait for (<see cref="DependsOn"/>);
/// a <see cref="TaskGroup"/> only aggregates its children. <see cref="SlotScheduler"/> owns scheduling and state
/// transitions. Bindable properties change on the UI thread only.
/// </summary>
public abstract class TrackedTask : INotifyPropertyChanged
{
    private TaskState _state;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _endedAt;
    private double? _progress;
    private string? _message;
    private string? _error;
    private string? _waitReason;
    private readonly List<TrackedTask> _dependsOn = [];
    private readonly TaskCompletionSource<TaskState> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected TrackedTask(TaskKind kind, string title)
    {
        Kind = kind;
        Title = title;
        CreatedAt = DateTimeOffset.Now;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; } = Guid.NewGuid();
    public TaskKind Kind { get; }
    public string Title { get; }
    public DateTimeOffset CreatedAt { get; }
    public TaskPriority Priority { get; init; }

    /// <summary>File name of the media the task works on; null if it is about none.</summary>
    public virtual string? MediaName => null;

    /// <summary>The content of that media; null while not hashed yet. Tasks of one media share a row in the task center.</summary>
    public virtual string? MediaSha256 => null;

    /// <summary>What the task does to its media, shown under the file name.</summary>
    public virtual string StageName => Title;

    /// <summary>A new stage replaces a finished one of the media with the same key.</summary>
    internal virtual string StageKey => StageName;

    /// <summary>The group this task belongs to, or null for a top-level task.</summary>
    public TaskGroup? Parent { get; internal set; }

    /// <summary>Names of the resource pools (see <see cref="ResourcePools"/>) held while running; all or none.</summary>
    public virtual IReadOnlyList<string> Pools => [];

    /// <summary>Tasks that must complete first. Set before the task is submitted.</summary>
    public IReadOnlyList<TrackedTask> DependsOn => _dependsOn;

    /// <summary>Relative amount of work, used to weight the progress of the parent group (e.g. bytes read).</summary>
    public virtual double Weight => 1;

    public TaskState State { get => _state; private set => Set(ref _state, value, nameof(IsActive)); }
    public DateTimeOffset? StartedAt { get => _startedAt; private set => Set(ref _startedAt, value); }
    public DateTimeOffset? EndedAt { get => _endedAt; private set => Set(ref _endedAt, value, nameof(Duration)); }

    /// <summary>0..1, or null while the amount of work is unknown.</summary>
    public double? Progress { get => _progress; protected set => Set(ref _progress, value, nameof(HasProgress)); }

    /// <summary>Live status text, e.g. "1.2 GB / 6.9 GB · 850 MB/s".</summary>
    public string? Message { get => _message; protected set => Set(ref _message, value); }

    public string? Error { get => _error; private set => Set(ref _error, value); }

    /// <summary>Why a queued task has not started, e.g. "等待：编码 1/1". Null otherwise.</summary>
    public string? WaitReason { get => _waitReason; private set => Set(ref _waitReason, value); }

    public bool HasProgress => _progress.HasValue;
    public bool IsActive => _state is TaskState.Queued or TaskState.Running;
    public TimeSpan? Duration => _startedAt.HasValue && _endedAt.HasValue ? _endedAt - _startedAt : null;

    /// <summary>Completes with the final state; lets follow-up work start after this task.</summary>
    public Task<TaskState> Completion => _completion.Task;

    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Scheduler bookkeeping; guarded by the scheduler's lock, independent of the UI-thread properties.</summary>
    internal TaskState ScheduledState { get; set; }

    /// <summary>The failure message, set with <see cref="ScheduledState"/> (Error is only updated later on the UI thread).</summary>
    internal string? ScheduledError { get; set; }
    internal long Sequence { get; set; }
    internal DateTime? ReadySince { get; set; }
    internal string? PendingWaitReason { get; set; }

    public void Cancel() => Cancellation.Cancel();

    /// <summary>Adds a task that must complete before this one starts.</summary>
    public TrackedTask After(params TrackedTask[] tasks)
    {
        _dependsOn.AddRange(tasks);
        return this;
    }

    /// <summary>Runs on a thread-pool thread; report through <paramref name="progress"/>, honour the token.</summary>
    protected internal abstract Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken);

    internal void MarkRunning() => Dispatcher.UIThread.Post(ApplyRunning);

    internal void MarkFinished(TaskState state, string? error = null) => Dispatcher.UIThread.Post(() => ApplyFinished(state, error));

    internal void ApplyRunning()
    {
        State = TaskState.Running;
        StartedAt ??= DateTimeOffset.Now;
        WaitReason = null;
    }

    internal void ApplyFinished(TaskState state, string? error = null)
    {
        State = state;
        EndedAt = DateTimeOffset.Now;
        Error = error;
        WaitReason = null;
        if (state == TaskState.Completed)
            Progress = 1;
        _completion.TrySetResult(state);
    }

    internal void ShowWaitReason(string? reason) => Dispatcher.UIThread.Post(() =>
    {
        if (State == TaskState.Queued)
            WaitReason = reason;
    });

    internal void ApplyProgress(double? progress, string? message)
    {
        // Ignore late reports that arrive after the task has finished.
        if (!IsActive)
            return;
        Progress = progress;
        Message = message;
    }

    protected void Set<T>(ref T field, T value, string? alsoChanged = null, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (alsoChanged != null)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(alsoChanged));
    }
}

/// <summary>Progress sink handed to a running task; throttles UI updates.</summary>
public sealed class TaskProgress
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private readonly TrackedTask _task;
    private readonly object _gate = new();
    private double? _progress;
    private string? _message;
    private bool _posted;
    private DateTime _lastPost = DateTime.MinValue;

    internal TaskProgress(TrackedTask task) => _task = task;

    public void Report(double? progress, string? message = null)
    {
        lock (_gate)
        {
            _progress = progress;
            _message = message;
            if (_posted || DateTime.UtcNow - _lastPost < Interval)
                return;
            _posted = true;
            _lastPost = DateTime.UtcNow;
        }
        Dispatcher.UIThread.Post(Flush);
    }

    /// <summary>Pushes the latest report now, bypassing the throttle.</summary>
    internal void Flush()
    {
        double? progress;
        string? message;
        lock (_gate)
        {
            progress = _progress;
            message = _message;
            _posted = false;
        }
        _task.ApplyProgress(progress, message);
    }
}
