using Ores.Net.Runtime;

internal static class VmMailRecordBudgetTests
{
    private static void Require(bool condition, string label)
    {
        if (!condition) throw new Exception("mail record budget: " + label);
    }

    private static void Denied(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("expected mail record denial");
    }

    public static void Run()
    {
        var host = new OresVmHost(2, 1024, 1024 * 1024, 3);
        var a = host.CreateIsolate("a", 2, 4, OresVmHost.IsolationMode.TrustedInProcess, 1024, 2);
        var b = host.CreateIsolate("b", 2, 4, OresVmHost.IsolationMode.TrustedInProcess, 1024, 2);
        host.Start(a); host.Start(b);
        var x = host.RegisterActor(a, 1);
        var y = host.RegisterActor(a, 2);
        var z = host.RegisterActor(b, 1);
        var scheduler = host.CreateTrustedScheduler();
        host.ConfigureNamedActorState(a, y, "Counter", "Counter|1:I",
            new[] { new OresVmHost.ActorStateField(OresVmHost.ActorStateScalarKind.Int64) });

        host.SendActor(a, x, x.CurrentRef, Array.Empty<byte>());
        scheduler.Enqueue(a, y);
        Require(host.QueuedMailRecords(a) == (2, 2), "user and dispatch counted");
        Require(host.QueuedMail(a) == (0L, 0L), "empty records consume no byte credit");
        Denied(() => host.SendActor(a, x, x.CurrentRef, new byte[] { 1 }));
        Require(host.QueuedMail(a) == (0L, 0L), "failed admission does not charge bytes");
        host.SendActor(b, z, z.CurrentRef, new byte[] { 9 });
        Denied(() => scheduler.Enqueue(b, z));
        Require(host.QueuedMailRecords(b) == (1, 3), "aggregate ceiling across tenants");
        Require(!host.TryReceiveActor(a, y, out _), "user receive cannot consume dispatch");
        Require(host.QueuedMailRecords(a) == (2, 3), "failed receive leaves charge");
        Require(scheduler.DispatchNext(a, y, "Counter|1:I", scope => scope.AddInt64(0, 1)) == 1,
            "dispatch consumes one record");
        Require(host.QueuedMailRecords(a) == (1, 2), "dispatch refund");
        Require(host.TryReceiveActor(a, x, out var empty) && empty is { Length: 0 },
            "zero-byte user record consumed");
        Require(host.QueuedMailRecords(a) == (0, 1), "user refund");
        host.SendActor(a, x, x.CurrentRef, new byte[] { 1 });
        scheduler.Enqueue(a, x);
        host.BeginShutdown(a);
        Denied(() => scheduler.Enqueue(a, y));
        host.RetireActor(a, x);
        Require(host.QueuedMailRecords(a) == (0, 1), "retire discards both record kinds");
        Require(host.QueuedMail(a) == (0L, 1L), "retire refunds bytes");
        host.RetireActor(a, y);
        host.CompleteShutdown(a); host.Destroy(a);
        Require(host.QueuedMailRecords(b) == (1, 1), "peer charges retained");
        host.BeginShutdown(b); host.RetireActor(b, z);
        Require(host.QueuedMailRecords(b) == (0, 0), "final refund");
        host.CompleteShutdown(b); host.Destroy(b);
        Console.WriteLine("PASS VmMailRecordBudgetTests");
    }
}
