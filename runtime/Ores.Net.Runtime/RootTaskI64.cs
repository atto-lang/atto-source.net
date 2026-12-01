namespace Ores.Net.Runtime;

/// <summary>
/// Soft-RT root-only executor for closed scalar producers. Generated
/// resumable producers retain one scalar slot across cooperative handoffs.
/// </summary>
public static class RootTaskI64
{
    private const int Capacity = 64;
    public const int MaxCooperativeHandoffs = 16;
    public const int StepComplete = 0;
    public const int StepCooperate = 1;
    public delegate int ScheduledProducer(int pc, ref long slot);
    private static readonly object Gate = new();
    private static readonly Owner?[] Queue = new Owner[Capacity];
    private static int head, count, active;
    private static bool pumping;

    public sealed class Owner
    {
        private readonly object stateGate = new();
        private Func<long>? producer;
        private ScheduledProducer? scheduled;
        private long slot;
        private int pc;
        private bool claimed, cancelled;
        private int executions;
        private int observed;
        private readonly TaskCompletionSource<long> result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource retired =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Owner(Func<long>? producer, ScheduledProducer? scheduled)
        {
            this.producer = producer;
            this.scheduled = scheduled;
        }
        public Task PhysicalDone => retired.Task;
        public int ProducerExecutions => Volatile.Read(ref executions);
        public int CooperativeHandoffs => Volatile.Read(ref pc);

        // Only the owning root scope receives Owner. Views never receive it.
        // A pre-claim cancellation prevents execution. After the first
        // claim, the fixed admitted producer owns its frame until retirement.
        public bool CancelBeforeClaim()
        {
            lock (stateGate)
            {
                if (claimed) return false;
                cancelled = true;
                return true;
            }
        }

        public Future Observe()
        {
            if (Interlocked.CompareExchange(ref observed, 1, 0) != 0)
                throw new InvalidOperationException("Root Task-i64 profile permits one observer");
            return new Future(result.Task);
        }

        // False means the generated activation returned at a cooperative
        // boundary. Its stack has unwound and the pump must requeue it.
        internal bool Execute()
        {
            bool first;
            lock (stateGate)
            {
                first = !claimed;
                claimed = true;
                if (cancelled)
                {
                    result.TrySetCanceled();
                    return true;
                }
            }
            try
            {
                if (first) Interlocked.Increment(ref executions);
                if (scheduled is null)
                {
                    result.TrySetResult(producer!());
                    return true;
                }
                switch (scheduled(pc, ref slot))
                {
                    case StepCooperate when pc < MaxCooperativeHandoffs:
                        Volatile.Write(ref pc, pc + 1);
                        return false;
                    case StepComplete:
                        result.TrySetResult(slot);
                        return true;
                    default:
                        throw new InvalidOperationException("Invalid compiled Task-i64 transition");
                }
            }
            catch (Exception error)
            {
                // A user OperationCanceledException is a fault, not cancellation.
                result.TrySetException(error);
                return true;
            }
        }

        internal void Retire()
        {
            // Called only AFTER Execute returned: no producer stack remains.
            lock (stateGate)
            {
                producer = null;
                scheduled = null;
                slot = 0;
            }
            retired.TrySetResult();
        }
    }

    /// <summary>Nominal non-owning result capability; contains no Owner/token.</summary>
    public sealed class Future
    {
        private Task<long>? source;
        private int awaited;
        internal Future(Task<long> result)
        {
            source = result;
        }
        public bool IsDistinctProjection { get; private set; }
        public Task<long> AwaitAsync(CancellationToken observerCancellation = default)
        {
            // Cancellation detaches this waiter, not the producer or sibling
            // observers. Guest bindings are closed and cannot export raw Tasks.
            if (Interlocked.CompareExchange(ref awaited, 1, 0) != 0)
                throw new InvalidOperationException("Root Task-i64 profile permits one await");
            // Return the actual faulted Task. An async Task wrapper would turn
            // a faulted user OperationCanceledException into CLR cancellation.
            Task<long> producerResult = Interlocked.Exchange(ref source, null)!;
            Task<long> observation = new HostTaskObservationScope(1).Observe(producerResult, observerCancellation);
            IsDistinctProjection = !ReferenceEquals(observation, producerResult);
            return observation;
        }
    }

    public static Owner Start(Func<long> producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        return StartCore(producer, null);
    }

    public static Owner StartScheduled(ScheduledProducer producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        return StartCore(null, producer);
    }

    private static Owner StartCore(Func<long>? producer, ScheduledProducer? scheduled)
    {
        lock (Gate)
        {
            if (active >= Capacity)
                throw new InvalidOperationException("Root Task-i64 admission quota exhausted");
            var owner = new Owner(producer, scheduled);
            Queue[(head + count) % Capacity] = owner;
            count++; active++;
            if (!pumping)
            {
                pumping = true;
                try
                {
                    // Runtime carrier only; no ExecutionContext/actor authority
                    // flows into this root producer. Never invoke guest work in
                    // registration or under the admission lock.
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static _ => Pump(), null))
                        throw new InvalidOperationException("Root Task-i64 carrier rejected admission");
                }
                catch
                {
                    pumping = false;
                    Queue[(head + --count) % Capacity] = null;
                    active--;
                    throw;
                }
            }
            return owner;
        }
    }

    private static void Pump()
    {
        int turns = 0;
        for (;;)
        {
            Owner owner;
            lock (Gate)
            {
                if (count == 0) { pumping = false; return; }
                owner = Queue[head]!;
                Queue[head] = null;
                head = (head + 1) % Capacity;
                count--;
            }
            if (owner.Execute())
            {
                // Result settlement can precede this physical body-return
                // receipt. No producer executes again after this point.
                lock (Gate) active--;
                owner.Retire();
            }
            else
            {
                lock (Gate)
                {
                    // Its admission credit remains live across cooperation;
                    // there is room to requeue even under saturated admission.
                    Queue[(head + count) % Capacity] = owner;
                    count++;
                }
            }
            // Bounded batches release the underlying CLR carrier to its pool.
            if (++turns == 8)
            {
                lock (Gate)
                {
                    if (count == 0) { pumping = false; return; }
                    if (ThreadPool.UnsafeQueueUserWorkItem(static _ => Pump(), null)) return;
                }
                // A rejected reschedule must not strand already-owned work.
                turns = 0;
            }
        }
    }

    public sealed record Receipt(long Value, int ProducerExecutions,
        bool ObserverDistinct, bool ProducerBodyRetired)
    {
        public int CooperativeHandoffs { get; init; }
    }

    // Static native entry shim for the exact source profile. The emitted CIL
    // method supplies the verified producer, never source text or an evaluator.
    public static Task<Receipt> RunAsync(Func<long> compiledProducer) =>
        ObserveRoot(Start(compiledProducer));

    public static Task<Receipt> RunScheduledAsync(ScheduledProducer compiledProducer) =>
        ObserveRoot(StartScheduled(compiledProducer));

    private static Task<Receipt> ObserveRoot(Owner owner)
    {
        var completion = new TaskCompletionSource<Receipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = CompleteRoot(owner, completion);
        return completion.Task;
    }

    private static async Task CompleteRoot(Owner owner, TaskCompletionSource<Receipt> completion)
    {
        long value = 0;
        Future? future = null;
        Exception? failure = null;
        try
        {
            future = owner.Observe();
            value = await future.AwaitAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            // This is the actual owned producer's receipt, not the view result.
            await owner.PhysicalDone.ConfigureAwait(false);
        }
        if (failure is not null) completion.TrySetException(failure);
        else completion.TrySetResult(new Receipt(value, owner.ProducerExecutions,
            future!.IsDistinctProjection, owner.PhysicalDone.IsCompletedSuccessfully)
            { CooperativeHandoffs = owner.CooperativeHandoffs });
    }
}
