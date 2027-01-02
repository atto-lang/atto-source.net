using static Ores.Net.Runtime.Http.AttoSupervisorBoundaryV1;

namespace Ores.Net.Runtime.Http;

/// <summary>Checks the life of one actor against the shared state machines of a supervisor
/// and its child (docs/ACTOR_BOUNDARY_CHECK_V1.md). Only for tests: ATTO_ACTOR_BOUNDARY=1
/// turns it on. The runtime says what happens to an actor, and this steps both machines. It
/// decides nothing. The process stops when something happens that the table does not allow in
/// that state. Same rules as in atto-source.llvm and atto-source.java.</summary>
internal sealed class AttoActorBoundaryCheckV1(string name, Action<string>? onViolation = null)
{
    internal static readonly bool On = Environment.GetEnvironmentVariable("ATTO_ACTOR_BOUNDARY") == "1";
    private const int Trail = 24;

    private readonly object _gate = new(); // the innermost one: nothing is called with it
    private readonly Queue<string> _trail = new();
    private ChildState? _child; // null: there has been none
    private SlotState _slot = SlotInitial;
    private int _open, _limit = 1;

    internal void Spawn(bool stopping)
    {
        lock (_gate)
        {
            StepSlot(SlotEvent.Spawn);
            if (stopping) StepChild(ChildEvent.Stop);
        }
    }

    /// <summary>From above: the program ends, or the slot is given up. It does not start again.</summary>
    internal void Shut() { lock (_gate) StepSlot(SlotEvent.Stop); }

    /// <summary><c>stop!</c>: it finishes the mail it has.</summary>
    internal void Stop() { lock (_gate) if (_child is not null) StepChild(ChildEvent.Stop); }

    internal void Started() { lock (_gate) StepChild(ChildEvent.InitOk); }

    /// <summary>Turns while it stops, or after a failure, settle what it owns. The table has no events for them.</summary>
    internal void Mail(int limit)
    {
        lock (_gate)
        {
            _limit = limit;
            if (_child != ChildState.StoppingSettling) StepChild(ChildEvent.Mail);
        }
    }

    internal void Suspend() { lock (_gate) if (Serves) StepChild(ChildEvent.Suspend); }

    internal void Resume() { lock (_gate) if (Serves) StepChild(ChildEvent.Resume); }

    /// <summary>A receive is over. One that only waited for its tasks, or was cancelled, had no turn.</summary>
    internal void Ended()
    {
        lock (_gate)
        {
            if (Waits) StepChild(ChildEvent.Resume);
            if (Serves) StepChild(ChildEvent.TurnEnd);
        }
    }

    internal void Failed() { lock (_gate) StepChild(Starts ? ChildEvent.InitFail : ChildEvent.Panic); }

    /// <summary>Everything of the incarnation is gone and the next one starts.</summary>
    internal void Restarted(bool stopping)
    {
        lock (_gate)
        {
            StepChild(ChildEvent.OwnedSettled, again: true);
            StepSlot(SlotEvent.BackoffElapsed);
            if (stopping) StepChild(ChildEvent.Stop);
        }
    }

    internal void Over(bool failed)
    {
        lock (_gate)
        {
            if (_child is null) { _child = ChildState.Done; return; } // it never ran
            if (failed && _child != ChildState.Failing) StepChild(Starts ? ChildEvent.InitFail : ChildEvent.Panic);
            StepChild(ChildEvent.OwnedSettled);
        }
    }

    /// <summary><paramref name="due"/>: it is to run other code, and has handled the mail that only its present code can read.</summary>
    internal void Route(bool due)
    {
        lock (_gate)
        {
            if (due && Serves && !Upgrades) StepSlot(SlotEvent.Promote);
            else if (!due && Upgrades) StepChild(ChildEvent.UpgradeWithdrawn);
        }
    }

    internal void Late(bool cancel)
    {
        lock (_gate)
            if (Upgrades && _child != ChildState.LiveUpgradingSwitching) StepChild(cancel ? ChildEvent.DrainCancel : ChildEvent.DrainTimeout);
    }

    internal void Switched(bool done) { lock (_gate) StepChild(done ? ChildEvent.SwitchOk : ChildEvent.SwitchFail); }

    private bool Starts => _child is ChildState.Starting or ChildState.StoppingStarting;
    private bool Waits => _child is ChildState.LiveServingSuspended or ChildState.LiveUpgradingDrainingSuspended;
    private bool Upgrades => _child is ChildState.LiveUpgradingDrainingTurn or ChildState.LiveUpgradingDrainingSuspended or ChildState.LiveUpgradingSwitching;
    private bool Serves => Waits || _child is ChildState.LiveServingIdle or ChildState.LiveServingTurn or ChildState.LiveUpgradingDrainingTurn or ChildState.LiveUpgradingSwitching;

    private void StepSlot(SlotEvent what, bool again = false)
    {
        var row = Step(AttoSupervisorBoundaryV1.Slot, _slot, what, guard => guard switch
        {
            SlotGuard.Budget => again,
            SlotGuard.Exhausted => !again,
            // An actor is sent to other code by Route, so at any other moment nothing is due.
            SlotGuard.RouteStale => what == SlotEvent.Promote,
            SlotGuard.RouteOk => what != SlotEvent.Promote,
            _ => true,
        });
        _slot = row.Target!.Value;
        switch (row.Emit)
        {
            case SlotEmit.StartChild:
                if (_child is not null and not ChildState.Done) throw Violation("StartChild");
                _child = ChildInitial;
                _open = 0;
                break;
            case SlotEmit.SendStop: StepChild(ChildEvent.Stop); break;
            case SlotEmit.SendUpgrade: StepChild(ChildEvent.Upgrade); break;
        }
    }

    private void StepChild(ChildEvent what, bool again = false)
    {
        ChildState? before = _child;
        if (before is not { } state) throw Violation(what.ToString());
        var row = Step(Child, state, what, guard => guard switch
        {
            ChildGuard.Admit => _open < _limit,
            ChildGuard.Full => _open >= _limit,
            ChildGuard.Last => _open == 1,
            ChildGuard.More => _open > 1,
            _ => true,
        });
        _child = row.Target;
        // The runtime only says Mail when it has taken the message.
        if (what == ChildEvent.Mail && (_child == before || ++_open > _limit)) throw Violation("a message was taken");
        if (what == ChildEvent.TurnEnd) --_open;
        if (_child == ChildState.LiveUpgradingSwitching && _open != 0) throw Violation("the code changes while a receive is open");
        switch (row.Emit)
        {
            case ChildEmit.Ready: StepSlot(SlotEvent.Ready); break;
            case ChildEmit.Stopped: StepSlot(SlotEvent.Stopped); break;
            case ChildEmit.Failed: StepSlot(SlotEvent.Failed, again); break;
            case ChildEmit.UpgradeOk: StepSlot(SlotEvent.UpgradeOk); break;
            case ChildEmit.UpgradeRefused: StepSlot(SlotEvent.UpgradeRefused); break;
        }
    }

    private Row<TState, TEvent, TGuard, TEmit> Step<TState, TEvent, TGuard, TEmit>(
        Row<TState, TEvent, TGuard, TEmit>[] rows, TState state, TEvent what, Func<TGuard, bool> holds)
        where TState : struct where TEvent : struct where TGuard : struct where TEmit : struct
    {
        foreach (var row in rows)
        {
            if (!row.State.Equals(state) || !row.Event.Equals(what) || !holds(row.Guard)) continue;
            if (row.Target is null) break;
            if (_trail.Count == Trail) _trail.Dequeue();
            _trail.Enqueue(typeof(TState).Name[..^5] + "." + what);
            return row;
        }
        throw Violation(typeof(TState).Name[..^5] + "." + what);
    }

    private InvalidOperationException Violation(string what)
    {
        string text = "atto: actor " + name + ": `" + what + "` cannot happen here: child=" + (_child?.ToString() ?? "-") +
            " slot=" + _slot + " open=" + _open + "\natto: before that: " + string.Join(' ', _trail);
        if (onViolation is not null) onViolation(text);
        else Environment.FailFast(text);
        return new InvalidOperationException(text);
    }
}
