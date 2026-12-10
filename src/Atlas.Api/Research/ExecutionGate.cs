namespace Atlas.Api.Research;

/// <summary>Live concurrency changes affect new work; lowering the limit never
/// cancels an in-flight operation. All waiters are cancellable and no permits are lost.</summary>
public sealed class ExecutionGate(Func<int> limit) : IDisposable
{
    private readonly object sync = new();
    private int active;
    private bool disposed;
    private TaskCompletionSource changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task WaitAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested(); Task wait;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (active < limit()) { active++; return; }
                wait = changed.Task;
            }
            await wait.WaitAsync(ct);
        }
    }
    public bool Wait(int millisecondsTimeout)
    {
        if (millisecondsTimeout != 0) throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout));
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (active >= limit()) return false;
            active++; return true;
        }
    }
    public void Release(int count = 1)
    {
        TaskCompletionSource wake;
        lock (sync)
        {
            if (count < 1 || count > active) throw new SemaphoreFullException();
            active -= count; wake = changed; changed = NewSignal();
        }
        wake.TrySetResult();
    }
    public void NotifyChanged()
    {
        TaskCompletionSource wake;
        lock (sync) { wake = changed; changed = NewSignal(); }
        wake.TrySetResult();
    }
    public void Dispose()
    {
        TaskCompletionSource wake;
        lock (sync) { disposed = true; wake = changed; }
        wake.TrySetException(new ObjectDisposedException(nameof(ExecutionGate)));
    }
}
