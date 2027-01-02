namespace Ores.Net.Runtime.Http;

public sealed record SourceRequestError(long Code, string Message);
public sealed record SourceActorRequestContract(Type Request, Type Reply);

/// <summary>Physical actor-turn context used by compiled guarded state.
/// No reference to the underlying runtime credential is available to source.</summary>
public class SourceLocalActorContext
{
    internal ActorContext Actor { get; set; }
    private bool _guarded;
    protected bool GuardActive => _guarded;
    /// <summary>Committed state of the failed or upgraded incarnation this one replaces.</summary>
    internal object?[]? Stored { get; init; }
    public bool Restarted { get; internal init; }
    /// <summary>What the actor changes from now on is counted.</summary>
    internal bool OnTrial { get; init; }
    /// <summary>The state that was made for this start, also if the start fails.</summary>
    internal SourceActorState? Built { get; set; }
    internal SourceLocalActorContext(ActorContext actor) => Actor = actor;

    public TResult HandleState<TState, TResult>(TState state, bool writable, Func<TState, TResult> callback)
    {
        Actor.ValidateActiveTurn();
        if (_guarded) throw new InvalidOperationException("Nested local actor state guard");
        _guarded = true;
        // Bind arena-backed state to this physical turn for the guard only.
        var native = state as SourceActorState;
        try
        {
            native?.Enter(Actor, writable);
            try { return callback(state); }
            finally { native?.Exit(); }
        }
        finally { _guarded = false; }
    }

    public void HandleState<TState>(TState state, bool writable, Action<TState> callback) =>
        HandleState(state, writable, value => { callback(value); return true; });
}

public sealed class SourceLocalActorMail : SourceLocalActorContext
{
    private readonly SourceLocalActorRef.Invocation _invocation;
    internal bool ReplyStaged { get; private set; }
    internal SourceLocalActorMail(ActorContext actor, SourceLocalActorRef.Invocation invocation) : base(actor) => _invocation = invocation;

    public bool Is<T>() { Actor.ValidateActiveTurn(); return _invocation.RequestType == typeof(T); }
    public T Value<T>()
    {
        Actor.ValidateActiveTurn();
        return _invocation.RequestType == typeof(T) ? (T)_invocation.Payload :
            throw new InvalidOperationException("Local actor mail has a different nominal request type");
    }

    public SourceOperation<bool, SourceRequestError> RespondWith<T>(T reply)
    {
        Actor.ValidateActiveTurn();
        if (ReplyStaged || _invocation.Caller.ReplyType != typeof(T) || reply is null)
            return SourceOperation<bool, SourceRequestError>.Failure(new SourceRequestError(2, "Reply correlation or type is invalid"));
        Actor.StageHostReply(() => _invocation.Caller.Complete(reply),
            () => _invocation.Caller.Fail(new SourceRequestError(3, "Actor receive failed before reply commit")));
        ReplyStaged = true;
        return SourceOperation<bool, SourceRequestError>.Success(true);
    }

    public void ReturnUnary<T>(T reply)
    {
        if (RespondWith(reply).Error is { } error) throw new InvalidOperationException(error.Message);
    }
}

public sealed record SourceLocalActorBehavior(Action<SourceLocalActorMail> RunReceive, Action<SourceLocalActorContext>? TearDown = null);

/// <summary>One nominal local actor capability. The mailbox contains only
/// runtime-minted correlation tokens. Owned payloads and typed completions
/// are held by a bounded per-actor table, then released at physical turn exit.</summary>
public sealed class SourceLocalActorRef
{
    private const int MaximumRequests = 64;
    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly SourceActorRequestContract[] _contracts;
    private readonly Func<SourceLocalActorContext, SourceLocalActorBehavior> _factory;
    private readonly int _maximumRequests;
    private readonly Dictionary<Guid, Invocation> _requests = [];
    private readonly Guid _initial = Guid.NewGuid(), _stop = Guid.NewGuid();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ActorRef _actor;
    private SourceLocalActorBehavior? _behavior;
    private bool _stopping, _stopPosted, _tornDown;

    internal sealed class Invocation(object payload, Type requestType, SourcePendingRequest caller)
    {
        internal object Payload { get; } = payload;
        internal Type RequestType { get; } = requestType;
        internal SourcePendingRequest Caller { get; } = caller;
        internal bool Delivered;
    }

    // The one client of a protocol gets a failure as the result of its step, so the
    // end of the program does not report it again.
    private bool _conversation, _clientKnows;

    private SourceLocalActorRef(ActorRuntime runtime, SourceActorRequestContract[] contracts,
        Func<SourceLocalActorContext, SourceLocalActorBehavior> factory, int maximumRequests)
    { _runtime = runtime; _contracts = contracts; _factory = factory; _maximumRequests = maximumRequests; }

    internal static async Task<SourceLocalActorRef> SpawnAsync(ActorRuntime runtime, HostContinuationScheduler scheduler,
        ActorKind kind, SourceActorRequestContract[] contracts, Func<SourceLocalActorContext, SourceLocalActorBehavior> factory,
        ActorRuntime.ActorWorkersSupervisor? workers = null, int mailboxCapacity = 0, bool conversation = false, bool nested = false)
    {
        if (contracts.Length is < 1 or > 32 || contracts.Select(contract => contract.Request).Distinct().Count() != contracts.Length)
            throw new ArgumentException("Invalid nominal actor request contract");
        if (mailboxCapacity is < 0 or > MaximumRequests)
            throw new InvalidOperationException("E_SPAWN_POLICY: source request mailbox capacity exceeds its bounded profile");
        var actor = new SourceLocalActorRef(runtime, contracts, factory,
            mailboxCapacity == 0 ? MaximumRequests : Math.Min(MaximumRequests, mailboxCapacity + 1)) { _conversation = conversation };
        actor._actor = nested ? runtime.SpawnFromTurn(workers, kind, actor.Receive, mailboxMessages: mailboxCapacity)
            : workers is not null ? runtime.SpawnUnderWorkers(workers, kind, actor.Receive, mailboxCapacity)
            : mailboxCapacity != 0 ? runtime.SpawnWithMailboxLimit(kind, actor.Receive, mailboxCapacity)
            : runtime.Spawn(kind, actor.Receive);
        Task retirement = runtime.ObserveTermination(actor._actor);
        if (conversation) SourceHttpEnvironment.Converse(actor.Stop, actor.Done);
        try
        {
            _ = scheduler.Run(() => actor.ObserveRetirementAsync(retirement));
            runtime.PostHostMessage(actor._actor, actor._initial.ToByteArray());
            await actor._ready.Task;
            return actor;
        }
        catch
        {
            try { runtime.Stop(actor._actor); } catch (InvalidOperationException) { }
            try { await retirement; } catch (InvalidOperationException) when (retirement.IsFaulted) { }
            throw;
        }
    }

    public Task<SourceOperation<TReply, SourceRequestError>> Request<TRequest, TReply>(TRequest request,
        CancellationToken cancellation) => Request<TRequest, TReply>(request, cancellation, null);

    public Task<SourceOperation<TReply, SourceRequestError>> Request<TRequest, TReply>(TRequest request,
        CancellationToken cancellation, long? timeoutMs)
    {
        if (SourcePendingRequest<TReply>.Refusal(request, cancellation, timeoutMs) is { } refused) return refused;
        if (!_contracts.Any(contract => contract.Request == typeof(TRequest) && contract.Reply == typeof(TReply)))
            return FailedRequest<TReply>("Request does not match the actor's nominal protocol");
        lock (_gate)
        {
            if (_stopping || _requests.Count >= _maximumRequests) return FailedRequest<TReply>("Actor admission is closed or full");
            Guid token = Guid.NewGuid();
            var caller = new SourcePendingRequest<TReply>(cancellation) { Settling = (reply, error) => Settle(token, reply, error) };
            if (timeoutMs is long delay) caller.Arm(delay);
            _requests.Add(token, new Invocation(request!, typeof(TRequest), caller));
            try { _runtime.PostHostMessage(_actor, token.ToByteArray()); }
            catch (InvalidOperationException)
            {
                _requests.Remove(token);
                caller.Finish(null, new SourceRequestError(1, "Actor mailbox admission failed"));
            }
            return caller.Task;
        }
    }

    private static Task<SourceOperation<T, SourceRequestError>> FailedRequest<T>(string message) =>
        SourcePendingRequest<T>.Failed(1, message);

    private void Receive(ActorContext context, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length != 16) throw new InvalidOperationException("Invalid local actor mailbox token");
        Guid token = new(bytes.Span);
        if (token == _initial)
        {
            try
            {
                if (_behavior is not null) throw new InvalidOperationException("Duplicate actor initialization");
                _behavior = _factory(new SourceLocalActorContext(context));
                context.StageHostReply(() => _ready.TrySetResult(),
                    () => _ready.TrySetException(new InvalidOperationException("Actor initialization failed")));
            }
            catch (Exception failure) { _ready.TrySetException(failure); throw; }
            return;
        }
        if (token == _stop)
        {
            try { TearDown(context); }
            finally { _runtime.Stop(_actor); }
            return;
        }
        Invocation? invocation;
        lock (_gate)
        {
            if (!_requests.TryGetValue(token, out invocation) || invocation.Delivered) return;
            invocation.Delivered = true;
        }
        var mail = new SourceLocalActorMail(context, invocation);
        try
        {
            if (invocation.Caller.Cancellation.IsCancellationRequested)
            {
                context.StageHostReply(() => invocation.Caller.Fail(new SourceRequestError(4, "Request canceled")),
                    () => invocation.Caller.Fail(new SourceRequestError(4, "Request canceled")));
                return;
            }
            (_behavior ?? throw new InvalidOperationException("Actor not initialized")).RunReceive(mail);
            if (!mail.ReplyStaged) throw new InvalidOperationException("Unary request was not settled in its receive turn");
        }
        catch
        {
            TearDown(context);
            throw;
        }
    }

    private void TearDown(ActorContext context)
    {
        if (_tornDown) return;
        _tornDown = true;
        _behavior?.TearDown?.Invoke(new SourceLocalActorContext(context));
    }

    private void Settle(Guid token, object? reply, SourceRequestError? error)
    {
        Invocation? settled;
        lock (_gate)
        {
            if (!_requests.Remove(token, out settled)) return;
            _clientKnows |= error is not null;
            if (_stopping && _requests.Count == 0) PostStopLocked();
        }
        settled.Caller.Finish(reply, error);
    }

    // STOP is supervisory control. A narrowed DATA mailbox cannot strand the
    // teardown token: first fence new requests, then let admitted turns settle.
    private void PostStopLocked()
    {
        if (_stopPosted) return;
        _stopPosted = true;
        try { _runtime.PostHostMessage(_actor, _stop.ToByteArray()); }
        catch (InvalidOperationException) { try { _runtime.Stop(_actor); } catch (InvalidOperationException) { } }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            if (_requests.Count == 0) PostStopLocked();
        }
    }

    public Task GetDone() => SourceHttpEnvironment.UntilStopped(_done.Task);
    internal Task Done => _done.Task;

    private async Task ObserveRetirementAsync(Task retirement)
    {
        Exception? failure = null;
        try { await retirement; }
        catch (Exception error) { failure = error; }
        Invocation[] pending;
        lock (_gate)
        {
            _stopping = true;
            pending = _requests.Values.ToArray();
            _clientKnows |= pending.Length != 0;
            _requests.Clear();
        }
        foreach (Invocation request in pending)
            request.Caller.Finish(null, new SourceRequestError(5, "Actor retired before request completion"));
        _ready.TrySetException(failure ?? new InvalidOperationException("Actor retired before initialization"));
        if (failure is null || _conversation && _clientKnows) _done.TrySetResult();
        else _done.TrySetException(failure);
        _behavior = null;
    }
}
