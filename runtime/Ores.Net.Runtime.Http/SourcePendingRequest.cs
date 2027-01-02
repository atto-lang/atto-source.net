namespace Ores.Net.Runtime.Http;

/// <summary>A request whose caller still waits. It gets one outcome: whatever
/// comes after the first one is ignored.</summary>
internal abstract class SourcePendingRequest(Type replyType, CancellationToken cancellation)
{
    internal Type ReplyType { get; } = replyType;
    internal CancellationToken Cancellation { get; } = cancellation;
    /// <summary>Hears of the outcome first, and passes it on with <see cref="Finish"/>.</summary>
    internal Action<object?, SourceRequestError?>? Settling { private get; init; }
    private Timer? _timer;
    private long _start, _budget;

    internal void Arm(long milliseconds)
    {
        _start = System.Diagnostics.Stopwatch.GetTimestamp();
        _budget = milliseconds;
        _timer = new Timer(static state => ((SourcePendingRequest)state!).Expire(), this, Timeout.Infinite, Timeout.Infinite);
        _timer.Change(milliseconds, Timeout.Infinite);
    }

    private void Expire()
    {
        // Timer resolution can round down. Recheck against a monotonic clock.
        double remaining = _budget - System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        if (remaining <= 0) Fail(new SourceRequestError(6, "Request timed out"));
        else
        {
            try { _timer?.Change((long)Math.Ceiling(remaining), Timeout.Infinite); }
            catch (ObjectDisposedException) { /* completion already won */ }
        }
    }

    protected bool CloseDeadline()
    {
        _timer?.Dispose();
        return _budget != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds >= _budget;
    }

    internal void Complete(object reply) => Settle(reply, null);
    internal void Fail(SourceRequestError error) => Settle(null, error);
    private void Settle(object? reply, SourceRequestError? error)
    {
        if (Settling is { } settling) settling(reply, error);
        else Finish(reply, error);
    }
    internal abstract void Finish(object? reply, SourceRequestError? error);
}

internal sealed class SourcePendingRequest<TReply>(CancellationToken cancellation) : SourcePendingRequest(typeof(TReply), cancellation)
{
    /// <summary>How the caller reads an answer that another version of the program gave, or null.</summary>
    internal SourceMessageCodec? Codec { private get; init; }
    private readonly TaskCompletionSource<SourceOperation<TReply, SourceRequestError>> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<SourceOperation<TReply, SourceRequestError>> Task => _completion.Task;
    internal override void Finish(object? reply, SourceRequestError? error)
    {
        if (CloseDeadline()) error = new SourceRequestError(6, "Request timed out");
        TReply answer = default!;
        if (error is null && !Read(reply!, out answer)) error = new SourceRequestError(2, "The answer is of another type");
        if (Cancellation.IsCancellationRequested) _completion.TrySetCanceled(Cancellation);
        else if (error is not null) _completion.TrySetResult(SourceOperation<TReply, SourceRequestError>.Failure(error));
        else _completion.TrySetResult(SourceOperation<TReply, SourceRequestError>.Success(answer));
    }

    private bool Read(object reply, out TReply answer)
    {
        if (reply is not TReply && Codec is { Definition.Length: > 0 } own && SourceQueuedMessage.CodecOf(reply) is { } sent && sent.Definition == own.Definition)
            reply = own.Decode(sent.Encode(reply));
        answer = reply is TReply known ? known : default!;
        return reply is TReply;
    }

    /// <summary>The outcome of a request that is not sent at all, or null if it may be sent.</summary>
    internal static Task<SourceOperation<TReply, SourceRequestError>>? Refusal(object? request, CancellationToken cancellation, long? timeoutMs)
    {
        if (timeoutMs is < 0 or > int.MaxValue) return Failed(1, "Invalid request timeout_ms");
        if (timeoutMs == 0) return Failed(6, "Request timed out");
        if (cancellation.IsCancellationRequested) return System.Threading.Tasks.Task.FromCanceled<SourceOperation<TReply, SourceRequestError>>(cancellation);
        return request is null ? Failed(1, "Request does not match the actor's nominal protocol") : null;
    }

    internal static Task<SourceOperation<TReply, SourceRequestError>> Failed(long code, string message) =>
        System.Threading.Tasks.Task.FromResult(SourceOperation<TReply, SourceRequestError>.Failure(new SourceRequestError(code, message)));
}
