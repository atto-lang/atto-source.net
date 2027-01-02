using System.Text.Json;
using Ores.Net.Compiler;

internal static class ToolHooksCapabilitiesV1Tests
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new Exception("Tool hooks capabilities v1 regression: " + reason);
    }

    public static void Run()
    {
        using var document = JsonDocument.Parse(ToolHooksCapabilitiesV1.Manifest());
        var root = document.RootElement;
        Require(root.GetProperty("schema").GetString() == "atto.tool-hooks.capabilities.v1", "schema");
        Require(root.GetProperty("contract").GetString() == "atto.tool-hooks.v1", "contract");
        var tools = root.GetProperty("tools");
        Require(tools.GetProperty("index").GetProperty("level").GetString() == "L1", "index level");
        Require(tools.GetProperty("coverage").GetProperty("level").GetString() == "L1" &&
            tools.GetProperty("coverage").GetProperty("modes")[0].GetString() == "aot", "coverage level");
        Require(tools.GetProperty("profiler").GetProperty("level").GetString() == "L1", "profiler level");
        foreach (var tool in new[] { "debugger", "tracer" })
            Require(tools.GetProperty(tool).GetProperty("level").GetString() == "L0" &&
                tools.GetProperty(tool).GetProperty("modes").GetArrayLength() == 0, tool + " emits no probes");
        var hooks = root.GetProperty("hooks");
        Require(hooks.EnumerateObject().Count() == 29, "complete hook catalogue");

        // OwnedNominalCoverageTests counts these; a raise is numbered and counted like a throw.
        string[] counted = ["fn.enter", "stmt", "branch.arm", "branch.else_implicit", "error.throw", "error.raise", "error.catch", "cleanup.defer", "cleanup.finally"];
        foreach (var hook in hooks.EnumerateObject())
            Require((hook.Value.ValueKind == JsonValueKind.Object && hook.Value.TryGetProperty("coverage", out var status) && status.GetString() == "supported") ==
                counted.Contains(hook.Name), "coverage of " + hook.Name);

        // ci/test-nominal-calls.sh counts these. It does not tell a throw from a panic.
        foreach (var (hook, claim) in new[] { ("fn.enter", "supported"), ("fn.exit.normal", "supported"), ("fn.exit.throw", "partial"), ("fn.exit.panic", "partial") })
            Require(hooks.GetProperty(hook).GetProperty("profiler").GetString() == claim, "profiler " + hook);

        // Tie the claims to the producer. Update both together.
        string path = Path.Combine(AppContext.BaseDirectory, "nominal-index-v1", "calls.atto");
        var kinds = OresStructuredParser.NominalIndexFacts(path, "calls.atto", null, out _)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                using var row = JsonDocument.Parse(line);
                return row.RootElement.TryGetProperty("call_kind", out var call) ? call.GetString() : row.RootElement.GetProperty("kind").GetString();
            })
            .ToHashSet();
        foreach (var (hook, kind) in new[]
            { ("fn.enter", "function"), ("call", "call"), ("stmt", "site"), ("branch.arm", "guard"), ("actor.spawn", "spawn"), ("actor.send", "send") })
            Require(kinds.Contains(kind) && hooks.GetProperty(hook).GetProperty("index").GetString() == "partial", hook);
    }
}
