using Ores.Net.Runtime;
using System.Globalization;

try
{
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
    return 0;
}
catch (OverflowException)
{
    await Console.Error.WriteLineAsync("Task-i64 producer FAILED: OverflowException");
    return 70;
}
