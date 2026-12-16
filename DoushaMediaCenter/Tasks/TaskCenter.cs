using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Keeps the list of top-level tasks (in memory, this session only) and hands them to the
/// <see cref="SlotScheduler"/>, which decides when each runs.
/// </summary>
public sealed class TaskCenter
{
    public SlotScheduler Scheduler { get; } = new();

    /// <summary>The rows of the task panel: the tasks by media. UI thread only.</summary>
    public TaskBoard Board { get; } = new();

    /// <summary>Top-level tasks, newest first. UI thread only.</summary>
    public ObservableCollection<TrackedTask> Tasks { get; } = [];

    public T Enqueue<T>(T task) where T : TrackedTask
    {
        Dispatcher.UIThread.Post(() =>
        {
            Tasks.Insert(0, task);
            Board.Add(task);
        });
        Scheduler.Submit(task);
        return task;
    }

    /// <summary>Removes the media nothing is being done to any more, with their tasks.</summary>
    public void ClearFinished()
    {
        Board.ClearFinished();
        // A finished task stays while its media is worked on.
        foreach (var task in Tasks.Where(t => !t.IsActive && !Board.Contains(t)).ToList())
            Tasks.Remove(task);
    }
}
