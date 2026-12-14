using System;
using System.Text;
using Ores.Net.Runtime;
using static Ores.Net.Runtime.BufferedStdioAdmission;
static void Check(bool b) { if (!b) throw new Exception("stdio admission assertion"); }
Owner a = new(1,1), b = new(1,2);
var q = new BufferedStdioAdmission(4,4,4,8);
Check(q.Admit(a,"123",out _) == Result.Accepted);
Check(q.TakeSink(out var s,out var first) && Encoding.UTF8.GetString(first!)=="123");
Check(q.Admit(a,"XX",out var head)==Result.Pending);
Check(q.Admit(b,"Y",out var tail)==Result.Pending);
Check(!q.Cancel(b,head) && q.Cancel(a,head));
Check(q.TakeReady(a,tail)==Result.Stale && q.TakeReady(b,tail)==Result.Accepted);
Check(q.TakeReady(b,tail)==Result.Stale && !q.Cancel(b,tail));
Check(q.AcceptedBytes==4 && q.FinishSink(s,true)==Result.Accepted);
Check(q.TakeSink(out s,out var last) && Encoding.UTF8.GetString(last!)=="Y");
Check(q.FinishSink(s,true)==Result.Accepted && q.Drained);
Console.WriteLine("PASS: FIFO, byte cap, cancellation and generation");
var x = new BufferedStdioAdmission(1,4,1,4);
var y = new BufferedStdioAdmission(1,4,1,4);
Check(x.Admit(a,"éé",out _)==Result.Accepted && y.Admit(a,"éé",out _)==Result.Accepted);
Check(x.Admit(a,"a",out var tx)==Result.Pending); Check(y.Admit(a,"b",out var ty)==Result.Pending);
Check(tx!=ty && !y.Cancel(a,tx) && y.TakeReady(a,tx)==Result.Stale);
Check(x.TakeSink(out var sx,out _)); Check(y.TakeSink(out var sy,out _));
Check(y.FinishSink(sx,true)==Result.Stale && y.FinishSink(sy,true)==Result.Accepted);
Check(y.Admit(b,"z",out _)==Result.Quota);
y.Retire(a); Check(y.TakeReady(a,ty)==Result.Stale);
Check(y.Admit(b,"z",out var next)==Result.Pending);
y.Retire(a); Check(y.TakeReady(b,next)==Result.Pending);
Check(y.TakeSink(out sy,out _) && y.FinishSink(sy,true)==Result.Accepted);
Check(y.TakeReady(b,next)==Result.Accepted);
x.Abort(); Check(x.TakeReady(a,tx)==Result.Failed && x.AcceptedBytes==4 && !x.Drained);
Check(x.FinishSink(sx,true)==Result.Failed && x.Drained && x.AcceptedBytes==0);
Console.WriteLine("PASS: cross-descriptor replay, bounded ready receipts, retirement and abort");
var z = new BufferedStdioAdmission(1,4,2,2);
Check(z.Admit(a,"😀x",out _)==Result.Oversize);
Check(z.Admit(a,new string((char)0xd800,1),out _)==Result.Invalid);
Check(z.Admit(a,"",out _)==Result.Accepted && z.AcceptedRecords==1);
Check(z.Admit(a,"yy",out var pending)==Result.Pending && z.Admit(b,"z",out _)==Result.Quota);
z.Seal(); Check(z.TakeReady(a,pending)==Result.Closed && z.Admit(b,"z",out _)==Result.Closed);
Check(z.TakeSink(out var sz,out var zero) && zero!.Length==0 && z.FinishSink(sz,true)==Result.Accepted);
Console.WriteLine("PASS: strict UTF-8, empty records, seal and quotas");

// Shared valid Unicode vectors, but owned admission is deliberately distinct
// from the noncommitting immediate paths of JS and Rust.
(string Text, int Bytes)[] vectors = [("",0),("a",1),("é",2),("€",3),("😀",4),("a😀",5),("abcdefgh",8)];
int histories = 0, probes = 0, accepted = 0, pendingCount = 0, quota = 0, oversized = 0;
for (int cap = 1; cap <= 8; cap++)
for (int slots = 1; slots <= 3; slots++)
foreach (var v1 in vectors)
foreach (var v2 in vectors)
foreach (var v3 in vectors)
{
    var host = new BufferedStdioAdmission(slots, cap, 2, cap);
    var queued = new System.Collections.Generic.List<(string Text, int Bytes)>();
    var wait = new System.Collections.Generic.List<((string Text, int Bytes) Value, Ticket Ticket)>();
    int used = 0, waitingBytes = 0;
    foreach (var v in new[]{v1,v2,v3})
    {
        Check(Encoding.UTF8.GetByteCount(v.Text) == v.Bytes);
        Result expected;
        if (v.Bytes > cap) expected = Result.Oversize;
        else if (wait.Count == 0 && queued.Count < slots && (long)used + v.Bytes <= cap)
            expected = Result.Accepted;
        else if (wait.Count >= 2 || (long)waitingBytes + v.Bytes > cap)
            expected = Result.Quota;
        else expected = Result.Pending;
        var result = host.Admit(a,v.Text,out var ticket);
        Check(result == expected);
        if (result == Result.Accepted) { queued.Add(v); used += v.Bytes; accepted++; Check(ticket == default); }
        else if (result == Result.Pending) { wait.Add((v,ticket)); waitingBytes += v.Bytes; pendingCount++; Check(host.TakeReady(a,ticket)==Result.Pending); }
        else { Check(ticket == default); if (result == Result.Quota) quota++; else oversized++; }
        Check(host.AcceptedBytes == used && host.AcceptedRecords == queued.Count);
        Check(host.PendingBytes == waitingBytes && host.PendingRecords == wait.Count && host.RetainedReceipts == 0);
        probes++;
    }
    // Seal rejects pending but retains already accepted records and charges.
    host.Seal();
    Check(host.PendingBytes == 0 && host.PendingRecords == 0 && host.RetainedReceipts == wait.Count);
    foreach (var w in wait) { Check(host.TakeReady(b,w.Ticket)==Result.Stale); Check(host.TakeReady(a,w.Ticket)==Result.Closed); Check(host.TakeReady(a,w.Ticket)==Result.Stale); }
    foreach (var v in queued)
    {
        Check(host.TakeSink(out var st,out var data));
        Check(data!.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(v.Text)));
        Check(host.AcceptedBytes == used);
        Check(!host.TakeSink(out _,out _));
        Check(host.FinishSink(st,true)==Result.Accepted);
        Check(host.FinishSink(st,true)==Result.Stale);
        used -= v.Bytes;
        Check(host.AcceptedBytes == used);
    }
    Check(host.Drained && host.AcceptedBytes==0 && host.PendingBytes==0 && host.RetainedReceipts==0);
    Check(host.Admit(a,"x",out _)==Result.Closed);
    histories++;
}
Check(histories==8232 && probes==24696 && accepted+pendingCount+quota+oversized==probes);
Console.WriteLine($"NET_STDIO_OWNED_CAPACITY_PASS histories={histories} probes={probes} accepted={accepted} pending={pendingCount} quota={quota} oversized={oversized}");

// Empty open and failed-but-retired queues are not successful shutdown drains.
foreach (string payload in new[]{"","é","abc"})
foreach (bool abort in new[]{false,true})
{
    var drain = new BufferedStdioAdmission(1,4,1,4);
    Check(drain.Drained && drain.ShutdownDrainStatus is null);
    Check(drain.Admit(a,payload,out _)==Result.Accepted);
    Check(drain.TakeSink(out var held,out _));
    drain.Seal(); Check(drain.ShutdownDrainStatus is null && !drain.Drained);
    if(abort){drain.Abort(); Check(drain.ShutdownDrainStatus==Result.Failed);}
    Check(!drain.Drained);
    Check(drain.FinishSink(held,true)==(abort?Result.Failed:Result.Accepted));
    Check(drain.Drained && drain.ShutdownDrainStatus==(abort?Result.Failed:Result.Accepted));
    Check(drain.FinishSink(held,true)==Result.Stale);
}
var emptyDrain = new BufferedStdioAdmission(1,4,1,4);
emptyDrain.Seal(); Check(emptyDrain.ShutdownDrainStatus==Result.Accepted);
Console.WriteLine("NET_STDIO_SHUTDOWN_OBSERVATION_PASS");

var blockedOut = new BufferedStdioAdmission(1,8,2,8);
var independentErr = new BufferedStdioAdmission(1,8,2,8);
Check(blockedOut.Admit(a,"full",out _)==Result.Accepted);
Check(blockedOut.TakeSink(out var blockedTicket,out var blockedBytes) && Encoding.UTF8.GetString(blockedBytes!)=="full");
Check(blockedOut.Admit(b,"tail",out var keep)==Result.Pending);
Check(independentErr.Admit(a,"diag\n",out _)==Result.Accepted);
Check(independentErr.TakeSink(out var diagTicket,out var diagBytes) && Encoding.UTF8.GetString(diagBytes!)=="diag\n");
Check(independentErr.FinishSink(blockedTicket,true)==Result.Stale);
Check(independentErr.FinishSink(diagTicket,true)==Result.Accepted);
Check(independentErr.Drained && !blockedOut.Drained && blockedOut.TakeReady(b,keep)==Result.Pending);
blockedOut.Abort();
Check(blockedOut.TakeReady(b,keep)==Result.Failed && blockedOut.AcceptedBytes==4 && !blockedOut.Drained);
Check(independentErr.Admit(a,"after\n",out _)==Result.Accepted);
independentErr.Seal();
Check(independentErr.TakeSink(out var afterTicket,out var afterBytes) && Encoding.UTF8.GetString(afterBytes!)=="after\n");
Check(independentErr.FinishSink(afterTicket,true)==Result.Accepted && independentErr.ShutdownDrainStatus==Result.Accepted);
Check(blockedOut.FinishSink(blockedTicket,true)==Result.Failed);
Check(blockedOut.Drained && blockedOut.AcceptedBytes==0 && blockedOut.ShutdownDrainStatus==Result.Failed);
Console.WriteLine("NET_STDIO_INDEPENDENT_DESCRIPTOR_PASS");
