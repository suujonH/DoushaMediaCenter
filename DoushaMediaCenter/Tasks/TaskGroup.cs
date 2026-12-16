using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// A task made of child tasks, e.g. "获取元数据" = hash + probe + bit rate + save. It holds no resource pools and
/// does no work itself: its state, progress and message are derived from its children. Children may be added
/// while the group runs (e.g. by a running child), as long as the group has not finished.
/// </summary>
public class TaskGroup(TaskKind kind, string title) : TrackedTask(kind, title)
{
    private readonly List<TrackedTask> _pending = [];

    /// <summary>Children in the order they were added. UI thread only.</summary>
    public ObservableCollection<TrackedTask> Children { get; } = [];

    /// <summary>Unfolded in the task center; kept here because a move in the list makes a new view.</summary>
    public bool IsExpanded { get; set; }

    /// <summary>Children as the scheduler sees them; guarded by the scheduler's lock.</summary>
    internal List<TrackedTask> Members { get; } = [];

    internal SlotScheduler? Scheduler { get; set; }

    public override double Weight => Members.Sum(c => c.Weight);

    /// <summary>Adds a child; it is scheduled at once if the group is already submitted.</summary>
    public T Add<T>(T child) where T : TrackedTask
    {
        child.Parent = this;
        Dispatcher.UIThread.Post(() =>
        {
            Children.Add(child);
            child.PropertyChanged += OnChildChanged;
            Refresh();
        });
        if (Scheduler is { } scheduler)
            scheduler.Submit(child);
        else
            _pending.Add(child);
        return child;
    }

    /// <summary>Children added before the group was submitted; the scheduler takes them once.</summary>
    internal List<TrackedTask> TakePending()
    {
        var pending = _pending.ToList();
        _pending.Clear();
        return pending;
    }

    protected internal override Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A task group runs its children");

    private void OnChildChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Progress) or nameof(Message) or nameof(State) or nameof(WaitReason))
            Refresh();
    }

    /// <summary>
    /// Progress is the children's progress weighted by <see cref="TrackedTask.Weight"/>. The message follows the
    /// running child; once nothing runs, it keeps the message of the last finished child (its result summary).
    /// </summary>
    private void Refresh()
    {
        double total = 0, done = 0;
        foreach (var child in Children)
        {
            var weight = child.Weight;
            total += weight;
            done += weight * (child.IsActive ? child.Progress ?? 0 : 1);
        }
        if (IsActive)
            Progress = total > 0 ? done / total : null;

        var running = Children.FirstOrDefault(c => c.State == TaskState.Running);
        if (running != null)
            Message = running.Message is { Length: > 0 } m ? $"{running.Title} · {m}" : running.Title;
        else if (Children.FirstOrDefault(c => c.State == TaskState.Queued) is { WaitReason: { } reason } queued)
            Message = $"{queued.Title} · {reason}";
        else if (Children.LastOrDefault(c => c.State == TaskState.Completed) is { Message: { } summary })
            Message = summary;
    }
}
