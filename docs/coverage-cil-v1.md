# Ahead-of-time coverage: `coverage-cil-v1`

`compile-coverage-v1` compiles one `.atto` file to the same CIL as `compile-structured`, plus one
counter per site, and writes the matching atto-coverage v1 map. The counters are part of the
compiled program. They need no JIT, reflection or profiler, and work under NativeAOT.

```
oresnet compile-coverage-v1 SOURCE.atto LOGICAL_UNIT --map MAP.json --out DIR/OresGenerated.dll
```

`LOGICAL_UNIT` is the name used in the site keys, for example `src/main.atto`. The command never
overwrites a file.

## Sites

Site keys are the ones atto-source.rs and atto-source.llvm use, so the same source has the same
keys, lines and columns on every backend:

| Site | Key | Counted |
| --- | --- | --- |
| function | `unit::name/arity` | on entry |
| statement | `…/site/N` | before any part of the statement runs |
| arm | `…/gN` | when the arm is taken |
| missing `else` | `…/coverage/EVENT` | when the condition is false |

Sites are sorted by key, and a site's place in the map is its counter number.
A counter stops at its largest value instead of wrapping. A build has at most 65,536 sites.

## What is refused

A source either gets every site or is refused; there is no partial map.

- `E_COVERAGE_UNSUPPORTED`: the source uses something without sites yet. Today that is `match`,
  `if` used as a value, `trap!`, tasks, errors, cleanup, aggregates, refinement types, and functions
  too large to hold their counters.
- `E_COVERAGE_INVENTORY`: a compiler bug. Either a planned site was not emitted exactly once, or the
  module without its counters is not the ordinary module.

Ordinary builds contain no counters and do not change.

## Running a covered program

`host/Atto.CoverageNativeHost` runs a covered program the way `host/Ores.Net.NativeHost` runs an
ordinary one, then writes the counters:

```
dotnet publish host/Atto.CoverageNativeHost -c Release -r linux-arm64 -p:PublishAot=true \
  -p:GeneratedAssembly=/abs/OresGenerated.dll -o out
ATTO_COVERAGE_RECEIPT=/abs/new-file ATTO_COVERAGE_SITES=36 out/atto-coverage-guest
```

`ATTO_COVERAGE_SITES` is the number of sites in the map. The receipt must not exist yet.
It is a list of little-endian 64-bit values after the 8 bytes `ATTOCOV1`: signal (always 0), exit
status, result, number of counters, counters. A program that ends in a trap still writes its
receipt, with a non-zero status. A process that is killed writes none.

## Nominal programs

`emit-coverage-nominal-csharp-v1` does the same for the programs of
`emit-owned-nominal-modules-csharp`: classes, actors, enums, `match`, errors, cleanup, lambdas,
tasks, channels and protocols.

```
oresnet emit-coverage-nominal-csharp-v1 SOURCE.atto LOGICAL_UNIT --map MAP.json --out DIR/NominalProgram.g.cs
```

The map's target is `csharp-net10.0-nominal` and `artifact_sha256` is the digest of the C#. Keys,
kinds and positions are those of atto-source.cranelift, whose docs/coverage-object-v1.md lists them:

- Methods are `Class.name/arity`, and an actor's handler is `Actor.receive/1`.
- The arms of a `match` that gives a value are statements, and so is the value of `|x| -> x + 1`.
  `val x = match …` counts three times: the declaration, the match, and giving its value to `x`.
- A `catch` counts as `error` and the block of a `finally` or `defer` as `cleanup`, each with the
  key `…/coverage/EVENT`.
- The instances of a generic declaration share its counters.
- A function of a module is `module.name/arity`.

A program may have several files. The site of a function that an imported file declares names that
file, `src/lib/util.atto::clamp/1`, so `LOGICAL_UNIT` must be where the source is below the folder of
the project. Otherwise the imported files have no names, and the build stops with
`E_COVERAGE_DEPENDENCY_UNVERIFIED`. Sites are sorted by the whole key. Files of the shared library
have no sites. `source_tree` is the digest of the source, and with several files the digest of what
`sha256sum` prints for them, sorted by unit.

`E_COVERAGE_UNSUPPORTED` refuses an imported file with an event-sourced actor, a generic declaration
that is never used, and a function that returns one of its borrowed parameters. Each build also compiles the program without
counters, and stops with `E_COVERAGE_INVENTORY` unless removing the counters gives exactly that
program, every site has a counter and every counter a site.

`scripts/compile-shared-program.sh` with `ATTO_COVERAGE_UNIT=UNIT` builds such a program. It writes
the receipt described above when the process ends, also after `process.exit`. The C# needs no JIT
and works under NativeAOT. `ci/test-nominal-coverage.sh` compares the sites and hits of two programs,
one of three files, with those that atto-source.cranelift counted.

## Level

`oresnet --instrument-capabilities` reports coverage as L1 for ahead-of-time builds.
L2 also needs the error and cleanup hooks.
