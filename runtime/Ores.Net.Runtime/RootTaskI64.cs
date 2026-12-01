using System.Diagnostics;

namespace Ores.Net.Runtime;

/// <summary>
/// Soft-RT root-only executor for closed scalar producers. Generated
/// resumable producers retain one scalar slot across scheduler waits.
/// </summary>
public static partial class RootTaskI64
{
    private const int Capacity = 64;
    public const int MaxSuspensionSteps = 16;
    public const int MaxCooperativeHandoffs = MaxSuspensionSteps;
    public const int StepComplete = 0;
    public const int StepCooperate = 1;
    public const int StepSleep = 2;
    public delegate int ScheduledProducer(int pc, ref long slot);
    public delegate int TimedScheduledProducer(int pc, ref long slot, out ulong nanoseconds);

    private readonly record struct SleepReservation(Owner Owner, long Deadline);
    private static readonly object Gate = new();
    private static readonly Owner?[] Queue = new Owner[Capacity];
    private static readonly SleepReservation[] Sleeping = new SleepReservation[Capacity];
    private static int head, count, active, sleepingCount;
    private static bool pumping;
    // Lazily created on a scheduler carrier, with no caller ExecutionContext.
    private static Timer? timer;

    public sealed class Owner
    {
        private readonly object stateGate = new();
        private Func<long>? producer;
        private ScheduledProducer? scheduled;
        private TimedScheduledProducer? timed;
        private readonly PairFrame? frame;
        internal ChannelFrame? Channel => frame as ChannelFrame;
        internal IteratorFrame? Iterator => frame as IteratorFrame;
        internal UdpFrame? Udp => frame as UdpFrame;
        private long slot;
        private int pc, cooperativeHandoffs, timerHandoffs;
        private bool claimed, cancelled;
        private int executions;
        private int observed;
        private readonly TaskCompletionSource<long> result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource retired =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Owner(Func<long>? producer, ScheduledProducer? scheduled, TimedScheduledProducer? timed,
            PairFrame? frame = null)
        {
            this.producer = producer;
            this.scheduled = scheduled;
            this.timed = timed;
            this.frame = frame;
        }
        public Task PhysicalDone => retired.Task;
        public int ProducerExecutions => Volatile.Read(ref executions);
        public int CooperativeHandoffs => Volatile.Read(ref cooperativeHandoffs);
        public int TimerHandoffs => Volatile.Read(ref timerHandoffs);

        /// <summary>Cancel an owned timer before expiry claims its reservation.</summary>
        public bool CancelPendingTimer() => CancelSleep(this);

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

        // The return describes the next scheduler action after this frame
        // has left the carrier. The borrowed out slot never survives the call.
        internal int Execute(out ulong nanoseconds)
        {
            nanoseconds = 0;
            bool first;
            lock (stateGate)
            {
                first = !claimed;
                claimed = true;
                if (cancelled)
                {
                    SetCancelled();
                    return StepComplete;
                }
            }
            try
            {
                if (first) Interlocked.Increment(ref executions);
                if (scheduled is null && timed is null && frame is null)
                {
                    result.TrySetResult(producer!());
                    return StepComplete;
                }
                int step = frame is not null
                    ? frame.Invoke(pc, out nanoseconds)
                    : timed is not null ? timed(pc, ref slot, out nanoseconds) : scheduled!(pc, ref slot);
                switch (step)
                {
                    case StepCooperate when pc < MaxSuspensionSteps:
                        pc++;
                        Interlocked.Increment(ref cooperativeHandoffs);
                        return StepCooperate;
                    case StepSleep when (timed is not null || frame is not null) && pc < MaxSuspensionSteps:
                        pc++;
                        return StepSleep;
                    case StepReadChannel or StepWriteChannel or StepJoinChannelProducer or
                        StepBeginChannelRead or StepBeginChannelWrite or StepAwaitChannelRead or
                        StepAwaitChannelWrite or StepBeginChannelSelect
                        when Channel is not null && pc < MaxSuspensionSteps:
                        pc++;
                        return step;
                    case StepYieldIterator or StepNextIterator or StepCloseIterator or StepStoreIteratorLocal
                        when frame is IteratorFrame && pc < MaxSuspensionSteps:
                        pc++;
                        return step;
                    case StepBindUdp or StepReceiveUdp or StepSendUdp or StepCloseUdp or StepJoinUdp
                        when frame is UdpFrame && pc < MaxSuspensionSteps:
                        pc++;
                        return step;
                    case StepComplete:
                        Channel?.RequireReceiptsConsumed();
                        result.TrySetResult(frame is not null ? frame.Slots[0] : slot);
                        return StepComplete;
                    default:
                        throw new InvalidOperationException("Invalid compiled Task-i64 transition");
                }
            }
            catch (Exception error)
            {
                // A user OperationCanceledException is a fault, not cancellation.
                Fail(error);
                return StepComplete;
            }
        }

        internal Task<long> Outcome => result.Task;

        internal void MarkTimerParked() => Interlocked.Increment(ref timerHandoffs);

        internal void Fail(Exception error) => result.TrySetException(error);
        internal void SetCancelled() => result.TrySetCanceled();

        internal void Retire()
        {
            // Called only AFTER Execute returned: no producer stack remains.
            lock (stateGate)
            {
                producer = null;
                scheduled = null;
                timed = null;
                slot = 0;
                if (frame is not null) Array.Clear(frame.Slots);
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
        return StartCore(producer, null, null);
    }

    public static Owner StartScheduled(ScheduledProducer producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        return StartCore(null, producer, null);
    }

    public static Owner StartTimedScheduled(TimedScheduledProducer producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        return StartCore(null, null, producer);
    }

    private static Owner StartCore(Func<long>? producer, ScheduledProducer? scheduled,
        TimedScheduledProducer? timed)
    {
        lock (Gate)
        {
            if (active >= Capacity)
                throw new InvalidOperationException("Root Task-i64 admission quota exhausted");
            var owner = new Owner(producer, scheduled, timed);
            EnqueueLocked(owner);
            active++;
            try
            {
                EnsurePumpLocked();
            }
            catch
            {
                Queue[(head + --count) % Capacity] = null;
                active--;
                throw;
            }
            return owner;
        }
    }

    internal abstract class PairFrame(ChannelProgram program, bool producer, int extraSlots = 0)
    {
        internal readonly bool Producer = producer;
        internal readonly long[] Slots = new long[MaxSuspensionSteps + 1 + extraSlots];

        internal int Invoke(int pc, out ulong operand) =>
            program(pc + (Producer ? ChannelSenderPcBase : 0), Slots, out operand);
    }

    private static void AdmitPair(Owner consumer, Owner producer, bool startProducer)
    {
        lock (Gate)
        {
            if (active > Capacity - 2)
                throw new InvalidOperationException("Root Task-i64 admission quota exhausted");
            EnqueueLocked(consumer);
            if (startProducer) EnqueueLocked(producer);
            active += 2;
            try { EnsurePumpLocked(); }
            catch
            {
                if (startProducer) Queue[(head + --count) % Capacity] = null;
                Queue[(head + --count) % Capacity] = null;
                active -= 2;
                throw;
            }
        }
    }

    private static void EnqueueLocked(Owner owner)
    {
        Queue[(head + count) % Capacity] = owner;
        count++;
    }

    private static Owner DequeueLocked()
    {
        Owner owner = Queue[head]!;
        Queue[head] = null;
        head = (head + 1) % Capacity;
        count--;
        return owner;
    }

    private static bool QueuePump() =>
        ThreadPool.UnsafeQueueUserWorkItem(static _ => Pump(), null);

    private static void EnsurePumpLocked()
    {
        if (pumping) return;
        // Runtime carrier only. No caller ExecutionContext flows into guest work.
        if (!QueuePump())
            throw new InvalidOperationException("Root Task-i64 carrier rejected admission");
        pumping = true;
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
                owner = DequeueLocked();
            }
            if (owner.Channel is not null) RunChannelTurn(owner);
            else if (owner.Iterator is not null) RunIteratorTurn(owner);
            else if (owner.Udp is not null) RunUdpTurn(owner);
            else RunScalarTurn(owner);

            // Bounded batches release the underlying CLR carrier to its pool.
            if (++turns == 8)
            {
                lock (Gate)
                {
                    if (count == 0) { pumping = false; return; }
                    if (QueuePump()) return;
                }
                // A rejected reschedule must not strand already-owned work.
                turns = 0;
            }
        }
    }

    private static void RunScalarTurn(Owner owner)
    {
        int step = owner.Execute(out ulong nanoseconds);
        if (step == StepCooperate)
        {
            lock (Gate) EnqueueLocked(owner);
        }
        else if (step == StepSleep)
        {
            try { Park(owner, nanoseconds); }
            catch (Exception error)
            {
                owner.Fail(error);
                Retire(owner);
            }
        }
        else
        {
            Retire(owner);
        }
    }

    private static void Retire(Owner owner)
    {
        lock (Gate) active--;
        owner.Retire();
    }

    private static UInt128 RoundUp(UInt128 numerator, ulong denominator) =>
        (numerator + denominator - 1) / denominator;

    private static void Park(Owner owner, ulong nanoseconds)
    {
        long ticks = checked((long)RoundUp((UInt128)nanoseconds * (ulong)Stopwatch.Frequency,
            1_000_000_000));
        long deadline = checked(Stopwatch.GetTimestamp() + ticks);
        lock (Gate)
        {
            // The same admission credit covers ready, executing and sleeping
            // owners, so parking or publishing a due entry cannot fill its table.
            if (owner.Udp?.Pair.Token.IsCancellationRequested == true)
            {
                EnqueueLocked(owner);
                return;
            }
            timer ??= new Timer(static _ => WakeTimers(), null, Timeout.Infinite, Timeout.Infinite);
            Sleeping[sleepingCount++] = new SleepReservation(owner, deadline);
            try { ArmTimerLocked(); }
            catch
            {
                Sleeping[--sleepingCount] = default;
                throw;
            }
            owner.MarkTimerParked();
        }
    }

    private static void ArmTimerLocked()
    {
        if (sleepingCount == 0)
        {
            timer!.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        long earliest = Sleeping[0].Deadline;
        for (int i = 1; i < sleepingCount; i++)
            earliest = Math.Min(earliest, Sleeping[i].Deadline);
        long now = Stopwatch.GetTimestamp();
        int milliseconds = 0;
        if (earliest > now)
        {
            UInt128 remaining = (UInt128)((Int128)earliest - now);
            UInt128 delay = RoundUp(remaining * 1000, (ulong)Stopwatch.Frequency);
            milliseconds = delay > int.MaxValue ? int.MaxValue : (int)delay;
        }
        timer!.Change(milliseconds, Timeout.Infinite);
    }

    private static void WakeTimers()
    {
        lock (Gate)
        {
            long now = Stopwatch.GetTimestamp();
            int live = 0;
            for (int i = 0; i < sleepingCount; i++)
            {
                SleepReservation sleeping = Sleeping[i];
                if (sleeping.Deadline <= now) EnqueueLocked(sleeping.Owner);
                else Sleeping[live++] = sleeping;
            }
            Array.Clear(Sleeping, live, sleepingCount - live);
            sleepingCount = live;
            ArmTimerLocked();
            EnsureWakePumpLocked();
        }
    }

    // External completions only publish work. If the carrier rejects a pump,
    // fail the admitted turns and retire their scopes without entering CIL.
    private static void EnsureWakePumpLocked()
    {
        if (count == 0) return;
        try { EnsurePumpLocked(); }
        catch (Exception error)
        {
            while (count != 0)
            {
                Owner rejected = DequeueLocked();
                rejected.Fail(error);
                if (rejected.Iterator is not null) RetireIteratorTurn(rejected);
                else if (rejected.Udp is not null) RetireUdpTurn(rejected);
                else if (rejected.Channel is not null) RetireChannel(rejected);
                else Retire(rejected);
            }
        }
    }

    private static bool RemoveSleepLocked(Owner owner)
    {
        int index = 0;
        while (index < sleepingCount && !ReferenceEquals(Sleeping[index].Owner, owner))
            index++;
        if (index == sleepingCount) return false;
        Array.Copy(Sleeping, index + 1, Sleeping, index, sleepingCount - index - 1);
        Sleeping[--sleepingCount] = default;
        ArmTimerLocked();
        return true;
    }

    private static bool CancelSleep(Owner owner)
    {
        lock (Gate)
        {
            if (!RemoveSleepLocked(owner)) return false;
            active--;
        }

        // Once removed, expiry has no authority to enqueue this frame.
        owner.SetCancelled();
        owner.Retire();
        return true;
    }

    public sealed record Receipt(long Value, int ProducerExecutions,
        bool ObserverDistinct, bool ProducerBodyRetired)
    {
        public int CooperativeHandoffs { get; init; }
        public int TimerHandoffs { get; init; }
    }

    // Static native entry shim for the exact source profile. The emitted CIL
    // method supplies the verified producer, never source text or an evaluator.
    public static Task<Receipt> RunAsync(Func<long> compiledProducer) =>
        ObserveRoot(Start(compiledProducer));

    public static Task<Receipt> RunScheduledAsync(ScheduledProducer compiledProducer) =>
        ObserveRoot(StartScheduled(compiledProducer));

    public static Task<Receipt> RunTimedScheduledAsync(TimedScheduledProducer compiledProducer) =>
        ObserveRoot(StartTimedScheduled(compiledProducer));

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
            {
                CooperativeHandoffs = owner.CooperativeHandoffs,
                TimerHandoffs = owner.TimerHandoffs
            });
    }
}
