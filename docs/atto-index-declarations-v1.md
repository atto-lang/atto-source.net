# .NET facts for AttoIndex

## Facts of the ordinary compiler

```
oresnet --check SOURCE.atto --index NEW_FILE --index-unit UNIT [--compiler-git-sha SHA]
```

This is the command that atto-index uses. It writes what the checker of the ordinary compiler
resolved in one source file, in the format of atto-index.rs `docs/FACTS_V1.md`: functions and actor
members, parameters and locals, references, value flows, guards, statement sites, and calls, spawns
and sends with what they reach. Nothing is compiled, and every other command works as before.

- It exits with 0 if the file has facts, 1 if the source is refused and the file says why, and 2 if
  the command is wrong. Then there is no file.
- `UNIT` is the path of the source below the project root, with `/`. Imported files get names from
  the same root and are listed in `dependencies`, also one that is missing. Files of the shared
  library are not listed. A source that is not where its unit says cannot import files
  (`E_INDEX_DEPENDENCY_UNVERIFIED`).
- A function lists in `gaps` what its records leave out, and is then `partial`. Of a generic
  declaration, one instance is listed under the written name. One that is never used has a
  signature and no body, because nothing checked it.
- A condition is at its outermost operator, at the parenthesis around all of it, or at the dot of a
  call. A statement is at its first token, and a call of a member at its dot. The coverage map has
  the same places.

`verification/fixtures/nominal-index-v1` holds two programs with the facts of
atto-source.cranelift. `OwnedNominalIndexTests` checks that this compiler lists the same records
at the same lines.

## Declarations of the scalar profile

The single public `oresnet --index-facts-v1 SOURCE.atto LOGICAL_UNIT` entry point uses `IndexDeclarationsV1.Emit`: checked structured parser plus verified CFG module lowering, including supported root helper functions and ordered parameters. The narrower `StaticFactsV0Exporter.IndexFactsV1` remains a host-side verified scalar reference for the single-main subset. Tests compare the declaration records on the overlap. The two paths have different admitted profiles; neither claims body/ownership/control-flow parity, NativeAOT guest execution, or proof of completeness. UTF-8 logical identities preserve Unicode without a required extension; source files have .atto extension. No reflection-based serialization or guest runtime additions. Consolidates the unique producer and regression changes from #449 and #451 on current main; rerun exact combined candidate before merge. Previous separate host suite evidence does not qualify this new head.

## Experimental verified CFG SSA evidence
`oresnet --ssa-evidence-v1 SOURCE.atto LOGICAL_UNIT` emits a separate
`atto-ssa-evidence-v1` compact JSON sidecar from the same frozen
VerifiedCfgModule used by structured CIL compilation. Entry Argument
definitions map to ordered formal parameters; CFG edge arguments become
phi inputs indexed by predecessor block and destination parameter slot.
Normal jump/branch/return terminators, int/bool values, constants,
equality/less-than/not and typed positional calls are supported. Checked
arithmetic is preserved as checked_add/checked_sub/checked_mul, distinct
from generic add/sub/mul; this is not a proof of overflow behavior.
Explicit exceptional edges, unsupported opcodes, parallel edges and
non-scalar types reject the whole document. The declaration-profile lexer
gate remains in force (in particular, not all comparison spellings are
admitted). Budgets: 1 MiB source/output, 128 total blocks, 4096 definitions,
16384 operand uses, 1024 UTF-8 bytes for a canonical .atto unit.
No guest instrumentation or runtime dependency is added. The shared
AttoIndex verifier is independent; structural agreement is not producer
attestation, CIL/native translation proof or G8 certification.
Tests are included in StaticFactsV0Tests.Run; native execution remains
required before qualifying the producer.
