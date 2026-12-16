using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// What the task center shows: one row per media (by content), with everything done to it as its stages, whichever task
/// they belong to. A task about no media has a row of its own. Scheduling knows nothing of this. UI thread only.
/// </summary>
public sealed class TaskBoard
{
    /// <summary>How long a row whose stages have all completed still counts as running: the next stage usually follows at once.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(4);

    // Submitted tasks and stages, with the row they are in.
    private readonly Dictionary<TrackedTask, TaskRow> _rowOf = [];

    /// <summary>Running, then queued (next one first), then finished (latest first).</summary>
    public ObservableCollection<TaskRow> Rows { get; } = [];

    /// <summary>Replaceable in tests.</summary>
    internal Action<TimeSpan, Action> Later { get; set; } = (delay, action) => DispatcherTimer.RunOnce(action, delay);
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    public void Add(TrackedTask task)
    {
        var row = Find(task.MediaSha256);
        if (row == null)
        {
            row = new TaskRow(task.MediaName ?? task.Title, task.MediaSha256, task.CreatedAt);
            Rows.Insert(Position(Rows.Select(r => r.Key), row.Key), row);
        }
        _rowOf[task] = row;
        if (task is TaskGroup group)
        {
            foreach (var child in group.Children)
                AddStage(row, child);
            group.Children.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Add || !_rowOf.TryGetValue(group, out var current))
                    return;
                foreach (TrackedTask child in e.NewItems!)
                    AddStage(current, child);
                Refresh(current);
            };
        }
        else
            AddStage(row, task);
        Refresh(row);
    }

    /// <summary>Whether a row shows the submitted task (one that was done again since is gone).</summary>
    public bool Contains(TrackedTask task) => _rowOf.ContainsKey(task);

    /// <summary>Removes the finished rows.</summary>
    public void ClearFinished()
    {
        var gone = Rows.Where(r => !r.IsActive).ToHashSet();
        foreach (var task in _rowOf.Where(p => gone.Contains(p.Value)).Select(p => p.Key).ToList())
        {
            task.PropertyChanged -= OnStageChanged;
            _rowOf.Remove(task);
        }
        foreach (var row in gone)
            Rows.Remove(row);
    }

    private TaskRow? Find(string? sha256) => sha256 == null ? null : Rows.FirstOrDefault(r => r.Sha256 == sha256);

    private void AddStage(TaskRow row, TrackedTask stage)
    {
        // Done again (a retry, another quality): the earlier run no longer tells how the media stands.
        foreach (var old in row.Stages.Where(s => !s.IsActive && s.StageKey == stage.StageKey).ToList())
        {
            old.PropertyChanged -= OnStageChanged;
            row.Stages.Remove(old);
            _rowOf.Remove(old);
        }
        row.Stages.Add(stage);
        _rowOf[stage] = row;
        stage.PropertyChanged += OnStageChanged;
    }

    private void OnStageChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Not State: StartedAt or EndedAt follows right after it.
        if (sender is not TrackedTask stage || !_rowOf.TryGetValue(stage, out var row)
            || e.PropertyName is not (nameof(TrackedTask.StartedAt) or nameof(TrackedTask.EndedAt) or nameof(TrackedTask.Progress)
                or nameof(TrackedTask.Message) or nameof(TrackedTask.WaitReason) or nameof(TrackedTask.Error)))
            return;
        if (row.Sha256 == null && (stage.Parent ?? stage).MediaSha256 is { } sha)
            row = Identify(row, sha);
        Refresh(row);
    }

    /// <summary>The file's hash is known now: its row joins the one the same content already has.</summary>
    private TaskRow Identify(TaskRow row, string sha256)
    {
        if (Find(sha256) is not { } existing)
        {
            row.Sha256 = sha256;
            return row;
        }
        Rows.Remove(row);
        foreach (var stage in row.Stages.ToList())
        {
            stage.PropertyChanged -= OnStageChanged;
            AddStage(existing, stage);
        }
        foreach (var task in _rowOf.Where(p => p.Value == row).Select(p => p.Key).ToList())
            _rowOf[task] = existing;
        return existing;
    }

    private void Refresh(TaskRow row)
    {
        var from = Rows.IndexOf(row);
        if (from < 0)
            return;
        var now = Now();
        if (row.Update(now) is { } wait && !row.Settling)
        {
            row.Settling = true;
            Later(wait, () =>
            {
                row.Settling = false;
                Refresh(row);
            });
        }
        var to = Position(Rows.Where(r => r != row).Select(r => r.Key), row.Key);
        if (to != from)
            Rows.Move(from, to);
    }

    /// <summary>Where the key belongs in the sorted keys; after equal ones.</summary>
    private static int Position(IEnumerable<SortKey> sorted, SortKey key) => sorted.TakeWhile(k => k.CompareTo(key) <= 0).Count();

    /// <summary>Sorts ascending.</summary>
    internal readonly record struct SortKey(int Group, int Priority, long Time) : IComparable<SortKey>
    {
        public int CompareTo(SortKey other) => (Group, Priority, Time).CompareTo((other.Group, other.Priority, other.Time));
    }
}

/// <summary>One media in the task center: its state, progress and message follow from its stages.</summary>
public sealed class TaskRow(string title, string? sha256, DateTimeOffset createdAt) : INotifyPropertyChanged
{
    private TaskKind _kind;
    private TaskState _state;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _endedAt;
    private double? _progress;
    private string? _message;
    private string? _error;
    private bool _canCancel;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = title;

    /// <summary>Null while the content is not hashed yet, and for a task about no media.</summary>
    public string? Sha256 { get; internal set; } = sha256;

    public DateTimeOffset CreatedAt { get; } = createdAt;

    /// <summary>In the order they were added.</summary>
    public ObservableCollection<TrackedTask> Stages { get; } = [];

    /// <summary>Of the stage at work (or the last one).</summary>
    public TaskKind Kind { get => _kind; private set => Set(ref _kind, value); }

    public TaskState State { get => _state; private set => Set(ref _state, value, nameof(IsActive)); }
    public DateTimeOffset? StartedAt { get => _startedAt; private set => Set(ref _startedAt, value); }
    public DateTimeOffset? EndedAt { get => _endedAt; private set => Set(ref _endedAt, value); }
    public double? Progress { get => _progress; private set => Set(ref _progress, value, nameof(HasProgress)); }
    public string? Message { get => _message; private set => Set(ref _message, value); }
    public string? Error { get => _error; private set => Set(ref _error, value); }
    public bool CanCancel { get => _canCancel; private set => Set(ref _canCancel, value); }

    public bool HasProgress => _progress.HasValue;
    public bool IsActive => _state is TaskState.Queued or TaskState.Running;

    /// <summary>Unfolded by the user; kept here because a move in the list makes a new view.</summary>
    public bool IsExpanded { get; set; }

    internal bool Settling { get; set; }

    internal TaskBoard.SortKey Key { get; private set; } = new(1, 0, createdAt.UtcTicks);

    /// <summary>Cancels every stage that has not finished.</summary>
    public void Cancel()
    {
        foreach (var stage in Stages.Where(s => s.IsActive).ToList())
            stage.Cancel();
    }

    /// <summary>Takes over what the stages say. Returns when to look again, if the row only waits for a possible next stage.</summary>
    internal TimeSpan? Update(DateTimeOffset now)
    {
        TimeSpan? wait = null;
        var running = Stages.Where(s => s.State == TaskState.Running).ToList();
        var queued = Stages.Where(s => s.State == TaskState.Queued).OrderByDescending(s => s.Priority).ThenBy(s => s.CreatedAt).FirstOrDefault();
        var failed = Stages.LastOrDefault(s => s.State == TaskState.Failed);
        var last = Stages.Where(s => s.State == TaskState.Completed).MaxBy(s => s.EndedAt);
        var ended = Stages.Max(s => s.EndedAt);

        var state = running.Count > 0 ? TaskState.Running
            : queued != null || Stages.Count == 0 ? TaskState.Queued
            : failed != null ? TaskState.Failed
            : Stages.Any(s => s.State is TaskState.Canceled or TaskState.Skipped) ? TaskState.Canceled
            : TaskState.Completed;
        if (state == TaskState.Completed && IsActive && ended + TaskBoard.Settle - now is { } left && left > TimeSpan.Zero)
        {
            state = TaskState.Running;
            wait = left;
        }

        var shown = running.FirstOrDefault() ?? queued ?? failed ?? last ?? Stages.LastOrDefault();
        if (shown != null)
            Kind = shown.Kind;
        Message = running.Count > 0 ? string.Join("　", running.Select(s => Describe(s, s.Message)))
            : queued != null ? Describe(queued, queued.WaitReason)
            : shown != null ? Describe(shown, shown.Message) : null;
        Error = failed != null ? Describe(failed, failed.Error) : null;
        Progress = running.Count > 0 ? running[0].Progress : queued != null ? 0 : 1;
        CanCancel = running.Count > 0 || queued != null;
        StartedAt = Stages.Min(s => s.StartedAt);
        EndedAt = state is TaskState.Queued or TaskState.Running ? null : ended;
        State = state;

        Key = state switch
        {
            TaskState.Running => new(0, 0, (StartedAt ?? CreatedAt).UtcTicks),
            TaskState.Queued => new(1, -(int)(queued?.Priority ?? 0), (queued?.CreatedAt ?? CreatedAt).UtcTicks),
            _ => new(2, 0, -(ended ?? CreatedAt).UtcTicks),
        };
        return wait;
    }

    // A task about no media is its own only stage, named like the row.
    private string Describe(TrackedTask stage, string? text) =>
        stage.StageName == Title ? text ?? "" : string.IsNullOrEmpty(text) ? stage.StageName : $"{stage.StageName} · {text}";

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
