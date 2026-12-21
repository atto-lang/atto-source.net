> **AI agent instructions (organization-wide):** Before working on code, issues, or pull requests, read and follow the [organization `AGENTS.md`](https://github.com/atto-lang/.github/blob/main/AGENTS.md), including its **merge-first stealth-development policy**. Honor any repository-local `AGENTS.md`, explicit holds, and GitHub-enforced rules.

# atto-source.net

## Guest execution requirements

[Atto execution policy](https://github.com/atto-lang/atto-spec/pull/951) requires **full guest AOT** even during development and debugging. OresVM dispatches compiled entries. No Atto interpreter, first-use compilation or fallback is permitted. Reject unsupported paths before emitting executable code.

JIT may only optimize existing compiled paths or instrument authorized side effects such as logs and traces. Sealed images forbid both forms of JIT. Test the same artifact with JIT disabled first. Compare results, errors, application effects and cleanup after enabling and removing optional probes. Qualify guest and process zero-GC separately.

**Dependency linkage and call dispatch are independent.** Static linkage includes a dependency in the image. Dynamic linkage binds an authenticated, ABI-compatible precompiled module before its initializers run. Either can use a fixed call target or select among admitted compiled targets at runtime. For example, a shared library can export one fixed function, and a static executable can use a vtable. Mixed linkage chooses per dependency. Sealed builds require static guest linkage but still permit closed dynamic dispatch. Neither choice authorizes runtime compilation or live rebinding. Only actors may upgrade under the separate generation protocol. See [package linkage](https://github.com/atto-lang/atto-spec/blob/main/language/package-linkage-profiles-v1.md).

Inspect guest reachability in the NativeAOT image. Test the cold callback and exception paths without dynamic method emission. NativeAOT alone cannot establish absence of CLR collection.


AttoLang compiler backend targeting .NET CIL and Native AOT on Windows and Linux.

## Canonical AttoLang naming and specification

This is the canonical [atto-source.net](https://github.com/atto-lang/atto-source.net) home. Use `.atto` source, `atto-*` names, and `https://github.com/atto-lang/atto-source.net.git` for Git remotes. Historical naming is not part of current usage documentation.

AttoLang (formerly Oreslang / ores-lang) uses `atto` as the canonical developer CLI and `attoc` as the compiler CLI where implemented. These are naming targets, not a claim that this backend installs both commands. Preserve historical executable, fixture and ABI identifiers until compatible replacements are independently tested. Record exact source head, actual executable names, help/version support, valid and invalid `.atto` inputs, and alias equivalence before certifying CLI parity.

- **Normative contract:** [atto-spec](https://github.com/atto-lang/atto-spec), including the versioned ownership, borrowing, equality, lifetime, effects and module-constant contracts. New implementation work must use these specs, not old backend examples.
- **Guest parity:** [atto-platform-conformance](https://github.com/atto-lang/atto-platform-conformance) and [atto-compilers-parity-testing](https://github.com/atto-lang/atto-compilers-parity-testing). Pin the exact source/tree and toolchain; distinguish passed, failed, unsupported and not-executed outcomes.
- **Shared and target requirements:** [atto-common-source](https://github.com/atto-lang/atto-common-source) and [atto-target-profiles](https://github.com/atto-lang/atto-target-profiles). Parser-only acceptance and host-only tests do not prove guest execution.

## Scope

This repository is the AttoLang ecosystem home for:

- CIL lowering, Native AOT workflows, actor runtime integration, and platform contract tests.
- Compatibility with the [canonical language specification](https://github.com/atto-lang/atto-spec) where applicable.
- Evidence-based tests, benchmark results, and cross-backend conformance reporting.

## Architecture and compatibility

AttoLang is designed around actors, explicit ownership, and portable concurrency semantics. Backend-specific optimizations must not silently change the shared language contract. Runtime capabilities, target restrictions, and unsupported features should be documented explicitly.

## Building and testing

Consult the checked-in source tree and CI workflows for verified commands and supported targets. Add target-specific build instructions and exact-head execution results as they become available; do not treat a passing host-unit test as proof of guest-language conformance.

## Project status

This README describes the repository's intended responsibilities. Feature support and release readiness must be established from implementation, tests, and CI evidence rather than this description alone.

## Related repositories

- [AttoLang organization](https://github.com/atto-lang)
- [Language specification](https://github.com/atto-lang/atto-spec)
- [Platform conformance](https://github.com/atto-lang/atto-platform-conformance)
- [Commercial infrastructure](https://github.com/atto-co)

## Repository ownership and contribution routing

**Belongs here:** .NET/CIL backend, NativeAOT compilation, explicit dotnet host-library imports, actor arenas and lifecycle implementation, and .NET-specific compiler tests.

**Belongs elsewhere:** Java/Graal host imports, LLVM lowering and portable language semantics belong in atto-source.java, atto-source.llvm and atto-spec respectively.

**Security and portability boundary:** Do not equate NativeAOT with zero GC: require ownership/capability checks, bounded actor-local heaps/stacks, deterministic reclamation and executed negative tests.

AttoLang is the canonical project identity; use `.atto` and `atto-*` names in current documentation. Do not duplicate normative semantics from [atto-spec](https://github.com/atto-lang/atto-spec).

**Evidence gate:** record exact compiler/runtime head and tree, target/toolchain, nonzero executed steps, positive and negative guest results, and explicit passed/failed/unsupported/not-executed states. Host-only CI and `steps=[]` do not establish guest support. README scope is not a feature-completeness claim.


## Zero-GC execution options

See [zero-GC options and qualification gates](docs/ZERO_GC_OPTIONS.md) for host versus guest collection, AOT, large external regions and evidence requirements (TARGET / NOT_EXECUTED).
