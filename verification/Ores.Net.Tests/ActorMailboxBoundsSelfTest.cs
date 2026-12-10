using Ores.Net.Runtime;

internal static class ActorMailboxBoundsSelfTest
{
    private static void CallerOwnedReceive()
    {
        Span<byte> output = stackalloc byte[8];
        foreach (bool native in new[] { false, true })
        {
            var budget = new ActorArenaBudget(1024);
            using var box = native ? new ActorMailbox(6, 32, 256, 8, budget)
                                   : new ActorMailbox(6, 32, 256);
            var cap = box.CurrentRef;
            byte[] input = { 7, 8, 9 };
            box.Send(cap, input);
            input[0] = 99;
            output.Fill(0xA5);
            if (box.TryReceiveInto(output[..2], out int shortCount) || shortCount != 0 ||
                box.QueuedMessages != 1 || output[0] != 0xA5 || output[1] != 0xA5)
                throw new Exception("short destination changed FIFO or bytes");
            if (!box.TryReceiveInto(output, out int n) || n != 3 ||
                output[0] != 7 || output[1] != 8 || output[2] != 9 || output[3] != 0xA5)
                throw new Exception("caller-owned receive did not preserve DATA snapshot");
            box.EnqueueTrustedDispatch(cap);
            box.Send(cap, ReadOnlySpan<byte>.Empty);
            output.Fill(0xA5);
            if (box.TryReceiveInto(output, out n) || n != 0 || output[0] != 0xA5 ||
                box.QueuedMessages != 2 || !box.TryReceiveEmptyDispatch())
                throw new Exception("caller-owned receive stole CONTROL");
            if (!box.TryReceiveInto(Span<byte>.Empty, out n) || n != 0 ||
                box.TryReceiveInto(output, out n) || n != 0 || output[0] != 0xA5)
                throw new Exception("empty DATA or empty FIFO misclassified");
            // Warm full queue and receive path; measure only the synchronous
            // receive operation. Native Send still allocates lease objects.
            input[0] = 42;
            for (int pass = 0; pass < 128; ++pass)
            {
                for (int i = 0; i < 32; ++i) box.Send(cap, input);
                for (int i = 0; i < 32; ++i)
                    if (!box.TryReceiveInto(output, out n) || n != 3 || output[0] != 42)
                        throw new Exception("warm receive lost DATA");
            }
            long allocated = 0;
            for (int pass = 0; pass < 128; ++pass)
            {
                for (int i = 0; i < 32; ++i) box.Send(cap, input);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 32; ++i)
                    if (!box.TryReceiveInto(output, out n) || n != 3 || output[0] != 42)
                        throw new Exception("measured receive lost DATA");
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            if (allocated != 0 || box.QueuedMessages != 0)
                throw new Exception("caller-owned receive allocated or leaked FIFO entries");
            box.Stop();
            output.Fill(0xA5);
            if (box.TryReceiveInto(output, out n) || n != 0 || output[0] != 0xA5 ||
                budget.ReservedBytes != 0)
                throw new Exception("stopped receive or native budget retirement failed");
            Console.WriteLine($"MAILBOX_CALLER_RECEIVE_PASS native={native} cycles=4096 managed_bytes=0");
        }
    }

    public static void Run()
    {
        static void DenyLimit(Action action)
        {
            try { action(); }
            catch (ArgumentOutOfRangeException) { return; }
            throw new Exception("unbounded actor mailbox accepted");
        }
        static void DenySend(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("actor mailbox capacity bypass");
        }
        DenyLimit(() => _ = new ActorMailbox(1, int.MaxValue, 1));
        DenyLimit(() => _ = new ActorMailbox(1, 1, int.MaxValue));
        DenyLimit(() => _ = new ActorMailbox(1, ActorMailbox.MaxMailboxMessages + 1, 1));
        DenyLimit(() => _ = new ActorMailbox(1, 1, ActorMailbox.MaxMailboxBytes + 1));
        var box = new ActorMailbox(2, ActorMailbox.MaxMailboxMessages,
            ActorMailbox.MaxMailboxBytes);
        var reference = box.CurrentRef;
        var input = new byte[ActorMailbox.MaxMessageBytes];
        input[0] = 7;
        for (var i = 0; i < 16; ++i) box.Send(reference, input);
        DenySend(() => box.Send(reference, input));
        input[0] = 9;
        if (!box.TryReceive(out var first) || first is null || first[0] != 7)
            throw new Exception("payload ownership violation");
        box.Send(reference, input);
        DenySend(() => box.Send(reference, input));
        box.Stop();
        DenySend(() => box.Send(reference, input));
        var fresh = box.Restart();
        DenySend(() => box.Send(reference, input));
        box.Send(fresh, Array.Empty<byte>());
        if (!box.TryReceive(out var empty) || empty is null || empty.Length != 0)
            throw new Exception("empty mailbox DATA was lost");
        var single = new ActorMailbox(3, maxMessages: 1, maxQueuedBytes: 1);
        var refSingle = single.CurrentRef;
        single.Send(refSingle, Array.Empty<byte>());
        DenySend(() => single.Send(refSingle, Array.Empty<byte>()));
        if (!single.TryReceive(out _)) throw new Exception("empty slot was not received");
        single.Send(refSingle, new byte[] { 42 });
        if (!single.TryReceive(out var payload) || payload is null || payload[0] != 42)
            throw new Exception("slot not released");
        // Disposal is terminal authority retirement, unlike a restartable Stop.
        // Inspect only the already-owned DATA array to prove queued secrets
        // are physically scrubbed rather than merely removed from the queue.
        var disposable = new ActorMailbox(4, maxMessages: 2, maxQueuedBytes: 8);
        var leased = disposable.CurrentRef;
        var sensitive = new byte[] { 7, 8, 9 };
        disposable.Send(leased, sensitive);
        var pendingField = typeof(ActorMailbox).GetField("_messages",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("Cannot inspect owned mailbox DATA for scrubbing");
        var queue = (System.Collections.IEnumerable)pendingField.GetValue(disposable)!;
        var enumerator = queue.GetEnumerator();
        if (!enumerator.MoveNext()) throw new Exception("Missing owned mailbox envelope");
        object envelope = enumerator.Current;
        var ownedBytes = (byte[])(envelope.GetType().GetProperty("Payload")?.GetValue(envelope)
            ?? throw new Exception("Missing owned DATA payload"));
        sensitive[0] = 99;
        if (ownedBytes[0] != 7)
            throw new Exception("Mailbox did not take a private DATA copy");
        disposable.Dispose();
        disposable.Dispose(); // idempotent and still terminal
        if (ownedBytes.Any(value => value != 0))
            throw new Exception("Disposed mailbox retained queued DATA bytes");
        if (disposable.TryReceive(out _))
            throw new Exception("Disposed mailbox delivered an erased envelope");
        DenySend(() => disposable.Send(leased, sensitive));
        try
        {
            _ = disposable.Restart();
            throw new Exception("Disposed mailbox resurrected local ActorRef authority");
        }
        catch (ObjectDisposedException) { }

        // Warm the private queue once. Empty DATA uses the shared empty byte array,
        // not a retainable nonempty buffer that could later expose another turn.
        using var warmed = new ActorMailbox(5, maxMessages: 32, maxQueuedBytes: 32);
        var cap = warmed.CurrentRef;
        for (int i = 0; i < 32; ++i) warmed.Send(cap, ReadOnlySpan<byte>.Empty);
        for (int i = 0; i < 32; ++i)
            if (!warmed.TryReceive(out var emptyWarm) || emptyWarm is null || emptyWarm.Length != 0)
                throw new Exception("warmup DATA lost");
        for (int i = 0; i < 4096; ++i)
        {
            warmed.Send(cap, ReadOnlySpan<byte>.Empty);
            if (!warmed.TryReceive(out _)) throw new Exception("warmup queue not drained");
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; ++i)
        {
            warmed.Send(cap, ReadOnlySpan<byte>.Empty);
            if (!warmed.TryReceive(out var received) || received is null || received.Length != 0)
                throw new Exception("measured empty DATA lost");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated != 0 || warmed.QueuedMessages != 0)
            throw new Exception("warmed empty mailbox metadata allocated or leaked queue entries");
        Console.WriteLine("MAILBOX_EMPTY_METADATA_PASS cycles=4096 managed_bytes=0");
        CallerOwnedReceive();
        Console.WriteLine("PASS .NET mailbox limits, exact byte refund, empty data, restart, dispose scrub");
    }
}
