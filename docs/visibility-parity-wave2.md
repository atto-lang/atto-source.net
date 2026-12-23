# Visibility parity qualification

Tracks #1255, atto-lang/atto-spec#998/#999 and atto-lang/atto-platform-conformance#2357.

CLR assembly visibility is not package identity; preserve TenantVM isolation.

Audit existing implementation and open PRs first. Enforce private/default, pub[pkg], pub, explicit export, lexical internal, foreign external, protected and final independently of ownership. Authenticate package identity; intersect enclosing visibility. Test same namespace, sibling namespace, foreign package, forged identity, aliases, reexports, generics, reflection, inheritance, FFI and hotload. Reject unsupported constructs without emitting executable artifacts. Preserve full AOT, zero-GC, static/dynamic linking and dispatch, actor isolation. Require exact-head positive and negative compiled guest tests. Design only; NOT_EXECUTED. AI: GPT-6.2 Sol.
