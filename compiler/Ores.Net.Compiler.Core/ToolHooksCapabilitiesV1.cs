using System.Text;

namespace Ores.Net.Compiler;

/// <summary>
/// atto.tool-hooks.v1 capability manifest (<c>oresnet --instrument-capabilities</c>).
/// Contract: atto-common-source docs/TOOL_HOOKS_V1.md, checked by tools/atto-hooks-conform.
/// Each status is what <c>oresnet --check SOURCE --index FILE</c> emits today (invariant I8).
/// A function lists in its gaps what its records leave out, so every index hook is partial. Coverage
/// (<see cref="CoverageCilV1"/>) counts function entries, statements and branch outcomes in
/// AOT output. There are no profiler, debugger or tracer probes.
/// </summary>
public static class ToolHooksCapabilitiesV1
{
    private static readonly string[] Unsupported =
    [
        "fn.exit.normal", "fn.exit.throw", "fn.exit.raise", "fn.exit.panic", "fn.exit.cancel",
        "alloc", "free",
        "actor.receive", "actor.exit", "actor.restart",
        "task.suspend", "task.resume",
        "error.throw", "error.raise", "error.catch", "error.recover",
        "cleanup.defer", "cleanup.finally",
        "boundary.http", "boundary.tcp", "boundary.file", "boundary.db",
    ];

    public static string Manifest()
    {
        var output = new StringBuilder();
        output.Append("""
            {
              "schema": "atto.tool-hooks.capabilities.v1",
              "backend": "atto-source.net",
              "compiler_version": "net-nominal-sites-v1",
              "contract": "atto.tool-hooks.v1",
              "scope": "oresnet; index facts (--check SOURCE --index FILE --index-unit UNIT) hold functions and actor members, parameters, locals, references, value flows, guards, statement sites and resolved calls, spawns, sends and built-in calls with positions, also of sources with imports, modules or no main, and of a generic declaration one instance; a source that the compiler refuses gives a unit that says why; coverage adds AOT counters to the CIL of one closed source of functions (no match, trap, throw, tasks, modules, classes, actors or if expressions) and refuses anything else with E_COVERAGE_UNSUPPORTED; no profiler, debugger or tracer probes are emitted",
              "flags": {"index": "--check SOURCE.atto --index FILE --index-unit UNIT", "coverage": "compile-coverage-v1 SOURCE.atto UNIT --map MAP.json --out path/OresGenerated.dll"},
              "tools": {
                "index": {"modes": ["aot"], "level": "L1"},
                "coverage": {"modes": ["aot"], "level": "L1"},
                "profiler": {"modes": [], "level": "L0"},
                "debugger": {"modes": [], "level": "L0"},
                "tracer": {"modes": [], "level": "L0"}
              },
              "hooks": {

            """.ReplaceLineEndings("\n"));
        var rows = new[]
            {
                "    \"fn.enter\": {\"index\": \"partial\", \"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"stmt\": {\"index\": \"partial\", \"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"branch.arm\": {\"index\": \"partial\", \"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"branch.else_implicit\": {\"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"actor.spawn\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
                "    \"actor.send\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
                "    \"call\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
            }
            .Concat(Unsupported.Select(h => $"    \"{h}\": \"unsupported\""));
        output.Append(string.Join(",\n", rows)).Append("\n  }\n}\n");
        return output.ToString();
    }
}
