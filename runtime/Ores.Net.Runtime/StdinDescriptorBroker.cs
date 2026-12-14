using System;

namespace Ores.Net.Runtime;

// Serialized trusted descriptor owner; transport returns each chunk ticket once.
// Keep this broker until revoke and quiescent. Null bytes mean EOF, empty chunks
// are errors. OS dispatch, scheduler and guest authority are external.
public sealed class StdinDescriptorBroker
{
    public enum Action { Idle, ReadChunk, Published }
    public enum Completion { Accepted, Stale }
    public sealed class Chunk { internal Chunk() {} }
    public readonly record struct DriveResult(Action Action, Chunk? Ticket = null);
    private readonly StdinLeaseHost host;
    private StdinByteFramer? frame;
    private readonly byte[] tail;
    private int pos, end;
    private StdinLeaseHost.Physical? physical;
    private Chunk? chunk;
    private bool eof, revoked;

    public StdinDescriptorBroker(int recordLimit, int chunkLimit)
    {
        if (chunkLimit is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(chunkLimit));
        host = new StdinLeaseHost(recordLimit); frame = new StdinByteFramer(recordLimit);
        tail = new byte[chunkLimit];
    }
    public StdinLeaseHost.Claim Acquire(StdinLeaseHost.Kind kind) => host.Acquire(kind);
    public StdinLeaseHost.ReadResult Request(StdinLeaseHost.Lease? token) => host.Request(token);
    public StdinLeaseHost.ReadResult Poll(StdinLeaseHost.Lease? token) => host.Poll(token);
    public bool Cancel(StdinLeaseHost.Lease? token) => host.Cancel(token);
    public int RetainedBytes => end - pos;
    public bool Quiescent => host.Quiescent && chunk is null;
    private void ClearTail() { Array.Clear(tail, 0, end); pos = end = 0; }
    private void FinishRecord(byte[]? record, bool failed)
    {
        if (host.Complete(physical, record, failed) != StdinLeaseHost.Status.Ok)
            throw new InvalidOperationException("broker physical ownership");
        physical = null;
    }
    private DriveResult Publish(StdinByteFramer.Status status)
    {
        switch (status)
        {
            case StdinByteFramer.Status.Record:
                var f = frame ?? throw new InvalidOperationException("broker frame");
                FinishRecord(f.Record() ?? throw new InvalidOperationException("ready record"), false);
                f.Acknowledge();
                if (!host.State.Staged) { ClearTail(); frame = null; }
                break;
            case StdinByteFramer.Status.Eof: FinishRecord(null, false); break;
            default: ClearTail(); FinishRecord(null, true); frame = null; break;
        }
        return new(Action.Published);
    }
    public DriveResult Drive()
    {
        if (revoked || chunk is not null || !host.State.Pending) return new(Action.Idle);
        if (physical is null)
        {
            var start = host.Start();
            if (start.Status != StdinLeaseHost.Status.Ok) return new(Action.Idle);
            physical = start.Ticket;
        }
        var f = frame ?? throw new InvalidOperationException("broker frame");
        if (pos < end)
        {
            var step = f.Feed(tail.AsSpan(pos, end - pos));
            Array.Clear(tail, pos, step.Consumed); pos += step.Consumed;
            if (pos == end) ClearTail();
            if (step.Status != StdinByteFramer.Status.NeedInput) return Publish(step.Status);
        }
        if (eof) return Publish(f.Finish());
        chunk = new Chunk(); return new(Action.ReadChunk, chunk);
    }
    public Completion CompleteChunk(Chunk? ticket, byte[]? bytes, bool failed = false)
    {
        if (chunk is null || !ReferenceEquals(chunk, ticket)) return Completion.Stale;
        chunk = null;
        if (revoked) { FinishRecord(null, true); return Completion.Accepted; }
        if (failed || (bytes is not null && (bytes.Length == 0 || bytes.Length > tail.Length)))
        {
            Publish(StdinByteFramer.Status.Quota); return Completion.Accepted;
        }
        if (bytes is null) eof = true;
        else { bytes.AsSpan().CopyTo(tail); pos = 0; end = bytes.Length; }
        return Completion.Accepted;
    }
    public void Revoke()
    {
        revoked = true; host.Revoke(); ClearTail(); frame = null;
        if (physical is not null && chunk is null) FinishRecord(null, true);
    }
}
