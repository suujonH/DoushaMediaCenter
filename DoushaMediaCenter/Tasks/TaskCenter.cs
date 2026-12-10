using System.Collections.ObjectModel;
using Avalonia.Threading;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Runs <see cref="TrackedTask"/>s and keeps the list the task panel shows (in memory, this session only).
/// Each kind has its own concurrency limit, e.g. hashing is disk-bound so one at a time.
/// </summary>
public sealed class TaskCenter
{
    private readonly Dictionary<TaskKind, SemaphoreSlim> _slots = Enum.GetValues<TaskKind>()
        .ToDictionary(k => k, k => new SemaphoreSlim(k == TaskKind.Download ? 3 : 1));

    /// <summary>Newest first. UI thread only.</summary>
    public ObservableCollection<TrackedTask> Tasks { get; } = [];

    public T Enqueue<T>(T task) where T : TrackedTask
    {
        Dispatcher.UIThread.Post(() => Tasks.Insert(0, task));
        _ = RunAsync(task);
        return task;
    }

    /// <summary>Removes finished tasks from the list.</summary>
    public void ClearFinished()
    {
        foreach (var task in Tasks.Where(t => !t.IsActive).ToList())
            Tasks.Remove(task);
    }

    private async Task RunAsync(TrackedTask task)
    {
        var token = task.Cancellation.Token;
        var slot = _slots[task.Kind];
        try
        {
            await slot.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            task.MarkFinished(TaskState.Canceled);
            return;
        }

        var progress = new TaskProgress(task);
        try
        {
            task.MarkRunning();
            Log.Debug("Tasks", $"{task.Kind} started: {task.Title}");
            await Task.Run(() => task.ExecuteAsync(progress, token), token);
            Dispatcher.UIThread.Post(progress.Flush);
            task.MarkFinished(TaskState.Completed);
            Log.Info("Tasks", $"{task.Kind} completed: {task.Title}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            task.MarkFinished(TaskState.Canceled);
            Log.Info("Tasks", $"{task.Kind} canceled: {task.Title}");
        }
        catch (Exception e)
        {
            Log.Error("Tasks", $"{task.Kind} failed: {task.Title}: {e.Message}");
            task.MarkFinished(TaskState.Failed, e.Message);
        }
        finally
        {
            slot.Release();
        }
    }
}
