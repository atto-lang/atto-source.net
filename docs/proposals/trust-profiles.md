# Draft: .NET actor trust profiles

Status: design proposal, not implemented or approved syntax. Tracks #1249; complements #188, #153, #166, #173 and #201. Do not introduce another runtime or duplicate their implementations.

Umbrella TenantVM architecture proposal. `tenant-multi-actor.md` (#1252) details the WASM tenant boundary; `dotnet-host-ffi.md` (#1253) details the C# host contract. Trust profiles are execution/trust profiles over one actor programming model, not distinct languages or runtimes.

## Ownership hierarchy

- OS process -> OresVM -> TenantVM -> Actor -> Task/Scope. One root runtime (OresVM + ores-scheduler) owns every level in every profile; no profile adds a second runtime, scheduler or reactor.
- A TenantVM hosts one or more actors; an actor hosts tasks and scopes. Every actor owns a heap in every profile (below).

## Trust profiles

- Trusted shared: native AOT, no WASM. Actors access explicitly authorized shared resources under verified borrowing; borrow conflicts are detected and rejected. Not a hardware security boundary against arbitrary unsafe native code.
- Trusted isolated: native AOT, no WASM. No shared mutable heap; messaging is copy/serialization only. Not a hardware security boundary against arbitrary unsafe native code.
- TenantVM: untrusted guest runs validated WASM inside a distinct Wasmtime Store (#188). WASM isolates the tenant from host and other tenants; Atto verified ownership and checked offsets isolate actors within the tenant.
- Profiles differ in trust and boundary enforcement, not in the actor model, heap ownership or scheduler.

## Per-actor heaps

- Every actor owns an unmanaged bounded heap, a logical stack and continuation frames, in every profile.
- Guest correctness must not depend on the CLR garbage collector: zero-GC guest execution and stackless continuations hold across all profiles. Measure native allocations and CLR GC pressure separately in qualification.
- Reclamation rules: no heap reclamation under a live borrow or live callback; STOP revokes admission, drains physical users, drops resources exactly once, and reclaims the arena only when no lease is live.

## Lifecycle invariants

- At most one active execution turn per actor.
- No heap reclamation under live borrow or lease.
- No stale-handle access: generations fence stale callbacks and handles.
- No cross-tenant memory access in the TenantVM profile.
- Exactly-once terminal completion and resource destruction per actor/tenant.
- Bounded mailbox, heap and continuation allocations.
- Cancellation leaves no permanently retained locks.
- Tenant destruction does not invalidate other tenants' resources.

## Relationship to #188 IsolationMode

- #188 adds `IsolationMode { TrustedInProcess, NativeVmIsolate, WasmtimeSandbox }` to `OresVmHost.cs` with fail-closed admission (both non-default modes denied until qualification).
- Intended mapping: `TrustedInProcess` ~ trusted shared (shared-actor borrowing); `NativeVmIsolate` ~ trusted isolated (copy/serialization, no shared mutable heap); `WasmtimeSandbox` ~ TenantVM (WASM boundary).
- The three profiles in this proposal are the canonical trust vocabulary; `IsolationMode` remains the runtime configuration surface. Reconciliation should confirm the mapping is one-to-one and that the shipping runtime fails closed for any mode whose qualification gates are unmet. Open question recorded in #1251: whether `TrustedInProcess` and `NativeVmIsolate` need separate borrow-checker implementations or one shared mechanism with a policy flag.

## Scheduling

- Follow #1249 topology: control loop, shared actor thread, bounded isolated and tenant dispatch pools; no independent GC/JIT/reactor/scheduler thread.
- One active turn per actor; retain leases across suspension; fence stale callbacks. Hierarchical scheduling and budgets under ores-scheduler, not a thread or a full scheduler per TenantVM.

## Qualification gates

- Actual compiled .atto guests for both native profiles and for the WASM profile (no interpreted fallback; precompiled WASM artifacts with no runtime compilation).
- Independent heap accounting; cross-actor pointer rejection; shared borrow conflicts; cancellation/STOP races; stale generation rejection; bounded allocation; sibling isolation.
- Untrusted production TenantVM admission stays disabled until gates pass (#188 fail-closed admission preserved).

## Acceptance

- One actor model with three selectable profiles under one root runtime; per-actor heaps in all profiles; every lifecycle invariant above verified by a compiled guest; #188 fail-closed admission unchanged until gates pass.