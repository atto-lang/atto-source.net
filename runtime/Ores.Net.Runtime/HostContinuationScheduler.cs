namespace Ores.Net.Runtime;

/// <summary>
/// Trusted async transport bookkeeping uses the same shared actor carrier
/// pool as guest turns. Its reservation is independent of ordinary actor
/// admission: an accepted I/O operation must be able to publish retirement
/// even when actor mailboxes fill the guest queue. No new worker is created
/// for this scheduler and no continuation is invoked inline by the reactor.
/// </summary>
public sealed class HostContinuationScheduler : TaskScheduler, IDisposable
{
    private readonly object _gate = new();
    private readonly int _reservation;
    private readonly Func<Action, bool> _submit;
    private readonly Action _release;
    internal SharedReactorPool.IReactor? Reactor { get; }
    private int _pending;
    private bool _disposed;

    internal HostContinuationScheduler(int reservation, Func<Action, bool> submit, Action release,
        SharedReactorPool.IReactor? reactor)
    {
        _reservation = reservation;
        _submit = submit;
        _release = release;
        Reactor = reactor;
    }

    public Task Run(Func<Task> operation) =>
        Task.Factory.StartNew(operation, CancellationToken.None, TaskCreationOptions.DenyChildAttach, this).Unwrap();

    protected override void QueueTask(Task task)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HostContinuationScheduler));
            if (_pending >= _reservation)
                throw new InvalidOperationException("Host continuation reservation exhausted");
            ++_pending;
        }
        // The pending count keeps Dispose out, so submission needs no lock:
        // holding it here would block every carrier finishing a continuation.
        bool submitted = false;
        try
        {
            submitted = _submit(() =>
            {
                lock (_gate) --_pending;
                TryExecuteTask(task);
            });
        }
        finally
        {
            if (!submitted) lock (_gate) --_pending;
        }
        if (!submitted) throw new InvalidOperationException("Host continuation scheduler closed");
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task>? GetScheduledTasks() => null;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_pending != 0)
                throw new InvalidOperationException("Drain host continuations before disposal");
            _disposed = true;
            _release();
        }
    }
}
