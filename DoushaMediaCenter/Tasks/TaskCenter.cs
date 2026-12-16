using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Keeps the list of top-level tasks the task panel shows (in memory, this session only) and hands them to the
/// <see cref="SlotScheduler"/>, which decides when each runs.
/// </summary>
public sealed class TaskCenter
{
    public SlotScheduler Scheduler { get; } = new();

    /// <summary>Top-level tasks: running, then queued (next one first), then finished (latest first). UI thread only.</summary>
    public ObservableCollection<TrackedTask> Tasks { get; } = [];

    public T Enqueue<T>(T task) where T : TrackedTask
    {
        Dispatcher.UIThread.Post(() =>
        {
            Tasks.Insert(Position(Tasks.Select(KeyOf), KeyOf(task)), task);
            task.PropertyChanged += OnTaskChanged;
        });
        Scheduler.Submit(task);
        return task;
    }

    /// <summary>Removes finished tasks (with their children) from the list.</summary>
    public void ClearFinished()
    {
        foreach (var task in Tasks.Where(t => !t.IsActive).ToList())
        {
            task.PropertyChanged -= OnTaskChanged;
            Tasks.Remove(task);
        }
    }

    private void OnTaskChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Set right after the state, so one move per change of state.
        if (sender is not TrackedTask task || e.PropertyName is not (nameof(TrackedTask.StartedAt) or nameof(TrackedTask.EndedAt)))
            return;
        var from = Tasks.IndexOf(task);
        if (from < 0)
            return;
        var to = Position(Tasks.Where(t => t != task).Select(KeyOf), KeyOf(task));
        if (to != from)
            Tasks.Move(from, to);
    }

    /// <summary>Sorts ascending.</summary>
    internal readonly record struct SortKey(int Group, int Priority, long Time) : IComparable<SortKey>
    {
        public int CompareTo(SortKey other) => (Group, Priority, Time).CompareTo((other.Group, other.Priority, other.Time));
    }

    private static SortKey KeyOf(TrackedTask t) => KeyOf(t.State, t.Priority, t.CreatedAt, t.StartedAt, t.EndedAt);

    internal static SortKey KeyOf(TaskState state, TaskPriority priority, DateTimeOffset created, DateTimeOffset? started, DateTimeOffset? ended) => state switch
    {
        TaskState.Running => new SortKey(0, 0, (started ?? created).UtcTicks),
        TaskState.Queued => new SortKey(1, -(int)priority, created.UtcTicks),
        _ => new SortKey(2, 0, -(ended ?? created).UtcTicks),
    };

    /// <summary>Where the key belongs in the sorted keys; after equal ones.</summary>
    internal static int Position(IEnumerable<SortKey> sorted, SortKey key) => sorted.TakeWhile(k => k.CompareTo(key) <= 0).Count();
}
