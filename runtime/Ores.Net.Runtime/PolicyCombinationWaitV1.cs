namespace Ores.Net.Runtime;

using Channel = SelectableI64Channel;
using Probe = SelectableI64Channel.PolicyCombinationProbe;

/// Owner-pumped host wait. Readiness producers may run on any thread; they
/// only mark their captured round dirty. Deadline tokens are advisory and
/// are delivered by the owning scheduler/host, not by this class.
/// No actor scheduler integration, guest ABI, or physical timer ownership.
public sealed class PolicyCombinationWaitV1 : IDisposable
{
    private sealed class Round
    {
        internal SelectContinuationFence.Ticket Ticket;
        internal readonly List<Channel.Subscription> Subs;
        internal int Dirty = 1;
        internal DeadlineToken? Deadline;
        internal Round(SelectContinuationFence.Ticket ticket, int capacity)
        { Ticket = ticket; Subs = new(capacity); }
    }

    public sealed class DeadlineToken
    {
        public long Tick { get; }
        internal DeadlineToken(long tick) { Tick = tick; }
    }

    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly Channel[] _channels;
    private readonly Probe _probe;
    private readonly SelectContinuationFence _fence;
    private readonly ulong _generation;
    private Round? _round;
    private bool _closed, _busy;
    private long _last = -1;

    public PolicyCombinationWaitV1(Channel[] channels, int quorum, ReadyPolicyStateV1.Config config,
        int capacity, SelectContinuationFence fence)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(fence);
        _channels = (Channel[])channels.Clone();
        _probe = new Probe(_channels, quorum, config, capacity);
        _fence = fence;
        _generation = fence.Generation;
        if (fence.Closed) throw new InvalidOperationException("closed fence");
    }
    private bool Live => !_closed && !_fence.Closed && _fence.Generation == _generation;
    private void Enter()
    {
        if (Environment.CurrentManagedThreadId != _owner || _busy)
            throw new InvalidOperationException("combination owner reentry or wrong thread");
        _busy = true;
    }
    private void Retire(Round r)
    {
        Volatile.Write(ref _round, null);
        Volatile.Write(ref r.Deadline, null);
        r.Ticket.Close();
        foreach (var sub in r.Subs) sub.Close();
        r.Subs.Clear();
    }
    public bool Waiting => Volatile.Read(ref _round) is not null;
    public bool Dirty
    {
        get
        {
            var r = Volatile.Read(ref _round);
            return r is not null && !_fence.Closed && _fence.Generation == _generation &&
                Volatile.Read(ref r.Dirty) != 0;
        }
    }
    public DeadlineToken? Deadline
    {
        get
        {
            var r = Volatile.Read(ref _round);
            return r is null ? null : Volatile.Read(ref r.Deadline);
        }
    }

    public void Begin()
    {
        Enter();
        Round? r = null;
        SelectContinuationFence.Ticket? ticket = null;
        try
        {
            if (!Live || _round is not null) throw new InvalidOperationException("owner unavailable");
            ticket = _fence.Register(_generation);
            r = new Round(ticket, _channels.Length);
            Volatile.Write(ref _round, r);
            foreach (var c in _channels)
                r.Subs.Add(c.SubscribeReadable(_ => { Interlocked.Exchange(ref r.Dirty, 1); }));
        }
        catch
        {
            if (r is not null) Retire(r);
            else ticket?.Close();
            throw;
        }
        finally { _busy = false; }
    }

    // Safe on a producer thread. A stale token can at most touch its old round.
    // now is the trusted scheduler's observed monotonic clock.
    public bool NotifyDeadline(DeadlineToken token, long now)
    {
        ArgumentNullException.ThrowIfNull(token);
        var r = Volatile.Read(ref _round);
        if (r is null || now < token.Tick ||
            !ReferenceEquals(Volatile.Read(ref r.Deadline), token)) return false;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref r.Deadline, null, token), token))
            return false;
        if (_fence.Closed || _fence.Generation != _generation) return false;
        Interlocked.Exchange(ref r.Dirty, 1);
        return ReferenceEquals(Volatile.Read(ref _round), r);
    }

    public Probe.Outcome Pump(long now)
    {
        Enter();
        var r = _round;
        SelectContinuationFence.Execution? lease = null;
        try
        {
            if (r is null) throw new InvalidOperationException("no active combination");
            if (now < 0 || now < _last) throw new ArgumentOutOfRangeException(nameof(now));
            _last = now;
            if (!Live || (lease = _fence.TryClaim(r.Ticket)) is null)
            {
                Retire(r);
                return new(Probe.Kind.Cancelled, Array.Empty<Probe.Item>(), -1);
            }
            Volatile.Write(ref r.Deadline, null);
            // Clear dirty BEFORE inspecting queues, so a concurrent producer's
            // subsequent signal survives the probe and ticket re-registration.
            Interlocked.Exchange(ref r.Dirty, 0);
            var outcome = _probe.TryReadClaimed(now, _fence, lease);
            if (outcome.Status != Probe.Kind.Miss)
            {
                Retire(r);
                return outcome;
            }
            lease.Dispose();
            lease = null;
            if (!Live)
            {
                Retire(r);
                return new(Probe.Kind.Cancelled, Array.Empty<Probe.Item>(), -1);
            }
            try { r.Ticket = _fence.Register(_generation); }
            catch (InvalidOperationException) when (!Live)
            {
                Retire(r);
                return new(Probe.Kind.Cancelled, Array.Empty<Probe.Item>(), -1);
            }
            if (outcome.NextTick >= 0)
                Volatile.Write(ref r.Deadline, new DeadlineToken(outcome.NextTick));
            return outcome;
        }
        catch
        {
            if (r is not null && ReferenceEquals(_round,r)) Retire(r);
            throw;
        }
        finally { lease?.Dispose(); _busy = false; }
    }
    public bool Cancel()
    {
        Enter();
        try { if (_round is null) return false; Retire(_round); return true; }
        finally { _busy = false; }
    }
    public void Dispose()
    {
        Enter();
        try { _closed = true; if (_round is not null) Retire(_round); }
        finally { _busy = false; }
    }
}
