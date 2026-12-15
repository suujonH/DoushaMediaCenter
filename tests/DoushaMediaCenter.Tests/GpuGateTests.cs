using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Tests;

public sealed class GpuGateTests
{
    private readonly GpuGate _gate = new();

    /// <summary>Work that enters the gate and stays until Leave is completed.</summary>
    private sealed class Visitor
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _leave = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Visitor(GpuGate gate, bool shared, CancellationToken ct = default) => Done = gate.RunAsync(shared, async () =>
        {
            _entered.SetResult();
            await _leave.Task;
            return true;
        }, () => Waited = true, ct);

        public Task<bool> Done { get; }

        public bool Waited { get; private set; }

        public bool IsIn => _entered.Task.IsCompleted;

        public Task Entered => _entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async Task LeaveAsync()
        {
            _leave.SetResult();
            await Done;
        }
    }

    [Fact]
    public async Task Encodes_share_the_gpu_and_an_edit_has_it_alone()
    {
        var a = new Visitor(_gate, shared: true);
        var b = new Visitor(_gate, shared: true);
        Assert.True(a.IsIn && b.IsIn);

        var edit = new Visitor(_gate, shared: false);
        // Came after the edit: does not overtake it.
        var late = new Visitor(_gate, shared: true);
        Assert.True(edit.Waited && late.Waited);
        await a.LeaveAsync();
        Assert.False(edit.IsIn);
        await b.LeaveAsync();
        await edit.Entered;
        Assert.False(late.IsIn);
        await edit.LeaveAsync();
        await late.Entered;
        await late.LeaveAsync();
    }

    [Fact]
    public async Task A_canceled_wait_lets_the_others_in()
    {
        using var cancel = new CancellationTokenSource();
        var a = new Visitor(_gate, shared: true);
        var edit = new Visitor(_gate, shared: false, cancel.Token);
        var b = new Visitor(_gate, shared: true);
        Assert.False(b.IsIn);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => edit.Done);
        await b.Entered;
        await a.LeaveAsync();
        await b.LeaveAsync();
        var next = new Visitor(_gate, shared: false);
        Assert.True(next.IsIn);
        await next.LeaveAsync();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 2)]
    [InlineData(99, PipelineSettings.MaxEncodesLimit)]
    public void The_setting_stays_in_range(int value, int expected) =>
        Assert.Equal(expected, new PipelineSettings { MaxConcurrentEncodes = value }.EffectiveMaxEncodes);
}
