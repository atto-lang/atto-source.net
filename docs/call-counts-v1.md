# Call counts: `call-counts-v1`

`emit-profile-nominal-csharp-v1` compiles the programs of `emit-owned-nominal-modules-csharp` with
three counters for each function, for atto-profiler. The counters are compiled in ahead of time:
no JIT, reflection or CLR profiler is involved. Nothing is timed or sampled.

```
oresnet emit-profile-nominal-csharp-v1 SOURCE.atto LOGICAL_UNIT --map MAP.json --out DIR/NominalProgram.g.cs
```

The map has the shape of an atto-coverage v1 map with function sites only, sorted by key. Its target
is `csharp-net10.0-nominal-calls`. Keys and positions are those of
[coverage](coverage-cil-v1.md#nominal-programs), which also says what is refused. More than 512
functions, the limit of one snapshot, fail with `E_PROFILE_UNSUPPORTED`.

| Count | Calls that |
| --- | --- |
| entered | entered the function |
| returned | returned normally |
| failed | ended in an error, a checked failure or a panic |

- A call that was cancelled, or had not ended when the counts were read, has entered and neither
  returned nor failed. A handler counts as cancelled when a task of its `task scope` panics and so
  stops it. atto-source.cranelift counts that as a failure.
- A handler fails when a task that it started and did not await fails, also after its last statement.
  atto-source.cranelift counts it as returned.
- A call starts when it is made. atto-source.cranelift starts a call that is not awaited at once only
  where its result is needed, so a call that nobody awaits can be missing there.
- All copies of a generic function share one row. A function that is never called has zeros.
- Actor handlers, members, class methods and suspending functions are counted like any other
  function. A suspending call counts once, however often it waits.
- Code that the compiler writes itself, and a lambda, have no row.
- A count stops at 4,294,967,296, which means "more than fit in 32 bits".
- Each build checks that the program without its counters is the ordinary one
  (`E_COVERAGE_INVENTORY` otherwise).

`Ores.Net.Runtime.CallCountersV1.Snapshot(functions, ordinal)` gives the frame that atto-profiler
reads, described in its `docs/CALL_COUNTS_V1.md`. `scripts/compile-shared-program.sh` builds a
program that writes it at exit:

```
ATTO_CALLS_UNIT=src/p.atto scripts/compile-shared-program.sh COMPILER_DIR RUNTIME_DIR p.atto p
ATTO_CALL_COUNTS=/abs/new-file ATTO_CALL_FUNCTIONS=$(jq '.sites | length' p.map.json) ./p
```

`ci/test-nominal-calls.sh` runs four programs, one of three files, and compares their counts.
