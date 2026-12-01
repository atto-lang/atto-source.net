using Ores.Net.Runtime;
using System.Globalization;

try
{
#if ASYNC_ITERATOR_I64
    var iterator = await RootTaskI64.RunIteratorAsync(Oreslang.Generated.OresProgram.RunAsyncIteratorI64Step);
    await Console.Out.WriteLineAsync(iterator.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync(
        $"ITERATOR_I64_RECEIPT; demand_parks={iterator.DemandParks}; yield_parks={iterator.YieldParks}; timer_parks={iterator.TimerParks}; consumer_cooperations={iterator.ConsumerCooperations}; both_frames_retired={iterator.BothFramesRetired}");
#elif CHANNEL_TASK_I64
    var channel = await RootTaskI64.RunChannelAsync(Oreslang.Generated.OresProgram.RunChannelTaskI64Step);
    if (!channel.BothFramesRetired)
        throw new InvalidOperationException("Channel producer and consumer did not retire");
    await Console.Out.WriteLineAsync(channel.Value.ToString(CultureInfo.InvariantCulture));
    await Console.Error.WriteLineAsync(
        $"CHANNEL_I64_RECEIPT; read_parks={channel.ReadParks}; write_parks={channel.WriteParks}; join_parks={channel.JoinParks}; timer_parks={channel.TimerParks}; both_frames_retired={channel.BothFramesRetired}");
    if (channel.RendezvousTransfers != 0)
        await Console.Error.WriteLineAsync($"CHANNEL_I64_RENDEZVOUS_TRANSFERS={channel.RendezvousTransfers}");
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
