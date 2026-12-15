namespace DoushaMediaCenter.Edit;

/// <summary>
/// Who may use the GPU: encodes and their measurements share it (the Encoder pool limits their number), an editing task
/// (training, scanning, removing) has it alone. First come, first served, so neither side starves the other.
/// </summary>
public sealed class GpuGate
{
    private readonly Lock _lock = new();
    private readonly LinkedList<(bool Shared, TaskCompletionSource Entered)> _waiting = [];
    private int _shared;
    private bool _alone;

    /// <param name="waiting">Called when the work has to wait first.</param>
    public async Task<T> RunAsync<T>(bool shared, Func<Task<T>> work, Action? waiting, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<(bool Shared, TaskCompletionSource Entered)> node;
        lock (_lock)
        {
            node = _waiting.AddLast((shared, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
            Admit();
        }
        var entered = node.Value.Entered.Task;
        if (!entered.IsCompleted)
        {
            waiting?.Invoke();
            await using var registration = ct.Register(() =>
            {
                lock (_lock)
                {
                    if (node.List == null)
                        return;  // entered already
                    _waiting.Remove(node);
                    Admit();  // it may have been what the others waited behind
                }
                node.Value.Entered.TrySetCanceled(ct);
            });
            await entered;
        }
        try { return await work(); }
        finally
        {
            lock (_lock)
            {
                if (shared)
                    _shared--;
                else
                    _alone = false;
                Admit();
            }
        }
    }

    private void Admit()
    {
        while (_waiting.First is { } first && !_alone && (first.Value.Shared || _shared == 0))
        {
            _waiting.RemoveFirst();
            if (first.Value.Shared)
                _shared++;
            else
                _alone = true;
            first.Value.Entered.TrySetResult();
        }
    }
}
