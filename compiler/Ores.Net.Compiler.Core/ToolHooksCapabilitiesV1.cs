using System.Text;

namespace Ores.Net.Compiler;

/// <summary>
/// atto.tool-hooks.v1 capability manifest (<c>oresnet --instrument-capabilities</c>).
/// Contract: atto-common-source docs/TOOL_HOOKS_V1.md, checked by tools/atto-hooks-conform.
/// Each status is what <c>oresnet --check SOURCE --index FILE</c> emits today (invariant I8).
/// A function lists in its gaps what its records leave out, so every index hook is partial. Coverage
/// (<see cref="OresStructuredParser.EmitNominalCoverage"/>) counts function entries, statements, branch
/// outcomes, catches and cleanups in AOT output. The
/// profiler (<see cref="OresStructuredParser.EmitNominalCalls"/>) counts calls, returns and failures, and does not
/// tell a throw from a panic. There are no debugger or tracer probes.
/// </summary>
public static class ToolHooksCapabilitiesV1
{
    private static readonly string[] Unsupported =
    [
        "fn.exit.raise", "fn.exit.cancel",
        "alloc", "free",
        "actor.receive", "actor.exit", "actor.restart",
        "task.suspend", "task.resume",
        "error.recover",
        "boundary.http", "boundary.tcp", "boundary.file", "boundary.db",
    ];

    private static readonly string[] Counted = ["error.throw", "error.raise", "error.catch", "cleanup.defer", "cleanup.finally"];

    public static string Manifest()
    {
        var output = new StringBuilder();
        output.Append("""
            {
              "schema": "atto.tool-hooks.capabilities.v1",
              "backend": "atto-source.net",
              "compiler_version": "net-nominal-sites-v1",
              "contract": "atto.tool-hooks.v1",
              "scope": "oresnet; index facts (--check SOURCE --index FILE --index-unit UNIT) hold functions and actor members, parameters, locals, references, value flows, guards, statement sites and resolved calls, spawns, sends and built-in calls with positions, also of sources with imports, modules or no main, and of a generic declaration one instance; a source that the compiler refuses gives a unit that says why; coverage adds AOT counters to the C# of nominal programs, also of several files, with classes, actors, enums, matches, errors, cleanup, lambdas and tasks, and refuses an event-sourced actor in an imported file and a generic declaration without a use with E_COVERAGE_UNSUPPORTED; files of the shared library have no counters; compile-coverage-v1 does the same for the CIL of a closed source of functions; the profiler counts calls, returns and failures of the functions of the same nominal programs, without telling a throw from a checked failure or a panic (emit-profile-nominal-csharp-v1); no debugger or tracer probes are emitted",
              "flags": {"index": "--check SOURCE.atto --index FILE --index-unit UNIT", "coverage": "emit-coverage-nominal-csharp-v1 SOURCE.atto UNIT --map MAP.json --out path/NominalProgram.g.cs", "profiler": "emit-profile-nominal-csharp-v1 SOURCE.atto UNIT --map MAP.json --out path/NominalProgram.g.cs"},
              "tools": {
                "index": {"modes": ["aot"], "level": "L1"},
                "coverage": {"modes": ["aot"], "level": "L1"},
                "profiler": {"modes": ["aot"], "level": "L1"},
                "debugger": {"modes": [], "level": "L0"},
                "tracer": {"modes": [], "level": "L0"}
              },
              "hooks": {

            """.ReplaceLineEndings("\n"));
        var rows = new[]
            {
                "    \"fn.enter\": {\"index\": \"partial\", \"coverage\": \"supported\", \"profiler\": \"supported\", \"*\": \"unsupported\"}",
                "    \"fn.exit.normal\": {\"profiler\": \"supported\", \"*\": \"unsupported\"}",
                "    \"fn.exit.throw\": {\"profiler\": \"partial\", \"*\": \"unsupported\"}",
                "    \"fn.exit.panic\": {\"profiler\": \"partial\", \"*\": \"unsupported\"}",
                "    \"stmt\": {\"index\": \"partial\", \"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"branch.arm\": {\"index\": \"partial\", \"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"branch.else_implicit\": {\"coverage\": \"supported\", \"*\": \"unsupported\"}",
                "    \"actor.spawn\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
                "    \"actor.send\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
                "    \"call\": {\"index\": \"partial\", \"*\": \"unsupported\"}",
            }
            .Concat(Counted.Select(h => $"    \"{h}\": {{\"coverage\": \"supported\", \"*\": \"unsupported\"}}"))
            .Concat(Unsupported.Select(h => $"    \"{h}\": \"unsupported\""));
        output.Append(string.Join(",\n", rows)).Append("\n  }\n}\n");
        return output.ToString();
    }
}
