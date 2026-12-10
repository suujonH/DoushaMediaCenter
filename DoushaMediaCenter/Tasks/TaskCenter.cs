using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Keeps the list of top-level tasks the task panel shows (in memory, this session only) and hands them to the
/// <see cref="SlotScheduler"/>, which decides when each runs.
/// </summary>
public sealed class TaskCenter
{
    public SlotScheduler Scheduler { get; } = new();

    /// <summary>Top-level tasks, newest first. UI thread only.</summary>
    public ObservableCollection<TrackedTask> Tasks { get; } = [];

    public T Enqueue<T>(T task) where T : TrackedTask
    {
        Dispatcher.UIThread.Post(() => Tasks.Insert(0, task));
        Scheduler.Submit(task);
        return task;
    }

    /// <summary>Removes finished tasks (with their children) from the list.</summary>
    public void ClearFinished()
    {
        foreach (var task in Tasks.Where(t => !t.IsActive).ToList())
            Tasks.Remove(task);
    }
}
