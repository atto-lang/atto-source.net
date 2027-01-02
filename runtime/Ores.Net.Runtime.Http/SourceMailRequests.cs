namespace Ores.Net.Runtime.Http;

// A general actor that takes requests. Its receive may wait before it answers.
// Every caller gets exactly one outcome: the answer if the receive ends well, and
// an error if it fails, is cancelled, answers nothing or never begins.
public sealed partial class SourceMailActorRef
{
    // By the sequence of their message.
    private readonly Dictionary<long, SourcePendingRequest> _callers = [];
    // It implements a protocol, so only whoever started it talks to it. That one
    // gets a failure as the result of its step. There is no handle for another
    // step then, so the actor ends, and the end of the program does not report it.
    private bool _converses, _clientKnows;

    public Task<SourceOperation<TReply, SourceRequestError>> Request<TRequest, TReply>(TRequest request,
        CancellationToken cancellation, long? timeoutMs = null, SourceActorMessage? answer = null) where TRequest : notnull
    {
        if (SourcePendingRequest<TReply>.Refusal(request, cancellation, timeoutMs) is { } refused) return refused;
        var caller = new SourcePendingRequest<TReply>(cancellation) { Codec = answer?.Codec };
        // Nobody can take the message before its caller is known.
        lock (_gate)
        {
            var sent = Admit(request);
            if (sent.Error is { } error) return SourcePendingRequest<TReply>.Failed(1, error.Message);
            _callers.Add(sent.Value.Sequence, caller);
            if (timeoutMs is long delay) caller.Arm(delay);
        }
        return caller.Task;
    }

    // The receive ended well, and its turn commits what it did.
    private void Answer(ActorContext context, Frame frame)
    {
        if (frame.Mail is not { } mail || TakeCaller(mail.Sequence) is not { } caller) return;
        if (mail.Answer is not { } answer) caller.Fail(new SourceRequestError(3, "actor " + _name + " ended its receive without an answer"));
        else context.StageHostReply(() => caller.Complete(answer),
            () => caller.Fail(new SourceRequestError(3, "actor " + _name + " failed before its answer was given")));
    }

    private void FailCaller(Frame frame) { if (frame.Mail is { } mail) FailCaller(mail.Sequence, 3, "failed before it answered"); }

    private void FailCaller(long sequence, long code, string why) =>
        TakeCaller(sequence)?.Fail(new SourceRequestError(code, "actor " + _name + " " + why));

    private SourcePendingRequest? TakeCaller(long sequence)
    {
        lock (_gate) return _callers.Remove(sequence, out SourcePendingRequest? caller) ? caller : null;
    }

    private void FailCallers()
    {
        SourcePendingRequest[] callers;
        lock (_gate)
        {
            callers = [.. _callers.Values];
            _callers.Clear();
        }
        foreach (SourcePendingRequest caller in callers) caller.Fail(new SourceRequestError(5, "actor " + _name + " ended before it answered"));
    }
}

/// <summary>The actors of the conversations that one receive, hook or task began.
/// Nobody else can reach them, so they are stopped when it ends, however it ends.</summary>
internal sealed class SourceConversations
{
    private readonly List<(Action Stop, Task Done)> _begun = [];

    internal void Add(Action stop, Task done)
    {
        lock (_begun)
        {
            _begun.RemoveAll(static conversation => conversation.Done.IsCompleted);
            _begun.Add((stop, done));
        }
    }

    internal void Stop()
    {
        (Action Stop, Task Done)[] left;
        lock (_begun)
        {
            left = [.. _begun];
            _begun.Clear();
        }
        foreach (var (stop, _) in left) stop();
    }
}
