namespace Ores.Net.Runtime.Http;

public sealed partial class SourceMailActorRef
{
    private sealed class Alarm(long id, object key, int milliseconds, object payload, bool periodic)
    {
        internal readonly long Id = id;
        internal readonly object Key = key;
        internal readonly int Delay = milliseconds;
        internal readonly object Payload = payload;
        internal readonly bool Periodic = periodic;
        internal Timer? Timer;
    }

    private static readonly object Inactivity = new();
    private Dictionary<object, Alarm>? _alarms;
    private Dictionary<long, Alarm>? _timedMail;
    private long _lastAlarm;

    private static SourceMailActorRef TimerOwner() =>
        Current ?? throw new InvalidOperationException("Actor timer outside a receive");

    public static void EndSelf() => TimerOwner().StopFromGuest();

    public static long ScheduleMail(string? name, long delay, object payload, bool periodic, bool idle)
    {
        if (delay is < 0 or > int.MaxValue || (periodic || idle) && delay == 0 ||
            name is { Length: 0 or > 128 } || payload is not (long or bool or string { Length: <= 1024 }))
            throw new InvalidOperationException("E_ACTOR_TIMER: invalid timer arguments");
        var owner = TimerOwner();
        lock (owner._gate)
        {
            if (owner._ended || owner._stopping) throw new InvalidOperationException("Actor is retiring");
            long id = checked(++owner._lastAlarm);
            object key = idle ? Inactivity : (object?)name ?? id;
            owner._alarms ??= [];
            if (owner._alarms.Count >= 64 && !owner._alarms.ContainsKey(key))
                throw new InvalidOperationException("E_ACTOR_TIMER: timer quota exhausted");
            owner.InstallAlarm(new Alarm(id, key, (int)delay, payload, periodic));
            return id;
        }
    }

    // The receive frame may retire immediately after subscribing. A direct
    // sleep belongs to the actor and must not resume on that frame's scheduler.
    public static long PipeSleep(long delay, long success, long failure) =>
        delay is >= 0 and <= 86_400_000
            ? ScheduleMail(null, delay, success, false, false)
            : ScheduleMail(null, 0, failure, false, false);

    public static long PipeToSelf(Task task, long success, long failure)
    {
        var owner = TimerOwner();
        lock (owner._gate)
        {
            if (owner._ended || owner._stopping) throw new InvalidOperationException("Actor is retiring");
            owner._alarms ??= [];
            if (owner._alarms.Count >= 64) throw new InvalidOperationException("E_ACTOR_PIPE: quota exhausted");
            long id = checked(++owner._lastAlarm);
            var pending = new Alarm(id, id, 0, success, false);
            owner._alarms.Add(id, pending);
            var weak = new WeakReference<SourceMailActorRef>(owner);
            var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            try
            {
                _ = task.ContinueWith(done =>
                {
                    _ = done.Exception;
                    if (!weak.TryGetTarget(out var target)) return;
                    lock (target._gate)
                    {
                        if (target._alarms?.GetValueOrDefault(id) != pending) return;
                        target.InstallAlarm(new Alarm(id, id, 0, done.IsCompletedSuccessfully ? success : failure, false));
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
            finally { flow.Dispose(); }
            return id;
        }
    }

    public static bool CancelMailTimer(object key)
    {
        var owner = TimerOwner();
        lock (owner._gate)
        {
            if (owner._alarms is null) return false;
            if (key is long id && owner._alarms.Values.FirstOrDefault(a => a.Id == id) is { } named)
                key = named.Key;
            if (!owner._alarms.Remove(key, out var alarm)) return false;
            alarm.Timer?.Dispose();
            return true;
        }
    }

    // No frame, cancellation scope or other guest context may flow to the timer thread.
    private void InstallAlarm(Alarm alarm)
    {
        var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        try { alarm.Timer = new Timer(_ => FireAlarm(alarm), null, alarm.Delay, Timeout.Infinite); }
        finally { flow.Dispose(); }
        if (_alarms!.TryGetValue(alarm.Key, out var previous)) previous.Timer?.Dispose();
        _alarms[alarm.Key] = alarm;
    }

    private void FireAlarm(Alarm alarm)
    {
        lock (_gate)
        {
            if (_alarms?.GetValueOrDefault(alarm.Key) != alarm || _ended || _stopping) return;
            var admission = Admit(alarm.Payload);
            if (admission.Error is { Code: 1 }) { alarm.Timer!.Change(1, Timeout.Infinite); return; }
            alarm.Timer!.Dispose();
            if (admission.Error is not null) { _alarms.Remove(alarm.Key); return; }
            (_timedMail ??= []).Add(admission.Value.Sequence, alarm);
        }
    }

    // The caller holds the actor gate. Delayed mail may have spent time
    // in either the physical mailbox or the serial actor's deferred queue.
    private bool BeginTimerDelivery(long sequence)
    {
        if (_timedMail is not null && _timedMail.Remove(sequence, out var alarm))
        {
            if (_alarms?.GetValueOrDefault(alarm.Key) != alarm) return false;
            _alarms.Remove(alarm.Key);
            if (alarm.Periodic && !_stopping)
                InstallAlarm(new Alarm(alarm.Id, alarm.Key, alarm.Delay, alarm.Payload, true));
        }
        if (!_stopping && _alarms?.GetValueOrDefault(Inactivity) is { } idle)
            InstallAlarm(new Alarm(idle.Id, Inactivity, idle.Delay, idle.Payload, false));
        return true;
    }

    private void RetireAlarms()
    {
        if (_alarms is null) return;
        foreach (var alarm in _alarms.Values) alarm.Timer?.Dispose();
        _alarms.Clear();
    }
}
