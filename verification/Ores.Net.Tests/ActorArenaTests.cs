using Ores.Net.Runtime;

internal static class ActorArenaTests
{
    private static void ExpectFailure(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidOperationException or
                                   ArgumentException or ArgumentOutOfRangeException) { return; }
        throw new Exception("expected arena rejection");
    }

    public static void Run()
    {
        using var a = new ActorArena(101, 1);
        using var b = new ActorArena(102, 1);
        var ta = a.BeginTurn(101, 1);
        var tb = b.BeginTurn(102, 1);
        var h = a.Allocate(ta, 2);
        a.Write(ta, h, new byte[] { 7, 9 });
        if (!a.Read(ta, h).SequenceEqual(new byte[] { 7, 9 }))
            throw new Exception("persistent arena read/write");
        ExpectFailure(() => b.Read(tb, h));
        ExpectFailure(() => a.Read(tb, h));
        var copy = a.Read(ta, h);
        copy[0] = 99;
        if (a.Read(ta, h)[0] != 7) throw new Exception("read returned mutable alias");
        var scratch = a.AllocateScratch(ta, 2);
        a.WriteScratch(ta, scratch, new byte[] { 5, 6 });
        // Even an in-bounds range must refer to an issued scratch allocation,
        // not a fabricated subrange of the actor's scratch memory.
        var scratchType = typeof(ActorArena.Scratch);
        var flags = System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic;
        var domainField = scratchType.GetField("Domain", flags)
            ?? throw new Exception("scratch domain fixture unavailable");
        var scratchCtor = scratchType.GetConstructors(flags).Single();
        var forged = (ActorArena.Scratch)scratchCtor.Invoke(new object[] {
            (Guid)domainField.GetValue(scratch)!, ta, 1, 1
        });
        ExpectFailure(() => a.ReadScratch(ta, forged));
        if (!a.ReadScratch(ta, scratch).SequenceEqual(new byte[] { 5, 6 }))
            throw new Exception("valid issued scratch handle rejected");
        ExpectFailure(() => a.Dispose());
        a.EndTurn(ta);
        b.EndTurn(tb);
        var next = a.BeginTurn(101, 1);
        ExpectFailure(() => a.ReadScratch(next, scratch));
        var fresh = a.AllocateScratch(next, 2);
        if (!a.ReadScratch(next, fresh).SequenceEqual(new byte[] { 0, 0 }))
            throw new Exception("scratch bytes survived previous turn");
        if (a.Read(next, h)[0] != 7) throw new Exception("persistent bytes lost");
        a.Drop(next, h);
        ExpectFailure(() => a.Read(next, h));
        // A recycled native slot may never revive the retired generation,
        // and its new owner must observe zeroed rather than old bytes.
        var replacement = a.Allocate(next, 2);
        if (!a.Read(next, replacement).SequenceEqual(new byte[] { 0, 0 }))
            throw new Exception("recycled native slot was not zeroized");
        ExpectFailure(() => a.Read(next, h));
        a.Drop(next, replacement);
        for (var i = 0; i < 4096; ++i)
        {
            var transient = a.Allocate(next, 2);
            a.Write(next, transient, new byte[] { 7, 9 });
            a.Drop(next, transient);
            ExpectFailure(() => a.Read(next, transient));
        }
        a.EndTurn(next);
        a.Dispose(); a.Dispose();
        ExpectFailure(() => a.BeginTurn(101, 1));
        // Host CONTROL and actor carriers must not park on a held arena
        // monitor. Hold it on another thread and require fail-fast rejection.
        using (var contended = new ActorArena(510, 3))
        {
            var field = typeof(ActorArena).GetField("_gate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field is null) throw new Exception("arena monitor fixture unavailable");
            var gate = field.GetValue(contended)!;
            using var entered = new System.Threading.ManualResetEventSlim(false);
            using var release = new System.Threading.ManualResetEventSlim(false);
            var holder = new System.Threading.Thread(() =>
            {
                lock (gate)
                {
                    entered.Set();
                    release.Wait();
                }
            });
            holder.Start();
            try
            {
                if (!entered.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("arena contention fixture stalled");
                ExpectFailure(() => contended.BeginTurn(510, 3));
                ExpectFailure(contended.Dispose);
            }
            finally
            {
                release.Set();
                holder.Join();
            }
            var admitted = contended.BeginTurn(510, 3);
            contended.EndTurn(admitted);
            contended.Dispose();
        }
        // Carrier authority must retain the live Thread object itself, not a
        // recyclable ManagedThreadId integer. Keep the active turn valid, then
        // replace only the recorded carrier with a terminated Thread object:
        // access must fail until the real owning Thread reference is restored.
        using (var identityBound = new ActorArena(610, 4))
        {
            var turn = identityBound.BeginTurn(610, 4);
            var handle = identityBound.Allocate(turn, 2);
            identityBound.Write(turn, handle, new byte[] { 8, 6 });
            var carrierField = typeof(ActorArena).GetField("_carrier",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("carrier field fixture unavailable");
            if (carrierField.FieldType != typeof(System.Threading.Thread))
                throw new Exception("carrier field must retain Thread object identity");

            var finished = new System.Threading.Thread(() => { });
            finished.Start();
            if (!finished.Join(TimeSpan.FromSeconds(5)))
                throw new Exception("terminated-carrier fixture stalled");
            carrierField.SetValue(identityBound, finished);
            ExpectFailure(() => identityBound.Read(turn, handle));

            carrierField.SetValue(identityBound, System.Threading.Thread.CurrentThread);
            if (!identityBound.Read(turn, handle).SequenceEqual(new byte[] { 8, 6 }))
                throw new Exception("restored live carrier identity rejected");
            identityBound.EndTurn(turn);
        }

        // A suspended actor may resume on another carrier only after ending
        // the previous admitted turn. Persistent bytes survive the handoff.
        using (var migrating = new ActorArena(711, 2))
        {
            var firstTurn = migrating.BeginTurn(711, 2);
            var persistent = migrating.Allocate(firstTurn, 3);
            migrating.Write(firstTurn, persistent, new byte[] { 4, 2, 1 });
            Exception? failure = null;
            var wrongCarrier = new System.Threading.Thread(() =>
            {
                try
                {
                    ExpectFailure(() => migrating.Read(firstTurn, persistent));
                    ExpectFailure(() => migrating.BeginTurn(711, 2));
                }
                catch (Exception ex) { failure = ex; }
            });
            wrongCarrier.Start();
            if (!wrongCarrier.Join(TimeSpan.FromSeconds(5)))
                throw new Exception("actor wrong-carrier test stalled");
            if (failure is not null) throw new Exception("wrong carrier admission", failure);
            migrating.EndTurn(firstTurn);

            failure = null;
            var nextCarrier = new System.Threading.Thread(() =>
            {
                try
                {
                    var secondTurn = migrating.BeginTurn(711, 2);
                    if (!migrating.Read(secondTurn, persistent)
                                  .SequenceEqual(new byte[] { 4, 2, 1 }))
                        throw new Exception("persistent data lost on carrier migration");
                    ExpectFailure(() => migrating.Read(firstTurn, persistent));
                    migrating.EndTurn(secondTurn);
                }
                catch (Exception ex) { failure = ex; }
            });
            nextCarrier.Start();
            if (!nextCarrier.Join(TimeSpan.FromSeconds(5)))
                throw new Exception("actor migration test stalled");
            if (failure is not null) throw new Exception("carrier migration", failure);
        }
        // Lifetime-only external leases model continuations, FFI and I/O
        // callbacks. Retirement must revoke arena operations immediately but
        // keep native storage pinned until the last lease is released.
        var quiescing = new ActorArena(1201, 9);
        var qt = quiescing.BeginTurn(1201, 9);
        var qh = quiescing.Allocate(qt, 4);
        quiescing.Write(qt, qh, new byte[] { 1, 4, 9, 16 });
        var external = quiescing.AcquireExternalLease(qt);
        if (quiescing.OutstandingExternalLeases != 1)
            throw new Exception("external arena lease was not charged");
        quiescing.EndTurn(qt);
        quiescing.Dispose();
        if (!quiescing.Retired || quiescing.PhysicallyDisposed)
            throw new Exception("external lease did not pin physical actor memory");
        ExpectFailure(() => quiescing.BeginTurn(1201, 9));

        Exception? leaseReleaseFailure = null;
        var callbackCarrier = new System.Threading.Thread(() =>
        {
            try
            {
                external.Dispose();
                external.Dispose(); // idempotent even on callback cleanup retry
            }
            catch (Exception failure) { leaseReleaseFailure = failure; }
        });
        callbackCarrier.Start();
        if (!callbackCarrier.Join(TimeSpan.FromSeconds(5)))
            throw new Exception("external lease release stalled");
        if (leaseReleaseFailure is not null)
            throw new Exception("external lease release failed", leaseReleaseFailure);
        if (!quiescing.PhysicallyDisposed || quiescing.OutstandingExternalLeases != 0)
            throw new Exception("last external lease did not trigger physical reclaim");
        quiescing.Dispose();
        // Runtime bridge: register the Task while the turn is valid, then
        // prove completion may release its lifetime pin from a different carrier.
        using var taskPinned = new ActorArena(405, 1);
        var taskTurn = taskPinned.BeginTurn(405, 1);
        var completion = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var trackedCompletion = taskPinned.TrackExternalCompletion(taskTurn, completion.Task);
        if (taskPinned.OutstandingExternalLeases != 1)
            throw new Exception("Task bridge did not acquire external lifetime pin");
        taskPinned.EndTurn(taskTurn);
        taskPinned.Dispose();
        if (!taskPinned.Retired || taskPinned.PhysicallyDisposed)
            throw new Exception("pending Task must pin physical actor arena lifetime");
        completion.SetResult(17);
        if (trackedCompletion.GetAwaiter().GetResult() != 17)
            throw new Exception("tracked Task result changed");
        if (!taskPinned.PhysicallyDisposed || taskPinned.OutstandingExternalLeases != 0)
            throw new Exception("Task completion did not release actor arena lifetime");


        // Concurrent external completions: retirement must remain pinned until
        // both independently charged leases settle, even on cancellation/fault.
        using var failedPinned = new ActorArena(406, 1);
        var failedTurn = failedPinned.BeginTurn(406, 1);
        var cancelled = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var faulted = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledBridge = failedPinned.TrackExternalCompletion(failedTurn, cancelled.Task);
        var faultedBridge = failedPinned.TrackExternalCompletion(failedTurn, faulted.Task);
        if (failedPinned.OutstandingExternalLeases != 2)
            throw new Exception("two independent lifetime charges required");
        failedPinned.EndTurn(failedTurn);
        failedPinned.Dispose();
        cancelled.SetCanceled();
        try
        {
            cancelledBridge.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            throw new Exception("cancelled bridge unexpectedly succeeded");
        }
        catch (OperationCanceledException) { }
        if (failedPinned.PhysicallyDisposed || failedPinned.OutstandingExternalLeases != 1)
            throw new Exception("cancelled bridge released another owner's lease");
        var injected = new ApplicationException("injected external completion fault");
        faulted.SetException(injected);
        try
        {
            faultedBridge.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            throw new Exception("faulted bridge unexpectedly succeeded");
        }
        catch (ApplicationException ex) when (ReferenceEquals(ex, injected)) { }
        if (!failedPinned.PhysicallyDisposed || failedPinned.OutstandingExternalLeases != 0)
            throw new Exception("faulted final bridge leaked the retired arena");

        // The factory overload must pin before publishing external work.
        using var factoryArena = new ActorArena(407, 1);
        var factoryTurn = factoryArena.BeginTurn(407, 1);
        var factoryCalls = 0;
        var factoryPending = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryTracked = factoryArena.TrackExternalCompletion<int>(factoryTurn, () =>
        {
            ++factoryCalls;
            if (factoryArena.OutstandingExternalLeases != 1)
                throw new Exception("external work started before lifetime pin");
            return factoryPending.Task;
        });
        if (factoryCalls != 1 || factoryArena.OutstandingExternalLeases != 1)
            throw new Exception("external factory did not start exactly once");
        var factoryError = new ApplicationException("injected factory failure");
        try
        {
            factoryArena.TrackExternalCompletion<int>(factoryTurn, () => throw factoryError);
            throw new Exception("throwing factory unexpectedly succeeded");
        }
        catch (ApplicationException ex) when (ReferenceEquals(ex, factoryError)) { }
        ExpectFailure(() => factoryArena.TrackExternalCompletion<int>(factoryTurn, () => null!));
        if (factoryArena.OutstandingExternalLeases != 1)
            throw new Exception("failed factory changed another operation's lifetime pin");
        var alreadyDone = factoryArena.TrackExternalCompletion<int>(factoryTurn,
            () => System.Threading.Tasks.Task.FromResult(42));
        if (alreadyDone.GetAwaiter().GetResult() != 42 || factoryArena.OutstandingExternalLeases != 1)
            throw new Exception("settled factory retained a phantom lifetime pin");
        factoryArena.EndTurn(factoryTurn);
        factoryArena.Dispose();
        ExpectFailure(() => factoryArena.TrackExternalCompletion<int>(factoryTurn, () =>
        {
            ++factoryCalls;
            return System.Threading.Tasks.Task.FromResult(0);
        }));
        if (factoryCalls != 1 || factoryArena.PhysicallyDisposed)
            throw new Exception("retired actor started external work or freed pinned memory");
        factoryPending.SetResult(17);
        if (factoryTracked.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != 17 ||
            !factoryArena.PhysicallyDisposed || factoryArena.OutstandingExternalLeases != 0)
            throw new Exception("factory completion failed to release last lifetime pin");

        // Independent incarnations of the same actor identity. A late old
        // completion can settle only its own retired arena, never a new pin.
        using var oldIncarnation = new ActorArena(408, 1);
        var oldTurn = oldIncarnation.BeginTurn(408, 1);
        var oldCompletion = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var oldTracked = oldIncarnation.TrackExternalCompletion(oldTurn, oldCompletion.Task);
        oldIncarnation.EndTurn(oldTurn);
        oldIncarnation.Dispose();
        if (!oldIncarnation.Retired || oldIncarnation.PhysicallyDisposed ||
            oldIncarnation.OutstandingExternalLeases != 1)
            throw new Exception("old incarnation must remain pinned");
        using var newIncarnation = new ActorArena(408, 2);
        var newTurn = newIncarnation.BeginTurn(408, 2);
        var newCompletion = new System.Threading.Tasks.TaskCompletionSource<int>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var newTracked = newIncarnation.TrackExternalCompletion(newTurn, newCompletion.Task);
        newIncarnation.EndTurn(newTurn);
        newIncarnation.Dispose();
        oldCompletion.SetResult(7);
        if (oldTracked.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != 7 ||
            !oldIncarnation.PhysicallyDisposed || oldIncarnation.OutstandingExternalLeases != 0)
            throw new Exception("old incarnation did not settle independently");
        if (!newIncarnation.Retired || newIncarnation.PhysicallyDisposed ||
            newIncarnation.OutstandingExternalLeases != 1 || newTracked.IsCompleted)
            throw new Exception("late old completion disturbed replacement lifetime pin");
        newCompletion.SetResult(42);
        if (newTracked.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != 42 ||
            !newIncarnation.PhysicallyDisposed || newIncarnation.OutstandingExternalLeases != 0)
            throw new Exception("new incarnation did not settle its own lifetime pin");

        // Two callback carriers race with retirement. Keep a third pin
        // as an explicit barrier: neither duplicate release nor retirement
        // may reclaim until that last independent pin is settled.
        for (int iteration = 0; iteration < 8; ++iteration)
        {
            var incarnation = (ulong)iteration + 1;
            using var racing = new ActorArena(409, incarnation);
            var racingTurn = racing.BeginTurn(409, incarnation);
            var first = racing.AcquireExternalLease(racingTurn);
            var second = racing.AcquireExternalLease(racingTurn);
            var last = racing.AcquireExternalLease(racingTurn);
            racing.EndTurn(racingTurn);
            using var startRace = new System.Threading.ManualResetEventSlim(false);
            var releaseFirst = System.Threading.Tasks.Task.Run(() =>
            {
                if (!startRace.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("first release barrier timed out");
                first.Dispose();
                first.Dispose();
            });
            var releaseSecond = System.Threading.Tasks.Task.Run(() =>
            {
                if (!startRace.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("second release barrier timed out");
                second.Dispose();
                second.Dispose();
            });
            startRace.Set();
            // Dispose is explicitly nonblocking and may reject a busy gate.
            // Do not confuse documented contention with a lifetime failure.
            try { racing.Dispose(); }
            catch (InvalidOperationException ex) when (ex.Message == "actor arena busy") { }
            System.Threading.Tasks.Task.WhenAll(releaseFirst, releaseSecond)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            racing.Dispose(); // retry only after callback carriers settle
            if (!racing.Retired || racing.PhysicallyDisposed ||
                racing.OutstandingExternalLeases != 1)
                throw new Exception("racing releases consumed independent retirement pin");
            last.Dispose();
            last.Dispose();
            if (!racing.PhysicallyDisposed || racing.OutstandingExternalLeases != 0)
                throw new Exception("last racing pin did not reclaim arena exactly once");
        }

        // Duplicate disposal of the SAME lease from two callback carriers
        // must consume exactly one pin. Independent sentinel must survive.
        for (int iteration = 0; iteration < 8; ++iteration)
        {
            var incarnation = (ulong)iteration + 1;
            using var duplicateRace = new ActorArena(410, incarnation);
            var turn = duplicateRace.BeginTurn(410, incarnation);
            var shared = duplicateRace.AcquireExternalLease(turn);
            var sentinel = duplicateRace.AcquireExternalLease(turn);
            duplicateRace.EndTurn(turn);
            duplicateRace.Dispose();
            using var gate = new System.Threading.ManualResetEventSlim(false);
            var releaseA = System.Threading.Tasks.Task.Run(() =>
            {
                if (!gate.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("duplicate release A barrier timed out");
                shared.Dispose();
            });
            var releaseB = System.Threading.Tasks.Task.Run(() =>
            {
                if (!gate.Wait(TimeSpan.FromSeconds(5)))
                    throw new Exception("duplicate release B barrier timed out");
                shared.Dispose();
            });
            gate.Set();
            System.Threading.Tasks.Task.WhenAll(releaseA, releaseB)
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (duplicateRace.PhysicallyDisposed ||
                duplicateRace.OutstandingExternalLeases != 1)
                throw new Exception("concurrent duplicate disposal consumed sentinel pin");
            sentinel.Dispose();
            if (!duplicateRace.PhysicallyDisposed ||
                duplicateRace.OutstandingExternalLeases != 0)
                throw new Exception("sentinel did not release final lifetime pin");
        }

        // Repeated full-arena admission failures must preserve all
        // existing owners. One freed slot admits exactly one replacement.
        using (var full = new ActorArena(411, 1))
        {
            var fullTurn = full.BeginTurn(411, 1);
            var handles = new ActorArena.Handle[ActorArena.SlotCount];
            for (int i = 0; i < handles.Length; ++i)
            {
                handles[i] = full.Allocate(fullTurn, 2);
                full.Write(fullTurn, handles[i], new byte[] { (byte)i, 42 });
            }
            for (int attempt = 0; attempt < 3; ++attempt)
            {
                try
                {
                    full.Allocate(fullTurn, 2);
                    throw new Exception("full arena admitted an extra slot");
                }
                catch (InvalidOperationException ex) when (ex.Message == "actor arena slot quota exhausted") { }
                for (int i = 0; i < handles.Length; ++i)
                    if (!full.Read(fullTurn, handles[i]).SequenceEqual(new byte[] { (byte)i, 42 }))
                        throw new Exception("quota denial changed an existing owner");
            }
            var retiredHandle = handles[0];
            full.Drop(fullTurn, retiredHandle);
            handles[0] = full.Allocate(fullTurn, 2);
            if (!full.Read(fullTurn, handles[0]).SequenceEqual(new byte[] { 0, 0 }))
                throw new Exception("reused slot retained retired bytes");
            ExpectFailure(() => full.Drop(fullTurn, retiredHandle));
            full.Write(fullTurn, handles[0], new byte[] { 0, 42 });
            ExpectFailure(() => full.Allocate(fullTurn, 2));
            for (int i = 0; i < handles.Length; ++i)
            {
                if (!full.Read(fullTurn, handles[i]).SequenceEqual(new byte[] { (byte)i, 42 }))
                    throw new Exception("replacement changed another slot");
                full.Drop(fullTurn, handles[i]);
            }
            full.EndTurn(fullTurn);
        }

        using var restarted = new ActorArena(101, 2);
        var tr = restarted.BeginTurn(101, 2);
        ExpectFailure(() => restarted.Read(tr, h));
        restarted.EndTurn(tr);
    }
}
