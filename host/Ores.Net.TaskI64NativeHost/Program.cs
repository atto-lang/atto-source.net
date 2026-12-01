using Ores.Net.Runtime;
using System.Collections.Concurrent;
using System.Globalization;

try
{
#if UDP_TASK_I64
    if (args.Length != 2 || args[0] != "--peer-port" ||
        !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int peerPort) ||
        peerPort is < 1 or > 65535)
        throw new ArgumentException("Expected --peer-port with one authorized IPv4 loopback port");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var udp = RootTaskI64.RunUdp(Oreslang.Generated.OresProgram.RunUdpTaskI64Step, peerPort, deadline.Token);
    RootTaskI64.UdpReceipt receipt;
    try
    {
        await Console.Out.WriteLineAsync($"UDP_BOUND={await udp.BoundPort}");
        await Console.Out.WriteLineAsync($"UDP_CHILD_RETIRED={await udp.ChildDone}");
    }
    finally
    {
        receipt = await udp.Completion;
    }
    await Console.Out.WriteLineAsync(receipt.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync(
        $"UDP_I64_RECEIPT read_parks={receipt.ReadParks} io_wakes={receipt.IoWakes} timer_parks={receipt.TimerParks} both_frames_retired={receipt.BothFramesRetired} socket_closed={receipt.SocketClosed}");
#elif ASYNC_ITERATOR_I64
    var iterator = await RootTaskI64.RunIteratorAsync(Oreslang.Generated.OresProgram.RunAsyncIteratorI64Step);
    await Console.Out.WriteLineAsync(iterator.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync(
        $"ITERATOR_I64_RECEIPT; demand_parks={iterator.DemandParks}; yield_parks={iterator.YieldParks}; timer_parks={iterator.TimerParks}; consumer_cooperations={iterator.ConsumerCooperations}; both_frames_retired={iterator.BothFramesRetired}");
#elif CHANNEL_TASK_I64
    bool proveParallel = args.Length == 1 && args[0] == "--prove-parallel";
    var channel = proveParallel
        ? await VerifyParallelChannels(Oreslang.Generated.OresProgram.RunChannelTaskI64Step)
        : await RootTaskI64.RunChannelAsync(Oreslang.Generated.OresProgram.RunChannelTaskI64Step);
    if (!channel.BothFramesRetired)
        throw new InvalidOperationException("Channel producer and consumer did not retire");
    await Console.Out.WriteLineAsync(channel.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync(
        $"CHANNEL_I64_RECEIPT; read_parks={channel.ReadParks}; write_parks={channel.WriteParks}; join_parks={channel.JoinParks}; timer_parks={channel.TimerParks}; both_frames_retired={channel.BothFramesRetired}");
    if (channel.RendezvousTransfers != 0)
        await Console.Error.WriteLineAsync($"CHANNEL_I64_RENDEZVOUS_TRANSFERS={channel.RendezvousTransfers}");
    if (channel.PendingReadSubmissions != 0 || channel.PendingWriteSubmissions != 0)
        await Console.Error.WriteLineAsync(
            $"CHANNEL_I64_PENDING_SUBMISSIONS; reads={channel.PendingReadSubmissions}; writes={channel.PendingWriteSubmissions}");
    if (channel.SelectWinners != 0)
        await Console.Error.WriteLineAsync(
            $"CHANNEL_I64_SELECT; winners={channel.SelectWinners}; revoked_losers={channel.SelectLosers}");
    if (proveParallel)
        await Console.Error.WriteLineAsync("CHANNEL_I64_PARALLEL_ROOTS=2");
#else
#if TIMED_TASK_I64
    var receipt = await RootTaskI64.RunTimedScheduledAsync(Oreslang.Generated.OresProgram.RunTimedTaskI64Step);
    if (receipt.TimerHandoffs <= 0)
        throw new InvalidOperationException("Timed producer did not enter a timer wait");
#elif SCHEDULED_TASK_I64
    var receipt = await RootTaskI64.RunScheduledAsync(Oreslang.Generated.OresProgram.RunTaskI64Step);
    if (receipt.CooperativeHandoffs <= 0)
        throw new InvalidOperationException("Scheduled producer did not return its carrier");
#else
    var receipt = await RootTaskI64.RunAsync(Oreslang.Generated.OresProgram.RunTaskI64Producer);
#endif
    if (receipt.ProducerExecutions != 1 || !receipt.ObserverDistinct || !receipt.ProducerBodyRetired)
        throw new InvalidOperationException("Task-i64 root lifecycle receipt failed");
    await Console.Out.WriteLineAsync(receipt.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync($"TASK_I64_RECEIPT; producers={receipt.ProducerExecutions}; observer_distinct={receipt.ObserverDistinct}; producer_body_retired={receipt.ProducerBodyRetired}");
#if SCHEDULED_TASK_I64 || TIMED_TASK_I64
    await Console.Error.WriteLineAsync($"TASK_I64_COOPERATE_HANDOFFS={receipt.CooperativeHandoffs}");
#endif
#if TIMED_TASK_I64
    await Console.Error.WriteLineAsync($"TASK_I64_TIMER_HANDOFFS={receipt.TimerHandoffs}");
#endif
#endif
    return 0;
}
catch (OverflowException)
{
    await Console.Error.WriteLineAsync("Task-i64 producer FAILED: OverflowException");
    return 70;
}
#if ASYNC_ITERATOR_I64
catch (InvalidOperationException error)
{
    await Console.Error.WriteLineAsync($"Async iterator FAILED: {error.Message}");
    return 70;
}
#endif
#if UDP_TASK_I64
catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or
    IOException or InvalidDataException or OperationCanceledException or System.Net.Sockets.SocketException)
{
    string code = error is OperationCanceledException ? nameof(OperationCanceledException) : error.GetType().Name;
    await Console.Error.WriteLineAsync($"UDP Task-i64 FAILED {code}");
    return 70;
}
#endif

#if CHANNEL_TASK_I64
static async Task<RootTaskI64.ChannelReceipt> VerifyParallelChannels(RootTaskI64.ChannelProgram guest)
{
    if (RootTaskI64.CarrierCount != 2)
        throw new InvalidOperationException("Parallel channel proof requires exactly two root carriers");

    var timeout = TimeSpan.FromSeconds(5);
    using var releaseFirst = new BlockingCollection<byte>(1);
    int firstReleased = 0;
    var firstCarrier = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = RootTaskI64.RunChannelAsync((int pc, long[] slots, out ulong operand) =>
    {
        if (pc == RootTaskI64.ChannelSenderPcBase && Volatile.Read(ref firstReleased) == 0)
            throw new InvalidOperationException("First scope ran two CIL frames with one active pair claim");
        int step = guest(pc, slots, out operand);
        if (pc == 0)
        {
            if (Thread.CurrentThread.IsThreadPoolThread)
                throw new InvalidOperationException("First CIL frame ran on the CLR thread pool");
            firstCarrier.SetResult(Environment.CurrentManagedThreadId);
            if (!releaseFirst.TryTake(out _, timeout))
                throw new TimeoutException("First CIL turn was never released");
        }
        return step;
    });
    RootTaskI64.ChannelReceipt second;
    try
    {
        int pinnedCarrier = await firstCarrier.Task.WaitAsync(timeout);
        second = await RootTaskI64.RunChannelAsync((int pc, long[] slots, out ulong operand) =>
        {
            if (pc >= 0 && (Environment.CurrentManagedThreadId == pinnedCarrier ||
                Thread.CurrentThread.IsThreadPoolThread))
                throw new InvalidOperationException("Second CIL scope did not use the other dedicated carrier");
            return guest(pc, slots, out operand);
        }).WaitAsync(timeout);
    }
    finally
    {
        Volatile.Write(ref firstReleased, 1);
        releaseFirst.TryAdd(0);
        await first.WaitAsync(timeout);
    }
    var result = await first;
    if (result != second || !second.BothFramesRetired)
        throw new InvalidOperationException("Concurrent CIL scopes did not retire with identical receipts");
    return result;
}
#endif
