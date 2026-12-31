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

    // An await continuation that QueueTask rejects is lost without an error,
    // so work above the reservation waits here in FIFO order. It is non-empty
    // only while every reserved place is in use.
    private readonly Queue<Task> _overflow = new();

    protected override void QueueTask(Task task)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HostContinuationScheduler));
            if (_pending >= _reservation)
            {
                _overflow.Enqueue(task);
                return;
            }
            ++_pending;
        }
        // The pending count keeps Dispose out, so submission needs no lock:
        // holding it here would block every carrier finishing a continuation.
        bool submitted = false;
        try
        {
            submitted = _submit(() => Execute(task));
        }
        finally
        {
            if (!submitted) ReleaseUnsubmitted();
        }
        if (!submitted) throw new InvalidOperationException("Host continuation scheduler closed");
    }

    // Continuations may already be waiting for the place a failed submission
    // held. Nothing else is bound to run them, so finish them on this thread.
    private void ReleaseUnsubmitted()
    {
        Task? next;
        lock (_gate)
            if (!_overflow.TryDequeue(out next)) --_pending;
        if (next is not null) Execute(next);
    }

    private void Execute(Task task)
    {
        Task? next;
        // Hand this reserved place to the oldest waiting continuation. The
        // place stays counted, so Dispose cannot run before it is submitted.
        lock (_gate)
            if (!_overflow.TryDequeue(out next)) --_pending;
        if (next is not null)
        {
            Task waiting = next;
            if (_submit(() => Execute(waiting))) next = null;
        }
        TryExecuteTask(task);
        // The carrier pool closed: finish accepted work on this carrier.
        if (next is not null) Execute(next);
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
