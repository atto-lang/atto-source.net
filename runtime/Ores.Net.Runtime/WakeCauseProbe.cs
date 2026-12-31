using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace Ores.Net.Runtime;

// Isolated JIT diagnostic only. It counts actual admitted host queue items
// and actually delivered actor mail, and intentionally measures no timing.
public static class WakeCauseProbe
{
    private static readonly ConcurrentDictionary<string, long> Hosts = new();
    private static readonly ConcurrentDictionary<string, long> Actors = new();
    private static readonly FieldInfo? ActionField = typeof(Task).GetField("m_action", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? StateField = typeof(Task).GetField("m_stateObject", BindingFlags.Instance | BindingFlags.NonPublic);

    public static void Actor(string cause) => Actors.AddOrUpdate(cause, 1, (_, count) => count + 1);
    public static string TaskKind(Task task) => (task is Task<long> ? "int-task" : "other-task") + "|" + task.GetType().ToString();
    public static string HostKey(int reservation, Task task)
    {
        string[] frames = (new StackTrace(1, false).GetFrames() ?? [])
            .Select(DiagnosticMethodInfo.Create)
            .Where(method => method?.DeclaringTypeName is string type &&
                (type.StartsWith("Ores.Net.Runtime", StringComparison.Ordinal) || type.StartsWith("Oreslang.Generated", StringComparison.Ordinal)))
            .Take(3).Select(method => method!.DeclaringTypeName + "." + method.Name).ToArray();
        var action = ActionField?.GetValue(task) as Delegate;
        object? state = StateField?.GetValue(task);
        string target = (action?.Method.DeclaringType?.Name ?? "-") + "." + (action?.Method.Name ?? "-")
            + "|" + (action?.Target?.GetType().ToString() ?? "-") + "|" + (state?.GetType().ToString() ?? "-");
        if (state is Delegate continuation)
            target += "|continuation=" + continuation.Method.DeclaringType?.Name + "." + continuation.Method.Name
                + "|" + (continuation.Target?.GetType().ToString() ?? "-");
        return reservation + "|from=" + string.Join(" > ", frames) + "|to=" + target;
    }
    public static void HostAccepted(string key) => Hosts.AddOrUpdate(key, 1, (_, count) => count + 1);
    public static IReadOnlyDictionary<string,long> HostCounts() => Hosts;
    public static IReadOnlyDictionary<string,long> ActorCounts() => Actors;
}
