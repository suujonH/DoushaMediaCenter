using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Tests;

/// <summary>The order of the task center.</summary>
public sealed class TaskOrderTests
{
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TaskCenter.SortKey Key(TaskState state, int created, int? started = null, int? ended = null, TaskPriority priority = TaskPriority.Normal) =>
        TaskCenter.KeyOf(state, priority, T.AddSeconds(created), started is { } s ? T.AddSeconds(s) : null, ended is { } e ? T.AddSeconds(e) : null);

    [Fact]
    public void Running_comes_first_then_the_queue_then_the_finished()
    {
        var expected = new[]
        {
            Key(TaskState.Running, 5, 6),
            Key(TaskState.Running, 1, 9),
            Key(TaskState.Queued, 8, priority: TaskPriority.High),
            Key(TaskState.Queued, 2),
            Key(TaskState.Queued, 7),
            Key(TaskState.Failed, 0, 1, 30),
            Key(TaskState.Completed, 3, 4, 20),
            Key(TaskState.Canceled, 4, null, 10),
        };
        var list = new List<TaskCenter.SortKey>();
        foreach (var i in new[] { 4, 7, 0, 3, 6, 1, 5, 2 })
            list.Insert(TaskCenter.Position(list, expected[i]), expected[i]);
        Assert.Equal(expected, list);
    }
}
