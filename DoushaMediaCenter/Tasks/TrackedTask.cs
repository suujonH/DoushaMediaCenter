using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

public enum TaskKind
{
    Hash,
    Probe,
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
}

/// <summary>
/// A unit of background work shown in the task center. Subclasses implement <see cref="ExecuteAsync"/>;
/// <see cref="TaskCenter"/> owns scheduling and state transitions. Properties change on the UI thread only.
/// </summary>
public abstract class TrackedTask : INotifyPropertyChanged
{
    private TaskState _state;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _endedAt;
    private double? _progress;
    private string? _message;
    private string? _error;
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

    public TaskState State { get => _state; private set => Set(ref _state, value, nameof(IsActive)); }
    public DateTimeOffset? StartedAt { get => _startedAt; private set => Set(ref _startedAt, value); }
    public DateTimeOffset? EndedAt { get => _endedAt; private set => Set(ref _endedAt, value, nameof(Duration)); }

    /// <summary>0..1, or null while the amount of work is unknown.</summary>
    public double? Progress { get => _progress; private set => Set(ref _progress, value, nameof(HasProgress)); }

    /// <summary>Live status text, e.g. "1.2 GB / 6.9 GB · 850 MB/s".</summary>
    public string? Message { get => _message; private set => Set(ref _message, value); }

    public string? Error { get => _error; private set => Set(ref _error, value); }

    public bool HasProgress => _progress.HasValue;
    public bool IsActive => _state is TaskState.Queued or TaskState.Running;
    public TimeSpan? Duration => _startedAt.HasValue && _endedAt.HasValue ? _endedAt - _startedAt : null;

    /// <summary>Completes with the final state; lets follow-up work start after this task.</summary>
    public Task<TaskState> Completion => _completion.Task;

    internal CancellationTokenSource Cancellation { get; } = new();

    public void Cancel() => Cancellation.Cancel();

    /// <summary>Runs on a thread-pool thread; report through <paramref name="progress"/>, honour the token.</summary>
    protected internal abstract Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken);

    internal void MarkRunning() => Dispatcher.UIThread.Post(() =>
    {
        State = TaskState.Running;
        StartedAt = DateTimeOffset.Now;
    });

    internal void MarkFinished(TaskState state, string? error = null) => Dispatcher.UIThread.Post(() =>
    {
        State = state;
        EndedAt = DateTimeOffset.Now;
        Error = error;
        if (state == TaskState.Completed)
            Progress = 1;
        _completion.TrySetResult(state);
    });

    internal void ApplyProgress(double? progress, string? message)
    {
        // Ignore late reports that arrive after the task has finished.
        if (!IsActive)
            return;
        Progress = progress;
        Message = message;
    }

    private void Set<T>(ref T field, T value, string? alsoChanged = null, [CallerMemberName] string? name = null)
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
