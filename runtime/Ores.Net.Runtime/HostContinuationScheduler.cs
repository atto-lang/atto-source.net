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

    // What the running continuation queues itself. Its carrier runs that next,
    // so that one chain of awaits needs no lock, no wake and no second carrier.
    private const int LocalBudget = 32;
    [ThreadStatic] private static HostContinuationScheduler? t_running;
    [ThreadStatic] private static Queue<Task>? t_local;

    protected override void QueueTask(Task task)
    {
        if (ReferenceEquals(t_running, this)) (t_local ??= new()).Enqueue(task);
        else Submit(task);
    }

    private void Submit(Task task)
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
            if (_submit(() => Execute(task))) return;
            --_pending;
            throw new InvalidOperationException("Host continuation scheduler closed");
        }
    }

    private void Execute(Task task)
    {
        Task? orphan = null;
        lock (_gate)
        {
            // Hand this reserved place to the oldest waiting continuation.
            if (!_overflow.TryDequeue(out Task? next)) --_pending;
            else if (!_submit(() => Execute(next))) orphan = next;
        }
        RunChain(task);
        // The carrier pool closed: finish accepted work on this carrier.
        if (orphan is not null) Execute(orphan);
    }

    private void RunChain(Task task)
    {
        t_running = this;
        try
        {
            TryExecuteTask(task);
            for (int ran = 1; t_local is { Count: not 0 } local; ++ran)
            {
                Task next = local.Dequeue();
                if (ran < LocalBudget || !TrySubmit(next)) TryExecuteTask(next);
            }
        }
        finally { t_running = null; }
    }

    // A long chain goes back to the pool, so that it cannot keep sockets and
    // actors from their turn. Work accepted here still runs after a disposal.
    private bool TrySubmit(Task task)
    {
        try { Submit(task); return true; }
        catch (InvalidOperationException) { return false; }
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
