using System.Runtime.ExceptionServices;

namespace Ores.Net.Runtime;

public static partial class RootTaskI64
{
    public const int StepReadChannel = 3;
    public const int StepWriteChannel = 4;
    public const int StepJoinChannelProducer = 5;
    public const int ChannelSenderPcBase = MaxSuspensionSteps + 1;
    public const int MaxChannelCapacity = 64;

    // Index -1 reports the verified capacity. Other PCs enter one of the two
    // statically linked frames. Slot zero carries sends and the final result.
    public delegate int ChannelProgram(int pc, long[] slots, out ulong operand);
    public sealed record ChannelReceipt(long Value, int ReadParks, int WriteParks,
        int JoinParks, int TimerParks, bool BothFramesRetired)
    {
        public int RendezvousTransfers { get; init; }
    }

    internal readonly record struct RendezvousOffer(Owner Owner, int ReceiveSlot);

    // This scope owns the only reference to the channel. Channel mutation,
    // callbacks, and wait transitions run on the serial root pump. The
    // callback publishes readiness and leaves commit to another queue turn.
    internal sealed class ChannelPair(ChannelProgram program, int capacity)
    {
        internal readonly SelectableI64Channel? Pipe =
            capacity == 0 ? null : new SelectableI64Channel(capacity, 1);
        internal RendezvousOffer? Offered;
        internal bool RendezvousClosed;
        internal int RendezvousTransfers;
        internal readonly ChannelProgram Program = program;
        internal Owner Sender = null!;
        internal bool SenderRetired;
        internal long SenderValue;
        internal bool ReceiverRetired;
        internal Exception? FirstFailure;
        internal Owner? Joiner;
        internal int JoinSlot;
        internal int ReadParks;
        internal int WriteParks;
        internal int JoinParks;
    }

    internal sealed class ChannelFrame(ChannelPair pair, bool sending)
    {
        internal readonly ChannelPair Pair = pair;
        internal readonly bool Sending = sending;
        internal readonly long[] Slots = new long[MaxSuspensionSteps + 1];
        internal ChannelWait? Pending;
        internal bool RendezvousRevoked;

        internal int Invoke(int pc, out ulong operand) =>
            Pair.Program(pc + (Sending ? ChannelSenderPcBase : 0), Slots, out operand);
    }

    internal sealed class ChannelWait(Owner owner, int kind, int slot)
    {
        internal SelectableI64Channel.Subscription Subscription = null!;
        internal bool Queued;
        private readonly ChannelFrame frame = owner.Channel!;
        private SelectableI64Channel.NotificationBatch? notifications;

        internal void Wake(SelectableI64Channel.Subscription _)
        {
            if (!ReferenceEquals(frame.Pending, this) || Queued) return;
            Queued = true;
            lock (Gate) EnqueueLocked(owner);
        }

        internal bool Commit()
        {
            Queued = false;
            var pipe = frame.Pair.Pipe!;
            notifications ??= pipe.CreateNotificationBatch();
            if (kind == StepReadChannel)
            {
                if (!pipe.TryCommitRead(Subscription, out var read, notifications)) return false;
                frame.Pending = null;
                notifications.Dispatch();
                StoreRead(frame, slot, read);
            }
            else
            {
                if (!pipe.TryCommitWrite(Subscription, frame.Slots[0], out var write, notifications))
                    return false;
                frame.Pending = null;
                notifications.Dispatch();
                RequireWrite(write);
            }
            return true;
        }
    }

    private static int RequireTarget(ChannelFrame frame, ulong operand)
    {
        if (operand == 0 || operand >= (ulong)frame.Slots.Length)
            throw new InvalidOperationException("Invalid compiled channel frame slot");
        return (int)operand;
    }

    private static void StoreRead(ChannelFrame frame, int slot, SelectableI64Channel.ReadResult read)
    {
        if (read.Status != SelectableI64Channel.ReadStatus.Value)
            throw new InvalidOperationException("Channel closed before a required read");
        frame.Slots[slot] = read.Value;
    }

    private static void RequireWrite(SelectableI64Channel.WriteStatus write)
    {
        if (write != SelectableI64Channel.WriteStatus.Written)
            throw new InvalidOperationException("Channel closed before a required write");
    }

    // The closed profile has one sender and one receiver under the same
    // serial pump. A pending send retains its value in the sender's frame.
    // Matching copies it to the receiving frame before publishing the peer.
    private static bool TryRendezvous(Owner owner, int receiveSlot)
    {
        var frame = owner.Channel!;
        var pair = frame.Pair;
        if (pair.RendezvousClosed)
            throw new InvalidOperationException("Channel closed before a required rendezvous");

        if (pair.Offered is not { } offer)
        {
            pair.Offered = new RendezvousOffer(owner, receiveSlot);
            if (frame.Sending) pair.WriteParks++;
            else pair.ReadParks++;
            return false;
        }

        var peer = offer.Owner.Channel!;
        if (frame.Sending == peer.Sending)
            throw new InvalidOperationException("Rendezvous requires opposite channel operations");
        pair.Offered = null;
        if (frame.Sending) peer.Slots[offer.ReceiveSlot] = frame.Slots[0];
        else frame.Slots[receiveSlot] = peer.Slots[0];
        pair.RendezvousTransfers++;
        lock (Gate) EnqueueLocked(offer.Owner);
        return true;
    }

    private static void CloseChannel(ChannelPair pair)
    {
        if (pair.Pipe is { } pipe)
        {
            pipe.Close();
            return;
        }

        pair.RendezvousClosed = true;
        if (pair.Offered is not { } offer) return;
        pair.Offered = null;
        offer.Owner.Channel!.RendezvousRevoked = true;
        lock (Gate) EnqueueLocked(offer.Owner);
    }

    private static void RunChannelTurn(Owner owner)
    {
        bool terminal;
        try { terminal = AdvanceChannel(owner); }
        catch (Exception error)
        {
            owner.Fail(error);
            terminal = true;
        }
        if (terminal) RetireChannel(owner);
    }

    private static bool AdvanceChannel(Owner owner)
    {
        var frame = owner.Channel!;
        var pair = frame.Pair;
        if (frame.RendezvousRevoked)
            throw new InvalidOperationException("Channel closed before a required rendezvous");
        if (frame.Sending && pair.ReceiverRetired)
            throw new InvalidOperationException("Channel receiver retired before the sender");
        if (frame.Pending is { } pending && !pending.Commit()) return false;

        for (;;)
        {
            int step = owner.Execute(out ulong operand);
            switch (step)
            {
                case StepComplete:
                    return true;
                case StepCooperate:
                    lock (Gate) EnqueueLocked(owner);
                    return false;
                case StepSleep when frame.Sending:
                    Park(owner, operand);
                    return false;
                case StepReadChannel when !frame.Sending:
                {
                    int slot = RequireTarget(frame, operand);
                    if (pair.Pipe is not { } pipe)
                    {
                        if (!TryRendezvous(owner, slot)) return false;
                        break;
                    }
                    var read = pipe.TryReadResult();
                    if (read.Status == SelectableI64Channel.ReadStatus.WouldBlock)
                    {
                        var wait = new ChannelWait(owner, step, slot);
                        frame.Pending = wait;
                        wait.Subscription = pipe.SubscribeReadable(wait.Wake);
                        pair.ReadParks++;
                        return false;
                    }
                    StoreRead(frame, slot, read);
                    break;
                }
                case StepWriteChannel when frame.Sending:
                {
                    if (pair.Pipe is not { } pipe)
                    {
                        if (!TryRendezvous(owner, 0)) return false;
                        break;
                    }
                    var write = pipe.TryWriteResult(frame.Slots[0]);
                    if (write == SelectableI64Channel.WriteStatus.WouldBlock)
                    {
                        var wait = new ChannelWait(owner, step, 0);
                        frame.Pending = wait;
                        wait.Subscription = pipe.SubscribeWritable(wait.Wake);
                        pair.WriteParks++;
                        return false;
                    }
                    RequireWrite(write);
                    break;
                }
                case StepJoinChannelProducer when !frame.Sending:
                {
                    int slot = RequireTarget(frame, operand);
                    if (!pair.SenderRetired)
                    {
                        pair.JoinSlot = slot;
                        pair.Joiner = owner;
                        pair.JoinParks++;
                        return false;
                    }
                    // Published after the physical retirement fence.
                    if (pair.FirstFailure is { } error) ExceptionDispatchInfo.Throw(error);
                    frame.Slots[slot] = pair.SenderValue;
                    break;
                }
                default:
                    throw new InvalidOperationException("Invalid compiled channel transition");
            }
        }
    }

    private static void RetireChannel(Owner owner)
    {
        var frame = owner.Channel!;
        var pair = frame.Pair;
        if (frame.Pending is { } pending)
        {
            frame.Pending = null;
            pending.Subscription?.Close();
        }
        if (pair.Offered is { } offer && ReferenceEquals(offer.Owner, owner))
            pair.Offered = null;
        pair.FirstFailure ??= owner.Outcome.Exception?.InnerException;
        if (!frame.Sending)
        {
            pair.ReceiverRetired = true;
            // Expiry may win and enqueue a turn. That turn observes
            // ReceiverRetired before it can execute the producer again.
            if (!pair.SenderRetired && CancelSleep(pair.Sender))
                pair.SenderRetired = true;
        }
        if (frame.Sending) pair.SenderValue = frame.Slots[0];
        Retire(owner);
        if (frame.Sending)
        {
            pair.SenderRetired = true;
            if (pair.Joiner is { } joiner)
            {
                pair.Joiner = null;
                if (owner.Outcome.IsCompletedSuccessfully)
                {
                    joiner.Channel!.Slots[pair.JoinSlot] = pair.SenderValue;
                    lock (Gate) EnqueueLocked(joiner);
                }
                else
                {
                    joiner.Fail(owner.Outcome.Exception?.InnerException ??
                        new InvalidOperationException("Channel producer was cancelled"));
                    Retire(joiner);
                }
            }
        }
        CloseChannel(pair);
    }

    public static async Task<ChannelReceipt> RunChannelAsync(ChannelProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        int capacity = program(-1, [], out _);
        if (capacity is < 0 or > MaxChannelCapacity)
            throw new InvalidOperationException("Invalid compiled channel capacity");
        var pair = new ChannelPair(program, capacity);
        var receiver = new Owner(null, null, null, new ChannelFrame(pair, false));
        var sender = new Owner(null, null, null, new ChannelFrame(pair, true));
        pair.Sender = sender;
        lock (Gate)
        {
            if (active > Capacity - 2)
                throw new InvalidOperationException("Root Task-i64 admission quota exhausted");
            EnqueueLocked(receiver);
            EnqueueLocked(sender);
            active += 2;
            try { EnsurePumpLocked(); }
            catch
            {
                Queue[(head + --count) % Capacity] = null;
                Queue[(head + --count) % Capacity] = null;
                active -= 2;
                throw;
            }
        }

        await Task.WhenAll(receiver.PhysicalDone, sender.PhysicalDone).ConfigureAwait(false);
        // The second fault can be a consequence of closing the channel.
        // Re-throw the first fault with its original stack and observe both.
        _ = sender.Outcome.Exception;
        _ = receiver.Outcome.Exception;
        if (pair.FirstFailure is { } error) ExceptionDispatchInfo.Throw(error);
        return new ChannelReceipt(await receiver.Outcome.ConfigureAwait(false),
            pair.ReadParks, pair.WriteParks, pair.JoinParks, sender.TimerHandoffs, true)
            { RendezvousTransfers = pair.RendezvousTransfers };
    }
}
