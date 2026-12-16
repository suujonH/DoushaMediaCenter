using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Tests;

/// <summary>The rows of the task center: one per media, in the order of what is going on.</summary>
public sealed class TaskOrderTests
{
    private readonly TaskBoard _board = new();
    private readonly List<Action> _later = [];
    private DateTimeOffset _now = DateTimeOffset.Now;

    public TaskOrderTests()
    {
        _board.Later = (_, action) => _later.Add(action);
        _board.Now = () => _now;
    }

    private sealed class Work(string? sha, string stage, string? name = "a.mkv") : TrackedTask(TaskKind.Encode, stage + " · " + name)
    {
        public override string? MediaName => name;
        public override string? MediaSha256 => sha;
        public override string StageName => name == null ? Title : stage;
        protected internal override Task ExecuteAsync(TaskProgress progress, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Group : TaskGroup
    {
        public Group(string name) : base(TaskKind.Metadata, name) { }
        public string? Sha { get; set; }
        public override string? MediaName => Title;
        public override string? MediaSha256 => Sha;

        public Work Child(string stage)
        {
            var child = new Work(null, stage) { Parent = this };
            Children.Add(child);
            return child;
        }
    }

    private Work Add(string? sha, string stage, string? name = "a.mkv")
    {
        var task = new Work(sha, stage, name);
        _board.Add(task);
        return task;
    }

    private void Settled()
    {
        _now = DateTimeOffset.Now + TaskBoard.Settle + TimeSpan.FromSeconds(1);
        foreach (var action in _later.ToList())
            action();
        _later.Clear();
    }

    [Fact]
    public void Running_comes_first_then_the_queue_then_the_finished()
    {
        var work = Enumerable.Range(0, 5).Select(i =>
        {
            Thread.Sleep(2);
            return Add("s" + i, "编码", "f" + i);
        }).ToList();
        Assert.Equal(["f0", "f1", "f2", "f3", "f4"], _board.Rows.Select(r => r.Title));

        work[3].ApplyRunning();
        work[0].ApplyRunning();
        work[0].ApplyFinished(TaskState.Failed, "x");
        work[1].ApplyFinished(TaskState.Canceled);
        Assert.Equal(["f3", "f2", "f4", "f1", "f0"], _board.Rows.Select(r => r.Title));
        Assert.Equal([TaskState.Running, TaskState.Queued, TaskState.Queued, TaskState.Canceled, TaskState.Failed], _board.Rows.Select(r => r.State));

        _board.ClearFinished();
        Assert.Equal(["f3", "f2", "f4"], _board.Rows.Select(r => r.Title));
    }

    [Fact]
    public void All_stages_of_a_media_share_a_row_that_stays_active_in_between()
    {
        var encode = Add("s", "编码");
        encode.ApplyRunning();
        encode.ApplyProgress(0.5, "12 fps");
        var row = Assert.Single(_board.Rows);
        Assert.Equal(("a.mkv", TaskState.Running, 0.5, "编码 · 12 fps"), (row.Title, row.State, row.Progress!.Value, row.Message));

        encode.ApplyFinished(TaskState.Completed);
        Assert.Equal(TaskState.Running, row.State);  // the next stage is about to come
        Assert.False(row.CanCancel);
        var package = Add("s", "打包");
        Assert.Same(row, Assert.Single(_board.Rows));
        Assert.Equal(TaskState.Queued, row.State);
        package.ApplyRunning();
        package.ApplyFinished(TaskState.Completed);
        Settled();
        Assert.Equal(TaskState.Completed, row.State);
        Assert.NotNull(row.EndedAt);
        Assert.Equal(["编码", "打包"], row.Stages.Select(s => s.StageName));

        // Later the same day: the media is at work again.
        Add("s", "删除源文件").ApplyRunning();
        Assert.Equal(TaskState.Running, row.State);
        Assert.Null(row.EndedAt);
    }

    [Fact]
    public void A_stage_done_again_replaces_the_failed_one()
    {
        var first = Add("s", "打包");
        first.ApplyRunning();
        first.ApplyFinished(TaskState.Failed, "坏了");
        var row = Assert.Single(_board.Rows);
        Assert.Equal((TaskState.Failed, "打包 · 坏了"), (row.State, row.Error));

        var again = Add("s", "打包");
        Assert.Same(again, Assert.Single(row.Stages));
        Assert.Null(row.Error);
        again.ApplyRunning();
        again.ApplyFinished(TaskState.Completed);
        Settled();
        Assert.Equal(TaskState.Completed, row.State);
        Assert.False(_board.Contains(first));
    }

    [Fact]
    public void A_file_joins_the_row_of_its_content_once_hashed()
    {
        Add("s", "编码").ApplyRunning();
        var group = new Group("b.mkv");
        var hash = group.Child("计算 SHA-256");
        _board.Add(group);
        Assert.Equal(2, _board.Rows.Count);

        hash.ApplyRunning();
        group.Sha = "s";
        hash.ApplyFinished(TaskState.Completed);
        group.Child("保存");
        var row = Assert.Single(_board.Rows);
        Assert.Equal(["编码", "计算 SHA-256", "保存"], row.Stages.Select(s => s.StageName));
    }

    [Fact]
    public void A_task_about_no_media_has_its_own_row()
    {
        Add(null, "整理归档", null);
        var second = Add(null, "整理归档", null);
        second.ApplyRunning();
        second.ApplyProgress(null, "1 / 2");
        Assert.Equal(2, _board.Rows.Count);
        Assert.Equal("1 / 2", _board.Rows[0].Message);
    }
}
