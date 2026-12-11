using Avalonia.Threading;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Tasks;

/// <summary>
/// Starts queued tasks when their dependencies have completed and every resource pool they need has a free slot.
/// <para>
/// A task that cannot start is skipped, not waited on: later tasks needing other pools start meanwhile (a full
/// encoder slot does not hold back uploads). To keep tasks needing several pools from starving behind tasks
/// needing one, a task that has been ready for <see cref="ReserveAfter"/> reserves its pools: later tasks cannot
/// take them until it starts.
/// </para>
/// </summary>
public sealed class SlotScheduler
{
    private static readonly TimeSpan ReserveAfter = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly List<TrackedTask> _queue = [];
    private readonly Dictionary<string, int> _capacity = [];
    private readonly Dictionary<string, int> _inUse = [];
    private readonly Dictionary<string, TrackedTask> _reserved = [];
    private long _sequence;

    /// <summary>Queues a task; for a group, also every child added so far.</summary>
    public void Submit(TrackedTask task)
    {
        lock (_gate)
            Admit(task);
        Pump();
    }

    /// <summary>Changes a pool's capacity. Running tasks keep their slots; new ones follow the new limit.</summary>
    public void SetCapacity(string pool, int capacity)
    {
        lock (_gate)
            _capacity[pool] = Math.Max(1, capacity);
        Pump();
    }

    /// <summary>The pool's current capacity.</summary>
    public int GetCapacity(string pool)
    {
        lock (_gate)
            return Capacity(pool);
    }

    private void Admit(TrackedTask task)
    {
        task.ScheduledState = TaskState.Queued;
        if (task.Parent is { } parent)
            parent.Members.Add(task);

        if (task is TaskGroup group)
        {
            group.Scheduler = this;
            // Canceling a group cancels its children; the group ends once they have.
            group.Cancellation.Token.Register(() =>
            {
                List<TrackedTask> members;
                lock (_gate)
                    members = group.Members.ToList();
                foreach (var member in members)
                    member.Cancel();
            });
            foreach (var child in group.TakePending())
                Admit(child);
            if (group.Members.Count == 0)
                Finish(group, TaskState.Completed);
            return;
        }

        task.Sequence = _sequence++;
        _queue.Add(task);
        task.Cancellation.Token.Register(() =>
        {
            lock (_gate)
            {
                if (task.ScheduledState != TaskState.Queued)
                    return;  // running: the task sees the token itself
                _queue.Remove(task);
                Finish(task, TaskState.Canceled);
            }
            Pump();
        });
        if (task.Parent?.Cancellation.IsCancellationRequested == true)
            task.Cancel();
    }

    private void Pump()
    {
        var start = new List<TrackedTask>();
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            bool skippedAny;
            do
            {
                skippedAny = false;
                foreach (var task in _queue.OrderByDescending(t => t.Priority).ThenBy(t => t.Sequence).ToList())
                {
                    if (task.DependsOn.FirstOrDefault(d => d.ScheduledState is TaskState.Failed or TaskState.Canceled or TaskState.Skipped) is { } broken)
                    {
                        _queue.Remove(task);
                        Finish(task, TaskState.Skipped, $"{broken.Title} 未完成");
                        skippedAny = true;
                        continue;
                    }
                    if (task.DependsOn.FirstOrDefault(d => d.ScheduledState != TaskState.Completed) is { } pending)
                    {
                        SetWaitReason(task, $"等待：{pending.Title}");
                        continue;
                    }

                    task.ReadySince ??= now;
                    var pools = task.Pools.Distinct().ToList();
                    var blocked = pools.FirstOrDefault(p =>
                        InUse(p) >= Capacity(p) || (_reserved.TryGetValue(p, out var owner) && owner != task));
                    if (blocked == null)
                    {
                        foreach (var pool in pools)
                        {
                            _inUse[pool] = InUse(pool) + 1;
                            _reserved.Remove(pool);
                        }
                        _queue.Remove(task);
                        task.ScheduledState = TaskState.Running;
                        MarkGroupsRunning(task.Parent);
                        start.Add(task);
                        continue;
                    }

                    SetWaitReason(task, $"等待：{ResourcePools.DisplayName(blocked)} {InUse(blocked)}/{Capacity(blocked)}");
                    if (now - task.ReadySince >= ReserveAfter)
                    {
                        foreach (var pool in pools)
                            _reserved.TryAdd(pool, task);
                    }
                }
            } while (skippedAny);
        }

        foreach (var task in start)
            _ = RunAsync(task);
    }

    private async Task RunAsync(TrackedTask task)
    {
        var token = task.Cancellation.Token;
        var progress = new TaskProgress(task);
        TaskState state;
        string? error = null;
        task.MarkRunning();
        Log.Debug("Tasks", $"{task.Kind} started: {task.Title}");
        try
        {
            await Task.Run(() => task.ExecuteAsync(progress, token), token);
            Dispatcher.UIThread.Post(progress.Flush);
            state = TaskState.Completed;
            Log.Info("Tasks", $"{task.Kind} completed: {task.Title}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            state = TaskState.Canceled;
            Log.Info("Tasks", $"{task.Kind} canceled: {task.Title}");
        }
        catch (Exception e)
        {
            state = TaskState.Failed;
            error = e.Message;
            Log.Error("Tasks", $"{task.Kind} failed: {task.Title}: {e.Message}");
        }

        lock (_gate)
        {
            foreach (var pool in task.Pools.Distinct())
                _inUse[pool] = InUse(pool) - 1;
            Finish(task, state, error);
        }
        Pump();
    }

    /// <summary>Records a final state; a group finishes once all its children have. Caller holds the lock.</summary>
    private void Finish(TrackedTask task, TaskState state, string? error = null)
    {
        task.ScheduledState = state;
        task.ScheduledError = error;
        foreach (var pool in _reserved.Where(r => r.Value == task).Select(r => r.Key).ToList())
            _reserved.Remove(pool);
        task.MarkFinished(state, error);

        if (task.Parent is not { } group || group.ScheduledState is not (TaskState.Queued or TaskState.Running))
            return;
        var members = group.Members;
        if (members.Any(m => m.ScheduledState is TaskState.Queued or TaskState.Running))
            return;
        var failed = members.FirstOrDefault(m => m.ScheduledState == TaskState.Failed);
        var groupState = failed != null ? TaskState.Failed
            : members.Any(m => m.ScheduledState is TaskState.Canceled or TaskState.Skipped) ? TaskState.Canceled
            : TaskState.Completed;
        Log.Info("Tasks", $"{group.Kind} {groupState.ToString().ToLowerInvariant()}: {group.Title}");
        Finish(group, groupState, failed != null ? $"{failed.Title}：{failed.ScheduledError ?? "失败"}" : null);
    }

    private static void MarkGroupsRunning(TaskGroup? group)
    {
        for (; group is { ScheduledState: TaskState.Queued }; group = group.Parent)
        {
            group.ScheduledState = TaskState.Running;
            group.MarkRunning();
        }
    }

    private static void SetWaitReason(TrackedTask task, string reason)
    {
        if (task.PendingWaitReason == reason)
            return;
        task.PendingWaitReason = reason;
        task.ShowWaitReason(reason);
    }

    private int Capacity(string pool) =>
        _capacity.TryGetValue(pool, out var capacity) ? capacity : ResourcePools.DefaultCapacity(pool);

    private int InUse(string pool) => _inUse.GetValueOrDefault(pool);
}
