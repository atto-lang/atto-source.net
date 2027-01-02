using System.Diagnostics;

namespace Ores.Net.Runtime.Http;

/// <summary>When new code of an actor has proven itself: after so many receives and so much time
/// without a failure. With 0 for both, no actor keeps its earlier state.</summary>
internal readonly record struct SourceActorTrialLimits(int Receives, TimeSpan Time)
{
    internal static readonly SourceActorTrialLimits Default = new(100, TimeSpan.FromSeconds(60));
    internal bool None => Receives == 0 && Time == TimeSpan.Zero;
}

/// <summary>What an actor may give up to return to the code of its kept state.</summary>
/// <param name="Lose">How many changes of its state, if its present state cannot be carried back.</param>
/// <param name="AtOnce">It does not try to carry its present state back first.</param>
internal readonly record struct SourceActorReturn(long Lose, bool AtOnce = false);

// The trial of an upgrade (atto-spec chapter 27, section 3.5): until new code has proven itself,
// the actor keeps the state and the code from before, and can go back to exactly those.
public sealed partial class SourceMailActorRef
{
    private sealed class Trial(SourceActorVersion version, SourceActorTrialLimits limits)
    {
        private readonly object _gate = new();
        private int _receives;
        private long _since = Stopwatch.GetTimestamp();
        private CancellationTokenSource? _timer;
        private long _changes;

        /// <summary>The last code that had proven itself, and its last state.</summary>
        internal SourceActorVersion Version { get; } = version;
        internal ActorArenaBudget.Spare Kept { get; set; } = null!;
        internal object?[]? Values => (object?[]?)Kept.Value;
        /// <summary>How many turns have left another state behind since.</summary>
        internal long Changes => Volatile.Read(ref _changes);
        internal void Change() => Volatile.Write(ref _changes, _changes + 1);

        /// <summary>The present code starts to prove itself, because it is new or has failed.</summary>
        internal void Begin() { lock (_gate) (_receives, _since) = (0, Stopwatch.GetTimestamp()); }

        private bool OverLocked(out TimeSpan left)
        {
            left = limits.Time - Stopwatch.GetElapsedTime(_since);
            return _receives >= limits.Receives && left <= TimeSpan.Zero;
        }

        /// <summary>One more receive. True if the trial is over; <paramref name="later"/> is called
        /// if only time is missing, because the actor may not get another message.</summary>
        internal bool Finished(Action later)
        {
            CancellationTokenSource timer;
            TimeSpan left;
            lock (_gate)
            {
                if (_receives < int.MaxValue) ++_receives;
                if (OverLocked(out left)) return true;
                if (_receives < limits.Receives || _timer is not null) return false;
                timer = _timer = new();
            }
            _ = EndsInAsync(left, timer.Token, later);
            return false;
        }

        private async Task EndsInAsync(TimeSpan left, CancellationToken released, Action later)
        {
            for (;;)
            {
                // It counts whole milliseconds, so without one more it can end too early.
                try { await Task.Delay(left + TimeSpan.FromMilliseconds(1), released).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                lock (_gate)
                {
                    bool over = OverLocked(out left);
                    // It failed meanwhile and has more to receive: then the last receive asks again.
                    if (!over && _receives >= limits.Receives) continue;
                    _timer = null;
                    if (!over) return;
                }
                later();
                return;
            }
        }

        internal void Release()
        {
            Kept.Release();
            lock (_gate) _timer?.Cancel();
        }
    }

    internal SourceActorTrialLimits TrialLimits { get; init; } = SourceActorTrialLimits.Default;
    // Begins on the actor's own turn. It can end on any thread, always through EndTrial.
    private Trial? _trial;
    // Turn-confined: the code has failed for good, and what the running start began with.
    private bool _failedForGood;
    private object?[]? _startedFrom;
    // Turn-confined: messages that are still on their way here and that nobody can read any more.
    private int _unreadable;

    private bool EndTrial(Trial? trial)
    {
        if (trial is null || Interlocked.CompareExchange(ref _trial, null, trial) != trial) return false;
        trial.Release();
        return true;
    }

    /// <summary>The operator accepts the present code.</summary>
    internal void AcceptUpgrade() => EndTrial(Volatile.Read(ref _trial));

    /// <summary>Whether it can become <paramref name="version"/> without a way for its present state.</summary>
    private bool KeepsStateOf(SourceActorVersion version, SourceActorReturn back) =>
        Volatile.Read(ref _trial) is { Values: not null } trial && trial.Version.RunsSameCode(version) && trial.Changes <= back.Lose;

    private void BeginTrial(SourceActorVersion from, SourceActorVersion to, object?[] old)
    {
        if (_durable || TrialLimits.None || from.RunsSameCode(to)) return;
        var trial = new Trial(from, TrialLimits);
        try
        {
            trial.Kept = _runtime.ReserveSpare(old, BytesOf(old), () =>
            {
                if (Interlocked.CompareExchange(ref _trial, null, trial) == trial)
                    _report("actor " + _name + " gives up its state from before the upgrade, because memory is short");
            });
        }
        catch (Exception full) when (full is InvalidOperationException or OverflowException)
        {
            _report("actor " + _name + " changes its code without a trial, because there is no memory for its state from before");
            return;
        }
        Volatile.Write(ref _trial, trial);
        // The budget may have taken it back before the actor had it.
        if (trial.Values is null) EndTrial(trial);
    }

    private static int BytesOf(object?[] values)
    {
        long bytes = 16;
        foreach (object? value in values)
            bytes += 16 + value switch
            {
                string text => 2L * text.Length,
                Array[] columns => columns.Sum(column => column is string[] texts ? texts.Sum(text => 16 + 2L * text.Length) : 8L * column.Length),
                _ => 0
            };
        return checked((int)bytes);
    }

    private void FinishedOnTrial()
    {
        if (_trial is { } trial && trial.Finished(() => EndTrial(trial))) EndTrial(trial);
    }

    /// <summary>The values of a state for other code, if there is a way.</summary>
    private object?[] Carry(SourceActorVersion from, SourceActorVersion to, object?[] values)
    {
        if (from.RefusalsInMemoryTo(to) is { Count: > 0 } reasons) throw new InvalidOperationException(reasons[0]);
        object?[] carried = [];
        InContext(() => carried = from.Migrate(to, values));
        return carried;
    }

    private void ReportReturn(long lost, string? cause)
    {
        if (lost == 0 && cause is null) return;
        _report("actor " + _name + " went back to its code and state from before the upgrade" +
            (lost == 0 ? "" : lost == 1 ? ", and 1 later change of its state is lost" : $", and {lost} later changes of its state are lost") +
            (cause is null ? "" : ": " + cause));
    }

    /// <summary>The code has failed for good while it is on trial. Chooses what the actor runs
    /// instead, and gives the values that it starts with. Null if it has to end.</summary>
    private object?[]? Instead(Exception failure, object?[] present)
    {
        if (_trial is not { } trial || trial.Values is not { } kept) return null;
        SourceActorVersion failed = _version!, earlier = trial.Version;
        PendingUpgrade? waiting;
        lock (_gate)
        {
            waiting = _upgrade;
            // Nobody else decides about it from here on.
            if (waiting is not null) waiting.Running = true;
        }
        _failures.Clear();
        object?[]? values = null;
        if (waiting is not null && !waiting.Version.RunsSameCode(earlier))
        {
            // What was published meanwhile comes first.
            try { values = Carry(failed, waiting.Version, present); }
            catch (Exception none)
            {
                waiting.Version.Tally?.Fail();
                _report("actor " + _name + " kept its code after a failed upgrade: " + none.Message);
                lock (_gate) _upgrade = null;
                waiting.Done.TrySetResult(new(SourceActorUpgradeOutcome.MigrationFailed, _generation, [none.Message]));
                waiting = null;
            }
            if (values is not null)
            {
                trial.Begin();
                _report("actor " + _name + " goes on with the version that was published meanwhile, because its code failed: " + failure.Message);
                Install(waiting!.Version, waiting, "newer");
                return values;
            }
        }
        bool same = failed.RunsSameCode(earlier);
        if (!same && trial.Changes != 0)
            try { values = Carry(failed, earlier, present); }
            catch (Exception) { } // then it is the kept one
        if (values is null)
        {
            values = earlier.ValuesFor(earlier, kept);
            long lost = trial.Changes;
            EndTrial(trial);
            ReportReturn(lost, failure.Message);
        }
        else
        {
            trial.Begin();
            _report("actor " + _name + " goes back to its code from before the upgrade: " + failure.Message);
        }
        Install(earlier, waiting, "earlier");
        return values;
    }

    // Other code takes the place of code that failed. Mail that it cannot read is lost.
    private void Install(SourceActorVersion version, PendingUpgrade? answered, string which)
    {
        int lost;
        long generation;
        (SourceActorVersion Version, SourceActorDrain Drain, SourceActorReturn Back)? next;
        lock (_gate)
        {
            int unreadable = CountOldMailLocked(version);
            (lost, _unreadable) = (Math.Max(0, unreadable - _unreadable), unreadable);
            _upgrade = null;
            (next, _next) = (_next, null);
            _version = version;
            _factory = version.Restart;
            _faults = 0;
            generation = ++_generation;
        }
        // Those that have arrived go now, and the others when they arrive.
        for (int left = _deferred.Count; left > 0; --left)
        {
            var waiting = _deferred.Dequeue();
            if (!DropUnreadable(waiting.Sequence, waiting.Payload)) _deferred.Enqueue(waiting);
        }
        if (lost != 0) _report($"actor {_name} lost {lost} {(lost == 1 ? "message" : "messages")} that its {which} code cannot read");
        answered?.Done.TrySetResult(new(SourceActorUpgradeOutcome.Committed, generation, []));
        if (next is { } chosen) MoveTo(chosen.Version, chosen.Drain, chosen.Back);
    }

    private bool DropUnreadable(long sequence, object payload)
    {
        if (_unreadable == 0 || _version is not { } version || Reads(version, payload)) return false;
        --_unreadable;
        Drop(sequence, payload);
        return true;
    }

    // A start that failed is not repeated, but on trial the actor goes back.
    private bool StartsInstead(ActorContext context, Frame frame, Exception failure)
    {
        if (_startedFrom is not { } present || _behavior is not null || _interrupted || _stopRequested || Kept() is null) return false;
        frame.Retired = true;
        _report("actor " + _name + " failed to start: " + failure.Message);
        object?[]? values = Instead(failure, present);
        if (values is null) return false;
        _exclusive = null;
        if (_holder == frame) _holder = null;
        ForgetRetired();
        _tasks = 0;
        StopCleaning();
        ReleaseFrames(context);
        frame.Built?.Release(context);
        _stored = values;
        _restarted = true;
        Start(context);
        SchedulePump();
        return true;
    }
}
