# ADR-015: Persistent Code Space and Live Dynamic-Predicate Dispatch

## Status

Shipped ([Phase 8](../../history/phase-8-closure.md)). Amended 2026-10-31,
2026-11-24, 2026-11-25 and 2026-12-02: the code a query links lives in the
one buffer (see the end). Amended 2026-12, clause selection:
what a load in a goal leaves. Amended 2026-12, the order of a file's
directives: a goal directive runs where it stands.

Implemented in chunks 114–128 (the closure doc maps them):

- A (114) generation counter, B (115–117) persistent code space,
- C (118) initial recompile-on-modify dispatch — the headline bug fix,
- E (119) amortised program growth,
- C-bytecode-level (120–128) the canonical engine-style dispatch:
  CP-frame ViewGen + new opcodes `enter_dynamic` / `check_visible` +
  born/died stamps + trampoline + `Nop` padding + O(clause)
  asserta/assertz/retract/abolish.

The final landing follows §3 (born/died generation-filtered) and §4
(entry trampolines, incremental chain) — the design originally
sketched and then deferred. The §4.1 recompile-on-modify approach
(chunk 118) shipped first as a stepping stone and is now gone; what
runs in production is the canonical design. Chunk D (the
`PrologQuery : IDisposable` lifecycle for generation pins) stays
dropped — there are no pins to release because retracted clauses are
filtered by `check_visible`, not deferred for physical GC.

## Context

Today a query is compiled whole, every time. `PrologEngine.SetupQueryFromTerm`,
on every `Query` / `QueryAll`:

1. gathers **all** clauses — every module's static clauses, a *snapshot*
   of the runtime dynamic store (`_dynamicClauses`), and a synthetic
   `__query__` clause wrapping the goal;
2. runs the transforms (DCG, meta-call, mode, module-rewrite);
3. compiles them with `ModuleCompiler` into one `byte[]` program;
4. links it — every `Call` / `Execute` operand is patched to the callee's
   absolute address in that program.

Per-predicate *compilation* is cached (`_staticPredicateCache`,
`_dynamicPredicateCache`, `_precompiledClauseCache`), so the compiler is
not re-run for unchanged predicates. But the **assembly + linking** in
steps 3–4 is redone every query — O(program size) — and that is where two
problems live.

**Problem 1 — overhead.** Re-assembling and re-linking the entire program
on every query is wasted work. The bulk of a program is static and never
changes; only the `__query__` clause is genuinely query-specific.

**Problem 2 — the dynamic snapshot is frozen (the headline bug).** Step 1
snapshots `_dynamicClauses`. A direct call to a dynamic predicate runs
that snapshot's compiled bytecode at a link-time-fixed address. So a
modification made *during* the query is invisible to a later goal in the
same query:

```prolog
:- dynamic visto/1.
?- assertz(visto(a)), visto(a).      % ISO: true.  Shumway: false.
```

`assertz` updates the live `_dynamicClauses`, but the running query's
bytecode — and the address its `Call visto/1` was linked to — were frozen
at setup, when `visto/1` was empty. This violates the ISO **logical
update view** (a goal sees the database as of when *that goal* began).

`clause/2`, `retract/1`, `abolish/1` are *not* affected — they are
builtins that consult the live `_dynamicClauses` directly. Only a direct
call to a dynamic predicate (and a `findall/3` over one) sees the snapshot.

Two non-issues were ruled out by earlier Phase-8 work:

- The engine **does** have last-call optimisation (chunk 110): deep tail
  recursion runs in constant control stack.
- The deep-recursion overflow was the list-materialiser recursing per
  element, fixed in chunk 111.

So this is purely the snapshot-vs-live model. A correct fix is an
architecture change, which is why it gets an ADR rather than a patch:
it touches the compilation model, the query lifecycle, and — through the
finalizer path — the threading model (see ADR-001's single-threaded-engine
invariant).

## Decision

Move from per-query whole-program assembly to a **persistent unified code
space**, with **transient queries** layered on top, and make
dynamic-predicate visibility correct via a **generation counter** that
implements the logical update view.

### 1. Persistent code space

The engine owns one growable code area into which every predicate is
compiled and linked **once**. Predicate entry addresses are stable.
Inter-predicate `Call`s are linked within this space and stay valid for
the engine's life. `consult` of *new* predicates appends to it.

### 2. Transient queries

A query no longer re-assembles the program. It compiles only its own
`__query__<Id>` clause (`Id` a globally incrementing integer) as a small
standalone chunk; that chunk's handful of `Call` sites are patched to
addresses in the persistent space. The chunk is discarded when the query
ends. The persistent space is untouched by queries — only `assert` /
`retract` / `consult` modify it.

Per-query cost drops from O(program size) to O(query-goal size).

### 3. Generation counter — the logical update view

A per-engine counter is incremented by every `assertz` / `asserta` /
`retract` / `abolish`. Each dynamic clause carries two generations:
`born` (when asserted) and `died` (when retracted; ∞ while live).

A query captures the counter value `G` at start. A call to a dynamic
predicate iterates only clauses with `born ≤ G < died` — so it sees
exactly the database as of when it began, and a later goal in the same
query, being a *new* goal evaluated against the live store, captures a
*newer* `G` and does see an earlier `assertz`.

`retract` is **logical**: it only sets `died := counter`.

> **As built (see phasing D):** there is **no** deferred physical-removal
> GC. The retracted clause's `died` slot is patched in the bytecode in
> place and the next `check_visible` filters it out; the clause's bytecode
> stays put. The running program buffer is append-only, so an in-flight
> backtracking call still sees its own snapshot without any generation pin
> to hold the clause alive. The "erased clause + deferred GC" design below
> was obviated.

### 4. Dynamic-predicate dispatch

Each dynamic predicate has a **stable entry trampoline** at a fixed
address. `assertz` compiles the new clause, appends it to the code space,
and relinks the predicate's `try/retry/trust` chain locally (O(1) — patch
the previous last clause). `retract` sets `died`. Because the *entry*
address never moves, callers' linked `Call`s never go stale.

#### 4.1 Original sketch — recompile-on-modify with an address redirect (SUPERSEDED)

> **Not what shipped.** This recompile-on-modify redirect was the chunk-118
> stepping stone; it landed, fixed the headline bug, and was then **removed
> in full** (chunks 120–128) — `_dynamicRedirects`, `MarkDynamicStale`,
> `ResolveDynamicTarget`, `DynamicRecompiler`, `RecompileDynamicPredicate`
> are all gone from the code. The shipped mechanism is the canonical
> engine-style dispatch — `enter_dynamic` / `check_visible` opcodes plus
> in-place `assertz` / `asserta` / `retract` bytecode patching against a
> stable entry trampoline (`DynamicCodePatcher`). See §4 above and phasing
> chunk C for the as-built design. The sketch is kept here as the recorded
> road not taken.

After chunk B the program is `prefix | static region | query region`,
and a dynamic predicate is still snapshot-compiled into the per-query
region — correct as of query setup, stale after a mid-query `assertz`.
The implementation scoping settled on this design (leaner than the
two-segment sketch it replaces — no new code-addressing mechanism):

- **Growable program, with slack.** The query program buffer is
  allocated with spare capacity; the engine can append to it. The
  interpreter re-reads `code` from `engine.CurrentProgram` at the top of
  its dispatch loop, so an append (or, on slack exhaustion, a realloc)
  is picked up. Choice-point and `Cp` addresses are offsets — stable
  across an append.
- **Address redirect.** `engine` holds a map *setup-address →
  current-address*, empty for a query that never modifies the database
  (so the common path pays only one emptiness check per call). When
  `assertz` / `retract` / `abolish` touches a dynamic predicate `d/N`
  mid-query, it marks `d`'s setup entry address *stale* in the map —
  O(1), no recompilation yet.
- **Lazy recompile.** A `Call` / `Execute` whose target is redirected to
  the *stale* marker triggers a host recompile: `d/N`'s current clauses
  are compiled (unindexed — so no switch-table-table growth), linked at
  the program's end against the query's symbol map, appended, and the
  redirect updated to the real new address. So a bulk `assertz` loop
  stays O(1) per assert; a predicate is recompiled at most once per
  call that follows a batch of edits.
- **The logical update view falls out.** Old compiled bodies are never
  freed, so a call already backtracking through an old body keeps its
  clause set, while a *new* call redirects to the freshly compiled body
  — a goal sees the database as of when it began.
- **Clauses stay compiled, so cut is free.** A `!` in a dynamic clause
  body is an ordinary `cut` opcode. The rejected alternative — a builtin
  that interprets clause terms — cannot get cut right without
  re-implementing clause dispatch (a `!` reached through `call/1` is
  local to the call, not the predicate).
- **Literal pools.** A clause asserted mid-query may carry a new string
  / float / bigint literal; the interpreter re-reads the literal pools
  from the engine alongside `code`, since the persistent pools (chunk B)
  may have grown. Atoms and inline integers are unaffected (global atom
  table / in-cell payload).

This is the single largest chunk of the ADR — a growable program plus
the redirect/recompile machinery, ~5 interacting pieces with no
green-landable sub-increment — and is best taken as its own focused
effort with incremental build/test cycles.

### 5. Re-consult relink

Re-consulting a module recompiles and relocates its predicates; callers
of a changed predicate must be relinked. A `consult` that only *adds* new
predicates needs no relink. Linking thus moves from per-query to
per-consult — acceptable, as consult is a load-time operation.

### 6. Query lifecycle — `PrologQuery : IDisposable` (DROPPED)

> **Not built.** This whole lifecycle existed only to release a query's
> *generation pin* so deferred physical `retract` could reclaim a clause.
> The canonical implementation keeps no generation pins and defers no
> physical removal (see §3 and phasing D), so there is nothing to dispose:
> a `PrologQuery : IDisposable` would be an empty-`Dispose` wrapper, and
> `PrologQuery` / `OpenQuery` / the finalizer path do not exist in the code.
> The sketch below is retained as the road not taken.

A query is a concrete `IDisposable`:

```csharp
using (var q = engine.OpenQuery("p(X)."))
    foreach (var s in q) { ... }
```

`using` gives a deterministic `Dispose` on the engine's thread, which
releases the query's generation pin (so deferred physical `retract` GC
can advance) and frees its transient chunk and choice points.

A query has no single natural "end": `QueryAll` is lazy and a consumer
may abandon the enumeration with choice points still live. The end-of-
query signal is therefore `Dispose` (which `foreach` calls automatically,
including on `break`/exception) or exhaustion.

A **finalizer** is the backstop for a leaked, never-disposed query, via
the standard `Dispose()` / `Dispose(bool)` / `GC.SuppressFinalize`
pattern — **with one mandatory rule**: the finalizer runs on the GC
finalizer thread, not the engine's thread, and the engine is
single-threaded (ADR-001). So:

- `Dispose(true)` (explicit / `using`, on the engine's thread) releases
  the generation pin and frees resources **directly**.
- `Dispose(false)` (finalizer thread) must **not** touch engine state.
  It only enqueues "query `Id` is dead" onto a thread-safe queue; the
  engine drains that queue at a **safe point** (e.g. the start of the
  next query) and releases the pins there — the same safe-point
  discipline the atom GC already uses (ADR-003).

The finalizer is a safety net, not the mechanism: it is non-deterministic,
so a leaked query holds its generation pin until the GC runs. `using` is
the expected path.

### 7. Incremental indexing

A dynamic predicate has one layout, the chain of section 4. What selects
its clauses is data beside the chain, kept by the operations that change it
(ADR-041): the candidates of a call by key, an index over the chain of a
predicate that stopped changing, and a table of its facts keyed on every
argument. None of them is code laid out for the predicate, so an `assert`
or a `retract` recompiles nothing.

### 8. Code-space compaction — not needed (superseded framing)

> **Superseded (see phasing E).** The original worry was that `retract` /
> `abolish` / re-`consult` leave unreachable bytecode requiring a moving
> compaction / code-GC pass. That was the wrong framing: incremental
> in-place patching (chunks 127–128) does not append superseded bodies in
> the first place, and the per-query buffer is ordinary managed state the
> GC reclaims when the query ends. `compact_dynamic_buffer/0` exists as an
> explicit reclaim hook, but no moving code-GC is required.

## Addendum: the static region's layout is append-only

A linked address must survive a consult. The engine assumes it (dispatch
tables, debug metadata, anything a host holds), and the wasm tier depends
on it outright: its group modules bake deopt pcs, resume markers and BP
encodings, so an address that moves points into different code. That was
not true until measured and fixed: the region was laid out as "what the
module compiler produced, then the precompiled prelude appended", so
consulting a source put it BEFORE the prelude and pushed every prelude
predicate down. Two plain facts moved all 531 of them; a library load
moved them thousands of bytes.

The layout is now decided by ORDINALS, not by list order. Reading the
predicates being laid out as A and the ones the layout already holds as B:

- **B minus A** keeps its ordinal, and therefore its address.
- **A minus B** is appended: fresh ordinals at the end.
- **A intersect B** splits. Unchanged (same bytecode, switch tables and
  call sites) keeps its ordinal. CHANGED — a reconsult — is treated like a
  fresh predicate: the new version is appended, and the OLD version stays
  exactly where it was, laid out but owning nothing.

That last part is what keeps a reconsult from moving anything. The
superseded version is a DEAD REGION: its bytes are emitted so the code
after it keeps its address, its functor resolves to the new version's
address, and nothing links to it, so its call sites are left unpatched.
It is unreachable by construction.

**The holes are bookkept.** `Linker.DeadRegions` (surfaced as
`PrologEngine.StaticDeadRegions`) records each one's address, size and the
functor whose version it was. Nothing reuses them yet — a program that
reconsults in a loop grows its static region — and the inventory is
exactly what a future pass needs to fill a hole with a predicate that
fits, or to compact the region when no baked address is outstanding.
Compaction is not free to schedule: it moves addresses by definition, so
it may only run where the engine can prove nothing holds one.

## Addendum: unlinking dead entries

A retracted clause's entry stays in its chain with `died` set, and every
call that reaches it pays a `check_visible` that fails. Left alone they
accumulate: a predicate emptied and filled again holds every generation it
ever had. So they are unlinked: the `<next>` of the entry before them is
pointed past them. Their bytes and their own `<next>` stay, since a choice
point may resume there.

**When.** A sweep of a predicate does not run while a choice point resumes
at one of its chain entries and its goal has yet to see a clause the sweep
would unlink. A goal that began before a retract has to see the clause it
removed (section 3): its own next entry is intact either way, but a live
entry further on would send it past the dead ones that follow. The choice
point holds its goal's view, and each dead entry its stamps, so the sweep
asks: it waits when one of the clauses retracted since the last sweep is
in that view, and when the choice point resumes at a dead entry. A goal
resting on a live clause whose view holds none of them loses nothing, and
the sweep runs under it: a loop driven by failure over a predicate that
its own body adds to and retracts from would otherwise keep every clause
it ever retracted. The choice points are those of every open activation on
the buffer, not only the one that retracts: a query nested in another (a
foreign predicate that runs a query, a consult) starts on the buffer the
suspended one is on.

**How.** A chain records one link to re-make per retirement and replays
them (`GarbageCollectClauses`), from four dead entries on. An attempt walks
every choice point, so the next one waits for as many more dead entries as
it walked choice points over 256: under a deep stack the dead entries stay
linked a little longer, and the walks cost in proportion to the retracts.

## Addendum: the literal pools are released with the code

The pools of packed text (PSTR), floats, big integers and images (ADR-063)
give a literal a stable id for the engine's life, which the bytecode embeds. They
used to grow only: a program that asserts and retracts clauses with
distinct literals for as long as it runs kept every literal it ever
named. Now an entry is pinned or counted, and the counted ones go when
nothing names them.

**Pinned.** Static code keeps its literals for the engine's life: the
static region as it is linked, a loaded module's as its ids are remapped
into the pools, a consult linked live into a running query, and the
helper predicates the engine keeps to link into any activation. A pinned
entry is never counted and never freed; a second consult of the same text
interns nothing.

**Counted.** Every other code unit adds one reference per literal operand
when it enters the live code, by a walk of its bytecode, and releases them
when it leaves. The units of a buffer are each clause of the dynamic region
linked at setup and what that region holds outside its clauses, each clause
chunk an assert appends, an assert's helpers, a trampoline and a wasm shadow
snapshot (ADR-054); they are recorded on the buffer's chain table and
released when the buffer dies, which is when the host has replaced its
table and no activation runs on it. A clause goes earlier, whether it came
with the program or was asserted: when the chain reclaim bypasses it (the
addendum above), its code cannot run again, so its literals go then; this
is what bounds the one query that never ends. `abolish/1` reclaims at once
the clauses it removes. A query's transient region is a unit of the
query, released when the query ends.

**The compiled tiers.** The IL emitted at run time holds its packed text
and images as objects in a table the delegate closes over (a static field for
continuation methods), never as ids: a snapshot of a dynamic predicate may
be evicted and still running when its clauses' chunks die, and no sweep
can reach what it holds. Its compile may run on the worker while the
engine's thread sweeps, so a snapshot carries the values its ids name,
frozen when it was built. Floats are baked as values; persisted IL keeps
the ids a bundle's module gave it, whose entries are pinned at load; the
wasm tier bakes its images into the module.

**The sweep.** An entry released to zero waits for the sweep, which frees
every waiting entry still at zero and lists its id for reuse. The sweep is
proportional: due when the entries at zero are at least 32 and an eighth
of the pool, so a same-literal churn keeps its entry and a distinct-literal
churn pays amortised constant work; it runs at the chain reclaim, at a
query's end and at the end of a query's setup, after every unit of the
setup holds its references. Every pool has a version, moved by a new or
reused id and by a sweep that freed something: an activation's copies of
the pools (the interpreter's, the images') refresh when a version differs
from the one they were taken at, where they used to refresh when a count
grew. A freed id is reused only once no live code names it, so a copy is
stale only at ids nothing reads.

**What stays.** The helper registry pins the literals of an asserted
clause's control constructs, as it keeps their code.

## Consequences

- Per-query overhead drops from O(program) to O(query goal).
- The ISO logical update view is honoured; `assertz(d(1)), d(1)` works.
- New machinery (as built): the persistent code space and its cached
  static region, generation bookkeeping on dynamic clauses
  (`born`/`died` + the `enter_dynamic`/`check_visible` opcodes), in-place
  `assertz`/`asserta`/`retract` bytecode patching, and incremental
  multi-arg index updates. (The originally-sketched deferred-`retract` GC
  and query finalizer path were dropped — see §3, §6, phasing D.)
- The single-threaded-engine invariant (ADR-001) is preserved.
- It is a large change; it is phased so each chunk lands on a green suite.

## Implementation phasing

Each is its own chunk, landing with the test suite green:

- **A — Generation counter.** ✅ *Done.* The monotonic per-engine counter
  (`PrologEngine.DbGeneration`), bumped by every `assertz` / `asserta` /
  `retract` / `abolish` through the single dynamic-store mutation
  chokepoint. A query captures it at start. The `born`/`died` clause
  stamps and logical (deferred) `retract` are deferred to chunk C, which
  consumes them in the dynamic-dispatch clause iteration — stamping
  clauses before anything reads the stamps would be unconsumed
  speculative state.
- **B — Persistent code space.** ✅ *Done.* Static predicates are linked
  once into a cached region; a query links only its transient region (the
  dynamic snapshot — until chunk C — plus `__query__` and its auxiliaries)
  against it.
  - *Done (chunk 115):* the `Linker` external-symbols path — a predicate
    set can be linked against an already-linked region's functor→address
    map, so its `Call`s into that region are patched to real addresses
    rather than the undefined sentinel.
  - *Done (chunk 116):* persistent literal pools. The string / float /
    bigint pools had to become engine-persistent with stable ids — a pool
    rebuilt per query would not let a cached static region's embedded pool
    ids survive to the next query. `ModuleCompiler.Compile` now takes an
    optional `LiteralPools`; passed pools accumulate (interning dedupes),
    so a literal keeps its id query to query. `null` keeps the original
    fresh-per-module behaviour.
  - *Done (chunk 117):* the `SetupQueryFromTerm` split. The compiled
    predicates are partitioned into the static region and the per-query
    region; the static region links once into `_staticLink` (nulled by
    `ConsultString` / a bundle load), and each query links its region
    against it with external symbols, then assembles `prefix | static |
    query` and merges the two regions' address maps, switch tables and
    `PredicatesByAddress`.
  - *Finding the ADR sketch missed:* a **static predicate may call a
    dynamic one**, whose address is only known per query (it lives in the
    transient region). The `Linker` now reports such sites
    (`LinkResult.UnresolvedSites`); the cached static region's bytecode is
    never mutated, but each query re-patches those sites in the assembled
    `program` once the dynamic addresses are known. (A fully stable
    dynamic entry address — chunk C's trampolines — will later let even
    those sites link once.)
- **C — Live dynamic dispatch.** ✅ *Done* — implemented in two phases.
  - *First landing (chunk 118)*: a stepping-stone recompile-on-modify
    redirect map. The program buffer grew via `Engine.AppendCode`, the
    interpreter re-read `code` each dispatch-loop iteration, and a
    setup-address → current-address redirect on `Engine` had `assertz`
    / `retract` / `abolish` mark the predicate stale; the next call
    triggered a whole-predicate recompile. Fixed the headline bug; was
    correct but coarse (O(clause-count) per assert, dead bodies in the
    buffer per re-call). **No longer present** — superseded by the
    canonical implementation below.
  - *Final landing (chunks 120–128)*: the canonical engine-style
    dispatch, matching the §3/§4 sketch.
    - **Chunk 120** — choice-point frame gets a `ViewGen` slot
      (ADR-005 updated). `PushChoicePoint` captures
      `Engine.CurrentViewGen`; `RetryMeElse` / `TrustMe` restore it.
      Uniform across all CPs (zero for static predicates).
    - **Chunk 121** — two new opcodes (ADR-006 updated):
      `enter_dynamic` (1 byte) samples `DbGeneration` into
      `CurrentViewGen` at every dynamic predicate's entry;
      `check_visible <born:long> <died:long>` (17 bytes) backtracks if
      the captured view-gen lies outside `[born, died)`. The two
      `LongValue` operands are the encoding.s first 64-bit operands — the
      generation counter needs more than 32 bits for a long-running
      engine. The interpreter reads `DbGeneration` through
      `Engine.DbGenerationProvider` (a `Func<long>`) so
      `Shumway.Interpreter` stays independent of the embedding layer.
    - **Chunk 122** — the compiler emits the new opcodes for dynamic
      predicates: `enter_dynamic` at the entry and `check_visible`
      before each clause body. Single-clause and chain layouts both
      handled; with always-visible sentinel values (`born=0`,
      `died=MaxValue`), behaviour is unchanged.
    - **Chunk 123** — per-clause chain state on `PrologEngine`
      (`_dynChains`). After every query setup the walker pairs each
      `check_visible` opcode it finds with the corresponding clause in
      `_dynamicClauses`. `retract` patches the clause's `died` slot in
      place (`BytecodeIO.WriteInt64`, 8 bytes) — the next
      `check_visible` filters it out.
    - **Chunks 124–125** — fail-stub at offset 10 of the prefix
      (`call_builtin fail/0`, preceded by `trust_me` to pop the chain
      CP — without that, `retry_me_else <fail-stub>` would retain the
      CP and loop forever). The compiler emits `retry_me_else
      <fail-stub>` as the last clause's chain instruction (not
      `trust_me`) so its operand is patchable in place when assertz
      appends a new clause.
    - **Chunk 126** — chain state also tracks each clause's
      chain-instruction `<next>` operand, the 4-byte address an
      assertz will patch.
    - **Chunk 127** — `assertz` is now incremental: compile one
      clause via `ClauseCompiler`, build a chunk (`retry_me_else
      <fail-stub>; check_visible <born=gen> <died=∞>; <body>`),
      append it, patch the previous tail's `<next>` operand in place.
      Per-assert cost: O(clause size).
    - **Chunk 128** — `asserta` is incremental too. The trampoline
      pattern: every dynamic predicate's compiled bytecode begins with
      `enter_dynamic; execute <chain-head>` (6 bytes). Asserta patches
      the trampoline's `execute` operand to install a new head; the
      previous head's `try_me_else` (9 bytes) is demoted in place to
      `retry_me_else <same-next>` (5 bytes) + 4 `Nop` opcodes — same
      9-byte footprint, the address operand at bytes 1–4 stays valid
      (`retry_me_else`'s `<next>` is at the same offset as
      `try_me_else`'s). A new `Opcode.Nop` (0x56, 1 byte, just
      `AdvancePc(1)`) makes the demotion uniform. The chunk-118
      redirect machinery — `_dynamicRedirects`, `MarkDynamicStale`,
      `ResolveDynamicTarget`, `DynamicRecompiler`,
      `RecompileDynamicPredicate`, `MarkDynamicModified` and the
      check in `Call` / `Execute` opcodes — is **all removed**.
      `Engine.RefreshLiteralPoolsCallback` lets the incremental assert
      paths update the interpreter's literal pool snapshot when a new
      clause interns a new literal.

  End state: every dynamic-predicate operation is O(clause size) or
  better — `assertz` and `asserta` compile one clause and patch a few
  bytes; `retract` patches 8 bytes; `abolish` patches 8 bytes per live
  clause. Cut is a normal `cut` opcode (clauses stay compiled).
  Logical update view holds via born/died — an in-progress call's
  captured view-gen is below an assertz/retract's gen, so it sees the
  database as of when its goal began. The trampoline + Nop-padding
  approach lets both directions of insertion stay in-place patchable
  with no opcode-size mismatch and no extra CP overhead at runtime.
- **D — Query lifecycle — obviated, dropped.** D existed to release a
  query's *generation pin* on `Dispose` so deferred physical `retract`
  could reclaim a clause once no live query could still see it. The
  canonical implementation (chunks 120–128) keeps **no generation
  pins** and defers **no** physical removal: a retracted clause has its
  `died` slot patched in the bytecode and the next `check_visible`
  filters it out; the clause's bytecode stays in place (the running
  program is append-only, so an in-progress backtracking call still
  sees its own snapshot). A per-query `Engine` — program buffer,
  choice points, heap — is ordinary managed state the GC reclaims when
  the enumeration ends or is abandoned. There is no pin to release, no
  unmanaged resource, no leak; a `PrologQuery : IDisposable` would
  therefore be an empty-`Dispose` wrapper. Should a future change
  reintroduce deferred physical removal (e.g. a moving code GC), the
  lifecycle returns with it.
- **E — Program-growth cost — addressed (chunk 119, refined by 127–128).**
  Chunk 119 measured the pathological pattern (one query asserting-then-
  calling a dynamic predicate in a loop, forcing a whole-predicate
  recompile each iteration): the chunk-118 redirect's `Engine.AppendCode`
  re-copied the whole growing buffer every append — O(n³) overall
  (n=1500: 11.5 s, 12.7 GB allocated). Capacity doubling made the
  append amortised O(1); n=1500 fell to 3.9 s / 1.5 GB. The residual was
  O(n²), dominated by recompiling the whole predicate on each
  modification. Chunks 127–128 removed even that: `assertz` and
  `asserta` now compile only the new clause, append a chunk of size
  O(clause), and patch the chain in place. The buffer growth per
  modification is O(clause size) — the canonical minimum, not the
  pathological one. A moving "compaction" GC was the wrong framing all
  along: incremental append prevents the superseded bodies rather than
  collecting them, and relocating live code past in-flight choice
  points would be far harder. (Across queries there is no leak
  regardless — the per-query buffer is reclaimed by the GC when the
  query ends.)

## Amendment (2026-10-31): a query's code lives in the buffer

As shipped, a query's own code (the `__query__` clause and its helpers) was
linked into a buffer of its own at an address above the persistent program,
and the interpreter read a two-buffer view split at that address. The
persistent program grew below the split while the query ran, and nothing
stopped it from reaching it: a long query that reloaded files thousands of
times grew its code into the split, where the view read the query's code
instead, and ran it (#189). An interim fix moved the split just below the
resume markers.

The buffer is now one array, and the query's code is appended to it at
setup, right after the persistent program, or into a hole an earlier query
left. What the query appends while it runs (asserted clauses, consulted
files) follows it. When the query ends its code is given back: the buffer
shrinks to where the code began when nothing was appended after it, else
the bytes join the free list, where the next clause, live link or query
takes them. The view is a plain array again, so every read is one index,
and nothing classifies an address by a split: a query's range is recorded
with its program (`LinkedProgram.QueryStart`/`QueryEnd`), and a pc past the
end of the nearest linked predicate is an appended clause wherever it lies.

The buffer has one limit, `PrologEngine.CodeSpaceLimit`, at most the resume
markers (1 GB), which is the default in a 64-bit process; a 32-bit process
defaults to 256 MB, since its heap cannot hold an array near the markers.
Growing past the limit, or failing to allocate the grown array, is
`resource_error(code_space)`; an assert checks for room, at the end or in a
hole, before it changes the database.

## Amendment (2026-11-24): a module brought in is added to the linked program

The code of a module of an attached library comes in when a goal first needs
it ([ADR-075](075-dynamic-library-bundles.md)). The goal links that code into
the buffer it runs on, as it links what a consult defines while it runs.
That link was the goal's alone: bringing the module in marked the buffer
stale, and the next query linked the whole program again, the module's code
with the static region. A program that brings its libraries in one at a time
paid one link of everything for each: 0.14 s on the desktop and 0.4 to 0.5 s
in a page, with a runtime of 4,300 predicates.

When the goal runs on the host's buffer, what it linked stays.

- The code is where the goal put it, after the dynamic region. Its versions,
  its literal references and its atom claims are in the buffer's table, as
  for any code linked while a query runs.
- The engine keeps its predicates by address, their addresses by functor
  with the bare names a module's locals take, and its switch tables at the
  slots its code names. The calls the static region made to these predicates
  before there was anything to call are written with their addresses, as a
  link of the region would have them.
- The queries that follow find the program as it is. Their address maps are
  the ones the adoption left. Their switch-table list has the adopted tables
  at their slots and the query's own after them. The adopted tables take
  their slots past a gap of 1,024 after the dynamic region's.
- The maps are replaced, not changed. An activation suspended on the buffer
  keeps the ones it has: it has no slots for these tables, and it finds the
  module by the undefined-predicate path, as before.
- The static predicates of the linked program are the static region's and
  the adopted ones. The WebAssembly tier's batch and its reconciliation read
  both, and compare a version that advances with either.

The program is laid out again, as before, when the goal runs on a buffer the
host has replaced, when no goal is running, when a debug session is attached,
and when the link did not take every static predicate of the module. A
layout for any other reason (a consult, a change of tier, a compaction)
links the adopted predicates with the static region and empties the record.

Measured with a runtime and a library of 967 modules attached, CPU capped,
the query after a module is brought in costs 0.03 s on the desktop against
0.14 s. In a page it takes what any query of the page does, 0.15 s, against
0.4 to 0.5 s. The page's WebAssembly tier gains more than the link: a layout
of the program drops every snapshot of a dynamic predicate (ADR-054), and
the query after it compiled them again. Where the page compiles a program
after each change, the second message to an object of a library just brought
in went from 2.3 to 3.2 s to 0.15 to 0.27 s.

A consult made by a running goal is not adopted: it changes the clauses of a
module, which the next setup transforms and compiles.

## Amendment (2026-11-25): the dynamic predicates a goal declares or makes stay

The amendment above keeps the code of a module a goal brings in. The goal
that attaches a library still left the next query a layout of the whole
program. Declaring the library's modules marked the buffer stale, a module
with initialization goals was loaded as a consult loads one, and from then on
every assert of that goal went to a buffer the host no longer had. With a
runtime and a library of 967 modules attached, the query after the attach
took 0.32 to 0.45 s on the desktop, and about 1.2 s in a page.

- An attach from a running goal that only declares modules leaves the layout
  to that goal. The goal links an entry for each dynamic predicate the library
  declares, as it does for one a consult declares while it runs, and those
  entries join the linked program as the code of a module brought in does. A
  predicate the program had that takes clauses from the library gets the stub
  that installs them first in the goal's chain, where the store has it.
- A module with initialization goals comes in before its goals run, as a call
  brings a module in. The links of those modules join the program together,
  with one copy of its maps.
- At the end of the attach, the buffer gets the room a layout gives one, twice
  its length: what the attach added filled the room it had, and the next
  module a goal brought in moved the whole buffer to a larger array.
- Code a goal adopted is linked code. The auto-compaction measures the
  buffer's growth from the last adoption as from the last layout: counted as
  growth, the adopted code laid the program out again two queries later.
- A dynamic predicate a goal makes with assert, in the buffer the next setup
  keeps, joins the linked program at that setup. It took a new product before.
- A chain a goal builds again (a predicate the program had, with no clause of
  its own, that takes the library's stub) leaves an execute at its old entry.
  The next setup takes the goal's new trampoline for the entry: a module
  brought in later took the execute for a missing entry, and made one more
  trampoline and linked every clause of the predicate again, each time.
- The program product holds these predicates from its next build. Until then
  the setup leaves them out, as it leaves the compile of a mutated predicate
  of facts. A mutated rule is left out too: a rule whose assert needed helpers
  takes a new product, which links them, and a snapshot of a rule whose
  rewrite needs helpers waits for the next build.
- A clause a goal added has no predicate linked for it. An error's stack trace
  names it after the predicate whose chain holds it.

The program is laid out again, as before, when the goal runs on a buffer the
host has replaced, when no goal is running, when a debug session is attached,
when the library adds static code or hook clauses, and when a module's text
defines a name the library makes dynamic: its callers are rewritten.

Measured with the same runtime and library, CPU capped, the query after the
attach takes 0.016 s on the desktop, against 0.32 to 0.45 s. In a page it
takes 0.15 s, against 1.2 to 1.4 s; the first message to an object of a
library takes what it took, and the attach 0.4 s more. The steps measured
add up to about 1 s less.

## Amendment (2026-12-02): code linked while a query runs never calls the query's code

The query's code goes when the query ends (amendment of 2026-10-31), and a
setup links more into it than the `__query__` clause and its helpers. A
static predicate the linked static region does not hold, such as a helper of
a dynamic predicate's new derivation, is linked there for that one query.
The activation's address map names that copy as it names any predicate. A
rule asserted again by a running goal took the helper its earlier variant
took (`TransformClauses`), found it in the map, and its clause called that
copy. The next query laid its own code over those bytes, and the clause ran
another rule's helper, or an invalid opcode.

Code linked while a query runs outlives the query: an asserted clause, a
helper linked for it, a trampoline, a live link, a shadow (ADR-054). None of
it calls an address in the query's code (`LinkedProgram.QueryStart` and
`QueryEnd`).

- A helper of an asserted rule that the map finds in the query's code is
  linked again past it. The buffer's chain table records the copy with the
  compile it came from, and a later query on the buffer that asserts the
  rule again calls that copy: a rule asserted and retracted query after
  query links its helper once per buffer.
- A call site of a clause, a trampoline or a helper whose callee lies in the
  query's code takes such a copy, or the undefined sentinel when there is
  none, which resolves at run time through the map of the query that runs it.
- A live link and a shadow resolve against the map without the query's code:
  a call there links as undefined.

## Amendment (2026-12-03): a goal that loads code runs the program the next query runs

A goal that loads a file links what the file defines into the buffer it runs
on, and the next setup lays the program out again. The goal saw part of what
the load did, and the query after it saw all of it, so the two answered
differently:

- a clause a file gives another module (`M:Head`, ADR-055) never reached the
  goal, whether it added a predicate, redefined one or withdrew one;
- a predicate a module's new load no longer defines stayed callable in the
  goal;
- a name whose meaning in a module the load changed kept its old meaning in
  the code the module had before the load: a name the load made local where
  the module had resolved it elsewhere (an import, a library predicate, a
  builtin a program may redefine), a name it imported, a definition it
  withdrew of a name the module resolves elsewhere now. That code includes
  the rules of the module's dynamic predicates;
- the code running when the load happened, the goal's own body and the
  frames of its callers, went on with the meaning its names had when it was
  linked;
- a predicate the load defined in `user` was reached by the compiled code of
  another module that called the name with nothing linked behind it, which
  the next setup does not link to it.

Code compiled to Tier-1 before the load kept the old meaning in later queries
too. Its record of the predicates it copied named a predicate by the
module's name (`user$p`), and the load named it by the bare name of the
clause head. A lookup that found nothing was not recorded, so a caller
compiled while a name was undefined kept raising the existence error after a
load defined it.

A rule the program asserts compiled with no locals in user's context, so its
calls took the builtin or the library predicate of a name user defines; the
next setup compiled the same clause with user's locals. This held with no
load at all.

The next setup's layout is not a correction of the goal: a goal that loads
code and the query after it answer as the program is.

- What a load gives another module, or takes from it, is linked into the
  goal as the module's own code. A predicate that still has clauses is
  linked from them, and its old entry becomes `execute <new>`, as for a
  reload (amendment of 2026-12-02).
- A static predicate a load removes, from another module or from a module it
  loads again, has its entry turned into `execute` of the undefined
  predicate. The names that lead to the entry stay in the goal's address map
  (a name of the map's base cannot be removed), and the buffer's chain table
  marks the entry and the functor. No resolution of an undefined call takes
  them: not the module's fallback to its imports and the global names, and
  not the compile of a helper from the rewrite caches, which hold the
  predicate until the next setup. A later load of the predicate retargets the
  entry.
- The goal's link of a batch rewrites it with the locals of the whole module,
  as the setup does, and not only the batch's own heads.
- When a load changes the meaning of a name in a module, as above, the
  module's static clauses from earlier loads that name it, as a goal or a
  closure, are linked again with the module's locals and imports, and so is
  the code of each of its dynamic predicates with a rule that names it. A
  name `user` imports changes its meaning in each module without
  `:- module/2` that neither defines nor imports it (ADR-038, fifth
  amendment).
- A goal's `use_module/1,2` loads the module and imports into `user` as a
  file of `user` with the directive does: the code of `user` and of the
  modules without `:- module/2` that names an imported name is linked again,
  and so is the code running at the load. The running query's import map,
  which resolves a goal built at run time, is built again, and the
  meta-call routes it cached go.
- A name a load defines in `user`, where a link of the program left a call
  to it with nothing behind it, changes its meaning in `user`: `user`'s code
  that names it is linked again as above. Another module's compiled code
  does not reach it, in the goal as in the next query: such a module sees
  what `user` imports, not what `user` defines. The bare name stays in the
  goal's address map for a meta-call, which reaches a predicate of `user`
  from anywhere (ADR-056). The load looks for `user`'s callers only of the
  names `user`'s compiled code calls by the bare name, which its compiles
  record.
- A clause asserted into a dynamic predicate compiles in the context the
  setup rewrites the predicate's clauses in: the module that owns it, the one
  that seeded it, or user, with the module's locals as they are. Those are
  the setup's while the module's clauses are the ones it saw, and are taken
  from the clauses again after a load.
- Compiled code goes under the bare name and under the module's name, for
  each predicate a load defines, removes, gives to another module or takes
  from it, for each name a module imports, and for the code linked again
  above. A compile records the names it looked up and found nothing for, and
  its code goes when such a name gets clauses.
- Tier-1 compiles a predicate from the program as the query that runs it saw
  it, and drops a compile when a predicate it copied changed after that. A
  goal that loads code relinks into its own view what the load changed, so
  the view is the program as the next setup lays it out: the view's caches
  of predicates and addresses go, and once every predicate changed since the
  view was built has been linked again in it, its compiles count as current.
  An entry a load removed never promotes, and no compile takes it as a
  callee.

### The code running at the load

A frame keeps the clause it runs and the alternatives it had when its call
began, as the logical update view gives a call of a dynamic predicate. Every
call it makes after the load resolves as the program is then.

The code a frame of the goal can still run after the load is the goal's own
body and the old code of the predicates the load linked again: their entry
now executes the new code, so only a frame or a choice point reaches the old
one. With that code go the helpers it calls and the old clauses of the
dynamic predicates the load linked again. A dynamic predicate's snapshot that
a frame runs gets a copy of its bytecode in the buffer for the patch
(ADR-049, point 17).

A helper is a predicate the compiler made for a clause. Its name starts
with `$shum_` (`$shum_disj_12`, ADR-059's amendment of 2026-12-04), and it is
compiled again from the clauses of the predicate it was made for. Any other
predicate is the program's, with a leading `$` or without one
(`'$lgt_load_files'/2`), and is compiled again from its own clauses; so is
one with the prefix that has clauses of its own. Amended 2026-12-04, as
reported in #316: the load took every name with a leading `$` for a helper
and raised the error below for a program that names its predicates so.

The load patches the call instructions of that code in place, to what the
same clause calls when compiled for the program as it is: the code it linked
again, or, for the goal's body, a compile of the goal in the module's present
context. The two compiles come from the same text and differ only in their
calls, and the instructions they differ in have the same width (`call` and
`call_builtin`, 9 bytes; `execute` and `execute_builtin`, 5;
`deallocate_execute`, and `deallocate` followed by `execute_builtin`, 6). The
patch compares the two compiles and never asks how a call was written: a
call written with its module (`m:foo`) compiles to the same instruction in
both and is left as it is. Where the two compiles differ in anything else,
the load raises an error naming the predicate, so the patch never guesses.

One pair of calls is the same call in two forms. A goal written `m:foo`
compiles to a call of what `foo` names in `m` when `m` is loaded, and to a
call of `':'/2`, which resolves the goal in `m` as it runs, when it is not. A
goal that loads `m` and then calls it by name has the second form in its old
code and the first in the new. The old call is left as it is: it reaches
what the new one names, a predicate or a builtin.

The alignment pairs call with call, so the two compiles must hold the same
calls. A goal the compiler lowers in line, `m:(X = Y)` or `m:true`, is a
call of `':'/2` in one form and no call in the other. Such a goal names a
control construct or an ISO builtin, which no module can define (ADR-059):
what it names does not depend on `m`, and it compiles to the builtin with
`m` loaded or not. The forms that differ are left with the names a module
can define, each of which is a call in both.

Amended 2026-12-05: the load raised the error for these, so
`use_module(m), r(1), m:r(X)` in one goal was refused, and so was the goal
with `m:call(r(X))` or `m:(X = 1)` in it.

Compiled code that a frame runs at the load continues on this bytecode
(ADR-049, point 13).

Tests: `LoadInAGoalTests`. `TheGoalAndTheNextQueryAnswerAsTheProgramIs` runs
each case in the goal and in the next query, with the callers on Tier-0 and
compiled to Tier-1, and on Tier-1 compiled again in the goal after the load.
`LoadInAGoalRunningTests` runs code while the load happens
(the goal's body, a caller that loads, a caller waiting in a call that loads,
imports, adds clauses or adds the facts the caller collects, a module's
caller, a dynamic predicate's rule) on Tier-0 and on Tier-1, and checks each
answer against a cold engine; `LoadInAGoalWasmTests` runs the same cases on
the wasm tier. Its cases that assert
or retract in place of the load, a term built at run time and a predicate
the assert creates included, pass with no change to the engine: ADR-034
keeps compiled code from holding a copy of a predicate an assert can change.
The cases of a predicate the load defines in `user`, called by another
module, run on Tier-0 only (ADR-038, fifth amendment, pending);
`BundleCodeAfterALoadTests` runs them from a bundle entry's text, bytecode
and persisted IL, and `user`'s own callers on Tier-0 and on Tier-1.

## Amendment (2026-12-06): a load whose clauses pass through expansion hooks

A `term_expansion/2` or `goal_expansion/2` hook runs in a query of its own,
and that query's setup lays the program out as it stands while the file is
being read. A goal that loaded such a file and the query after it answered
differently:

- the layout the hook's query cached held the program without the file, and
  in a goal nothing dropped it when the file's clauses landed. The goal
  answered with the file and every later query answered without it;
- a file's own hooks apply to its clauses once they are committed, after the
  goal has linked them. The goal ran the clauses as they were read, and the
  next query ran them as the hooks left them: a predicate a hook produced
  was undefined in the goal, and one whose clauses a hook replaced was still
  callable there.

Both are the goal's to get right (amendment of 2026-12-03):

- What a load changes drops the cached layout whoever loads, a goal
  included: when the file's clauses land, and again when the file's own
  hooks have rewritten them.
- After a file's own hooks rewrite its clauses, a goal links the file's
  predicates again from the clauses the module has now, as for a reload. A
  predicate the rewrite left without clauses has its entry turned into
  `execute` of the undefined predicate. The module's earlier code that names
  a predicate the rewrite defined is linked again with the module's locals,
  and the compiled code of the rewritten predicates and of that earlier code
  goes.

Tests: the `term_expansion` and `goal_expansion` cases of `LoadInAGoalTests`,
with the hook in an earlier file and in the loaded file itself.

## Amendment (2026-12-07): clauses changed while a call walks them

### A clause between two others

`replace/2` with a clause reference, and the positional assert of
`library(arity_compat)` (`'$assert_at'/2`, ADR-040), put a clause between two
others while a query runs. Both are a removal and an insertion under the
logical update view:

- The new chunk is linked right before the live entry that follows it, behind
  the last link that leads there, retired entries included. Linked from the
  live predecessor, the pending sweep would bypass it.
- Its born generation is the current one: a goal already in the predicate
  does not see it. Under `arity_compat` it may (below).
- A replacement retires the old clause as `retract` does. The reference names
  the new clause from then on.
- A clause at either end goes through `asserta` or `assertz`. A stale chain
  is rebuilt from the store first.
- In the chain's index (ADR-041) the clause takes the place between its two
  neighbours in clause order, in the group of its key, and the snapshot index
  of the chain is dropped. When no place is left between the two, the chain
  is numbered again.
- The chain's table of facts holds its rows in clause order: it is dropped
  too, and the predicate's calls build another.

Tests: `ReplaceClauseTests`, `ArityDatabaseTests`,
`InsertedClauseSelectionTests`.

### Under `arity_compat`, each clause as the call reaches it

Arity/Prolog32 has no logical update view. A call to a dynamic predicate sees
each clause as it is when the call reaches it:

- A clause added at the end after the call began is visited.
- A clause added at the front is not: the call is past it.
- A clause removed before the call reaches it is not visited.
- The next clause is fixed when the call enters one: the next clause that can
  match the call's first argument. A clause added after the call entered the
  last such clause is not visited, nor is one put right after the clause the
  call is in.
- Only the first argument counts. A call bound in another argument leaves
  the choice point its first argument leaves, and goes on to a clause added
  meanwhile after one that could not match it.
- The first argument is told apart by its atom, its integer, its functor,
  or its being a list or a float, and no deeper: `p(1)` and `p(2)` are one,
  and so are `2.5` and `3.5`.

What Arity/Prolog32 prints for each case:

| Program | Prints |
|---|---|
| `p(1).` and `p(X), write(X), X < 3, Y is X+1, assertz(p(Y)), fail` | `1` |
| `q(a,1). q(b,1).` and `q(a,X), write(X), X < 3, Y is X+1, assertz(q(a,Y)), fail` | `1` |
| `r(1). r(2). r(3).` and `retract(r(X)), write(X), X == 1, assertz(r(4)), fail` | `1 2 3 4` |
| `c(1). c(2).` and `clause(c(X), true), write(X), X < 3, Y is X+1, assertz(c(Y)), fail` | `1 2 2 3 3` |
| `o(1,a). o(1,b).` and `o(X,a), write(X), X < 3, Y is X+1, assertz(o(Y,a)), fail` | `1 2` |
| `s(a,x,1). s(a,y,1).` and `s(a,x,N), write(N), N < 3, M is N+1, assertz(s(a,x,M)), fail` | `1 2` |
| `h(p(1),1). h(p(2),2).` and `h(p(1),X), write(X), X < 4, assertz(h(p(1),4)), fail` | `1 4` |
| `g(1,a). g(1,b). g(9,c) :- true.` and `g(X,a), write(X), X < 3, Y is X+1, assertz(g(Y,a)), fail` | `1 2` |
| `e(a,1). e(1.5,2).` and `e(a,X), write(X), X < 4, assertz(e(a,4)), fail` | `1` |
| `f(a,1). f(2.5,2). f(3.5,3).` and `f(2.5,X), write(X), X < 4, assertz(f(2.5,4)), fail` | `2 4` |

Under the `arity_compat` flag the engine does the same, for every dynamic
predicate of the activation, the engine libraries' included. Without the flag
nothing changes.

- **The view.** An activation under the flag holds `CurrentViewGen` at the
  largest 60-bit value, from its setup and at every `enter_dynamic`;
  `set_prolog_flag` sets it when the flag changes. A live clause dies at
  `long.MaxValue` and a retracted one at the generation of its retract, so
  `check_visible` passes every live clause, whenever it was added, and no
  retracted one. `check_visible` itself does not change, and choice points
  carry the value as they carry any view.
- **The chain.** The chain and the selection by the first argument (ADR-041)
  already fix the next entry when a call enters one, and the patches of `assertz`, `retract` and a clause put between two others
  reach the code the call walks. With the view above they follow the rule. A
  clause put between two others, by `replace/2` or the positional assert, is
  seen by a call that has not reached the clause before it.
- **A clause removed when the call tries it next.** Its entry stays linked
  and leads to the clauses after it, one added later included.
  Arity/Prolog32 stops such a call with an error.
- **What the compiled code indexes.** The IL snapshot of ADR-023, the wasm
  module of ADR-054 and the snapshot index of ADR-041 index every argument
  calls bind, and switch again inside a group of clauses. A call bound in
  its second argument would then leave no choice point where the rule above
  leaves one. Under the flag they are compiled to index the first argument
  alone, with no switch inside a group, so a call leaves the choice points
  the chain leaves; a bundle linked under the flag bakes its snapshots so.
  When the flag changes, the snapshots compiled for the other value leave
  new calls, as after a change to the predicate, and an index built for the
  other value is retired where a call would enter it. The index of compiled
  code puts a clause whose first argument is a float among the candidates
  of every call, which the chain does not (ADR-041): under the flag a
  predicate with such a clause has no snapshot and no index, and the chain
  and the fact tables answer its calls.
- **Not followed.** Arity/Prolog32 holds an integer past its range as a
  float, unifies `1` with `1.0`, and tells two strings apart as first
  arguments. Here an integer is keyed by its value at any size, `1` and
  `1.0` do not unify, and a string is a list (ADR-047), keyed as one.
- **Code that does not follow the chain.** The snapshot index of ADR-041, the
  IL snapshot of ADR-023 and the wasm module of ADR-054 keep, for a call
  already in them, the clauses the call began with. Under the flag a change
  to a predicate moves the choice points of the calls in that code onto the
  live chain, each at the entry of the clause it would try next, or the first
  entry still linked after it. The move is the retargeting of ADR-049 (points
  14 and 16): the cursor or address of a choice point names a clause of the
  code it was compiled from, and the clause names its entry in the chain. A snapshot compiled in parts, past
  the limits of one method, is moved as one compiled in one method: a choice
  point of a part names the part and a cursor of its own, read as the cursor
  of the whole, and the one at the end of a part names the first clause of the
  next part. An IL snapshot a bundle brings was
  compiled when the program was linked, from the bytecode the bundle may not
  keep: the bundle keeps, for each choice point of the snapshot's own, the
  place of the clause it tries next, and the store's clauses at load are the
  ones it was compiled from. The next clause is the next one
  that can match the first argument as the call had it, not as it is bound
  now. An index retired while a call is in it is moved as the current one. A
  new call already leaves that code once the predicate changes (the
  snapshot's guard, ADR-023; `Outside`, ADR-041).
- **Fact tables.** A fact table (ADR-041) answers a call by its keys on
  any argument, and knows nothing of the rule above. Under the flag:
  - Whether the call leaves a choice point is the chain's answer: one stays
    when a later clause can match the call's first argument, also when the
    table has no other row for the call. The clause is asked for before the
    row is unified, with the first argument as the call has it.
  - The choice point is a cursor over the rows that keeps that clause. While
    the predicate does not change, a retry takes the row the table looked
    ahead to, and fails at once with none.
  - A change to the predicate moves the cursor's choice point onto the
    chain at the clause it had fixed, as it moves a call in a snapshot.
  - A table with a clause that has a body leaves the choice point on the
    chain, at that clause, from the start.
  - No module reads a table: the image's directory is withheld from the
    modules of an activation under the flag. A predicate keeps the snapshot
    of ADR-054, and until it has one its calls leave for the host's table.
- **The floor.** A change does not walk the whole stack. For each predicate
  the engine keeps the lowest stack position where a call into the snapshot
  index, the IL snapshot or a fact table may have left a choice point: an
  entry into that code lowers it to the top of the stack, and a walk raises it to the lowest
  choice point that stays there. With no call in that code a change walks
  nothing. A wasm module calls another without passing through C#, so for a
  predicate with a module the walk goes over the whole stack. A bundle's IL
  snapshot bound at load runs with no guard, so its predicate's floor starts
  at the bottom of the stack: the first change walks the whole stack once,
  and no call enters that code after it.
- **Builtins.** `retract/1`, `clause/2` and `clause/3` walk the live list,
  and the clause they go on at is the one after the clause they gave,
  whatever its arguments: Arity's do not look at the first argument, as a
  call does. So a choice point stays while the predicate has a later clause,
  a retry searches from that clause on and reaches what was added meanwhile,
  and after the last clause the walk has ended (`retract(q(a, X))` in a loop
  that adds `q(a, Y)` goes on while a clause of another key stands after the
  one taken). `retract/1` reads the end of its window from the live list at
  each step and does not copy the list when a clause in it is removed. The
  clause part of `recorded/3` and `recorded_tro/3` (ADR-040) goes through
  `clause/3`.
- **Unlinking** keeps its rule: a choice point on the chain keeps the entries
  of its predicate linked (addendum on unlinking dead entries).

Cost: an OR at each `enter_dynamic`, a test of the mode at each entry into
the snapshot index or the IL snapshot and at each call a fact table answers,
the choice point the first argument asks for where the table alone would
leave none, the choice point of a `retract/1` or `clause/2` with a key where
a later clause of another key stands, and on each change of a predicate with
a call in that code a walk of the choice points above the floor. A bundle's
snapshot costs nothing at a call, and a copy of the list of its clauses at
load. Without the flag a change costs a test of the flag. A goal such as
`p(X), assertz(p(Y)), fail` does not end under the flag when every answer
adds a clause ahead of the call, as in Arity/Prolog32.

Tests: `ArityImmediateViewTests`, `ArityImmediateViewIndexTests`,
`ArityImmediateViewWasmTests`.

## Amendment (2026-12): clause selection, what a load in a goal leaves

For a program that runs as one long goal and loads its files from it. It
continues the amendments of 2026-12-02 and 2026-12-03.

### A static predicate a load turns dynamic

A source can declare dynamic a predicate an earlier load defined with static
clauses. The goal that made the load sees it dynamic at once:

- A consult adds clauses: the static ones become the predicate's first
  dynamic clauses, and the source's own follow them. A reconsult, and the
  reload of a module, abolish them as before.
- When the trampoline is made in the buffer of a running goal, the entry of
  the static code becomes `execute <trampoline>`, so code linked before the
  load reaches the dynamic predicate through it. Only the predicate's own
  code is redirected: in `user`, the module's local of the name. An address
  the name shares with an import or a library's alias stays.
- The compiled code of the static predicate, and code that copied its
  clauses in, leave new calls.

### The goal keeps the buffer it runs on

A load made by a goal that owns the buffer marks the layout stale (the
dynamic link is dropped) and leaves the buffer, and its chain table, with
the host. The goal still owns it: its asserts and retracts stay in place
and its chains get their index (ADR-041).

A setup of a query nested in the goal, an expansion hook's, lays the program
out in a buffer of its own. From then on the goal runs on a replaced buffer.

### The next query keeps what the goal linked

A goal that loads code links what the load changes and runs the program as
the next query runs it. Laying the program out again at the next setup makes
the same program at the cost of the whole program, so a load leaves the
program linked. Built so far:

- **The load links again what depends on the change.** A clause depends on
  another predicate through the meaning of a name it calls, and through
  what its compile took from that predicate: the body of a control wrapper
  it unfolded (`MetaWrapperUnfold`) and the meta-argument template it read
  (`MetaArgLookups`). Each compile records those, and a load that changes a
  recorded predicate compiles its recorders again. A frame that runs a
  recorder at the load keeps the copy it runs.
- **The next setup adopts the goal's loads** (`AdoptLoads`), all at once:
  the code where the loads put it, their entries in the address maps, and
  the switch tables past a gap that leaves a later in-place layout room. It
  lays nothing out and compiles the query's own code. Every query on the
  buffer reads the host's address maps under its own entries. With no query
  open on the buffer the maps in use take the loads' entries, at the cost
  of what was loaded. A query still open reads those maps and has no slots
  for the new tables: it keeps them, and the host takes a copy with the
  entries. The same holds for a predicate a goal made with assert, which
  joins the maps at that setup. The locals the
  query's rewrite reads follow the loads, from each module's index of
  heads. The caches only a layout reads stay as they were; the derivation
  of the program is marked stale, and the next build of the compiled
  program transforms the changed modules again and lays out both links.
- **What is adopted**:
  - A load that gives static predicates clauses, new or added to, and links
    again the callers of a name it makes local.
  - A module loaded again, with predicates changed or withdrawn. The entry
    of a withdrawn predicate leads to the undefined predicate, and the
    adoption takes it out of the predicates by address, so no tier compiles
    it for the code around it.
  - A module whose exports user imports. The goal links the import into its
    buffer, and the mark of the import waits with the load's.
  - The imports a file declares, and the files it loads for them: a load
    inside a deferred one waits with it, and the setup adopts them once the
    outermost has ended.
  - Clauses a file gives another module, or takes from it (ADR-055).
  - A reconsult: the goal links the new version of a static predicate behind
    its entry, as it does for a module loaded again, and a predicate that
    stays dynamic loses its clauses in the goal's chain, in place.
  - A predicate with static clauses that the load declares dynamic: of
    user, of a module loaded again, or of a module a file is loaded into
    (its static clauses become its first clauses there too). The goal's
    trampoline joins the layout, and what a tier finds at the entry of the
    static code is the dynamic predicate.
  - A load that compiles the view of a dynamic predicate again.

  A predicate that leaves the static program at an adopted load, withdrawn
  or declared dynamic, leaves the static heads of the derivation the
  adoption keeps: the snapshot of a dynamic predicate starts with the source
  clauses a module has for it, and those were the earlier load's.

  The static region's link lists the calls it left unresolved, by place, and
  what defines a callee later writes its address at each: an adoption, a
  goal's trampoline. A predicate a
  load replaced, withdrew or turned dynamic has no call at its places any
  more: its entry is a jump, and the bytes of a replaced version are free
  for other code. The host keeps the ranges that left until the region is
  laid out again, and nothing is written at a listed place inside one.

  The same holds for the calls a setup records, by place, to turn into
  direct calls of compiled code once their callee is compiled. A load keeps
  that record as a walk of the whole program builds it: the calls of the
  code it replaced, withdrew or turned dynamic leave the record, and the
  calls of the code it linked are classified and enter it. The goal that
  loads runs with the record a later query would build, and the setup after
  the load walks nothing. A buffer that grows keeps the record, since the
  code is at the same places. A walk reads a predicate's calls at the
  address of its code: the entry of a predicate loaded again is a jump to
  its version and holds none of them, and a version a load replaced is no
  longer among the program's predicates by address.
- **A load costs what it loads, and a query what it asks.** What the engine
  keeps about the whole program is brought up to date where a load changes
  it, and is not read again from the program by the load or by the query
  after it:
  - The set of the heads the static clauses define records what each module
    gave it. A load that edits a module takes that module's part back and
    reads its clauses again.
  - The map a goal built at run time resolves imports through is kept while
    the import tables stand. A load that imports adds its entries to it; a
    module that sees every import of `user` has it built again.
  - The goal that loads a module is given the addresses of the names `user`
    imports from that module.
  - The code a goal still runs is found from the words of its control
    state, each looked up by its address among the versions of the buffer,
    which are kept in address order.
  - Whether a name has static clauses, asked when a goal asserts its first
    clause, is answered from the clauses by head.
  - The publics of every module are checked for uniqueness at the first
    setup after a change of the modules' declarations (ADR-008), and the
    entries a query's address map takes for compiled predicates are written
    again from the last walk while the compiled code and the program stand.
- **What is not**, and lays the program out at the next setup: a library
  that comes from a bundle, meta-predicate declarations, expansion hooks,
  attached libraries; what a goal changes
  outside a load, after one (an import into user); a withdrawn predicate
  that a load of a goal had put at its entry;
  a load after which a module's cached transform would resolve a name
  differently (`ModuleTransformsStillResolve`: a public a module took for
  its own); a load an exception left, a setup during a load, and any other
  stale mark before the next setup. A refusal marks what has not been
  compared with a cold engine.

- **A load the host asks for runs as a goal.** `ConsultFile`,
  `ConsultString` and their reconsult forms, called once the program is
  linked, run the load in an activation on the host's buffer
  (`'$host_load'`): the load links what it changes there, the goals of the
  file run in that activation, and the next setup adopts it, as it adopts
  the load of `consult/1`. The host gets what the load threw as the load
  threw it, and a goal of the file that halts leaves its code. Before the
  first query, after a change that lays the program out, with a load in
  progress, with a query open, from inside a running goal and under a debug
  session, the load marks the program stale and the next setup lays it out.

The layout stays the reference: every test compares what a load leaves, in
the goal and in the queries after it, with a cold engine, on Tier-0, Tier-1
and the wasm tier. An adopted load leaves the product and the layout as
they were at the first query after the goal.

Not built:

- Adopting the loads left out above.
- A compaction that moves the blocks still reached and patches the
  addresses that name them, where it now lays the program out again. It
  needs each tier's hold on an address settled: a Tier-1 delegate, the wasm
  tier's copy of the code, debug information.

### A release pass waits for the dropped code to grow

Code dropped from a buffer is released once no activation on the buffer
reaches it. A pass keeps what a running clause's continuation reaches, and
what any raw word of the control stack could name, and it reads every word
of every activation's control stack. In a live choice point's frame it
reads the continuation, the alternative and the saved arguments only: the
frame's other control words are heap tops, trail tops, a view and frame
pointers, and the heap tops of the choice point a retract holds move
through the addresses of the code in step with the clauses a queue drops.
What is kept keeps the dropped code
its own addresses name, with one exception: a clause's link to the next
clause of its chain counts only when the word names the clause's first
instruction, which is where a choice point resumes. A word into the body is
a continuation, and a continuation never runs the link. Without the
exception one saved heap top that read as an address inside a dead clause
kept every clause that followed it in a queue, for as long as the goal ran.
A pass at every drop was quadratic for
a goal that retracts many clauses, and for a recursion that retracts once
per level. A pass runs when the dropped code is twice what the last pass
kept and at least the control words it read over eight, and when an
activation leaves the buffer at the end of its query. The cost: under a deep
stack, the bytes of retracted clauses wait longer to be reused.

Tests: `StaticTurnedDynamicTests`, `DynamicChainSnapshotTests`,
`LoadInAGoalTests`, `LoadInAGoalAdoptionTests`, `LoadInAGoalWasmTests`,
`LoadInAGoalCostTests`, `LoadReplacedCallSiteTests`, `LoadCallSiteRecordTests`,
`AdoptedLoadMapsTests`, `StaticHeadSetTests`, `RuntimeImportMapTests`,
`RunningCodeLookupTests`, `VersionsByAddressTests`, `PublicUniquenessCheckTests`,
`CompiledCodeMarkerTests`, `HostLoadTests`, `DroppedCodeTests`,
`EngineCodeAtomTests`, `RetractUnderADeepStackTests`.

## Amendment (2026-12): the order of a file's directives

A load reads a file in order, and a goal directive is part of that order: it
sees the program the text above it leaves, and what it changes applies to the
text below it.

- **A stop.** A goal directive (a directive that is no declaration, ISO
  7.4.2) stops the reading, and so does the condition of an `:- if` or
  `:- elif` that only a goal answers. The text read since the previous stop
  commits as a segment, as a load commits a file; the goal runs; the reading
  goes on with the next term. A stop with nothing read since the previous one
  commits nothing, and a file's first segment commits at its end, empty or
  not.
- **What a goal sees.** The clauses above it, none below: a call to a
  predicate the file defines further down raises the existence error. An
  operator, a flag, a library directory or an expansion hook the goal sets
  applies to the text below it.
- **One predicate across stops.** Clauses on both sides of a stop are one
  predicate. The next segment's commit gives it a new version with all of
  them, so the static code stays immutable, and the stop does not break its
  contiguity. A clause a goal asserts takes its place in the text:
  `d(1). :- assertz(d(x)). d(2).` gives `d(1)`, `d(x)`, `d(2)`, and a file a
  goal loads gives its clauses where the goal stands. A tabled predicate
  keeps one driver, and the tables a goal filled from part of its clauses go
  when the rest arrives.
- **A later segment of a module** adds to what the module's first segment
  committed: its clauses and its imports, and an export it defines comes
  into user as the first segment's exports did. The module-local names
  cover the clauses of every segment. A `:- module/2` below other text
  leaves that text where it was loaded; the first commit under the module
  replaces the module's previous load.
- **Loading a file again** (`reconsult/1`, a module loaded again):
  - In a file without `:- module/2`, a predicate is replaced at its first
    mention in the text: its first clause, or its `dynamic` declaration. A
    goal above that point sees the previous definition. A predicate the new
    text does not mention stays.
  - A module loaded again starts without its previous load: it goes at the
    first commit under the module.
  - The clauses the file gave a multifile predicate, or another module,
    go at its first commit.
  - A predicate only an assert made dynamic, which no file declares dynamic,
    is the file's to define: after a reconsult that defines it, it is static.
    Inside a goal, only a predicate that stays dynamic loses its clauses in
    the goal's chain in place; one that stops being dynamic is abolished.
- **An assert before the first mention** is an assert before the load:
  `consult/1` keeps it and adds the file's clauses after it, a load that
  replaces drops it.
- **Conditions.** A condition in the forms the evaluator answers without
  running the program (the user guide lists them) is answered the same way
  by a load and by file-at-a-time compilation. Any other a load runs once as
  a goal, on what is committed above it; one that raises is reported and
  taken as false.
  File-at-a-time compilation reports it and takes it as false, and its
  warning says that compiling with `--consult` runs it.
- **What stays.** `initialization/1` goals run once the file is loaded, in
  order. Clauses apart with no `discontiguous` declaration are refused; the
  segments committed before the refused clause stay loaded, and their goals
  have run. Under `arity_compat` a goal directive is skipped with a warning,
  a condition is answered by the evaluator alone, and only clauses are
  mentions.
- **Cost.** One commit for each stop with text read since the previous one:
  goal directives at the top of a file, or one after another, cost nothing
  more. A load in a goal stays deferred across its stops, and the next setup
  adopts it once; a stop the file ends on leaves nothing to adopt. After a
  stop the reading is again the start of a load: promotions suspended, the
  merged view of precompiled code dropped, and a segment that only adds
  clauses extends the index of clauses and the sets of heads.

Tests: `DirectiveOrderTests`;
`CompiledInitializationTests.AConditionOnlyAGoalAnswers_RunsInTheConsult_AndIsFalseInTheCompile`;
`PredicatePropertyConditionTests.APropertyOnlyAGoalAnswers_RunsInTheConsult_AndIsFalseInTheCompile`;
`BundleFlagDirectivesTests`;
`LoadInAGoalAdoptionTests.AQueryADirectiveStartsFromTheHost_AdoptsTheLoad`.

## Amendment (2026-12-30): under arity_compat a retry of recorded/3 reads the chain as it is

The mode's view of a dynamic predicate is each clause as it is when the call
reaches it. The recorded database had the other view: the first retry of
`recorded/3` copied the rest of the chain, and no choice point was left when
no later record matched yet. A loop that reads a record, records what
follows from it under the same key and fails, which is how a program of the
dialect keeps a work list, stopped after its first round.

Under the mode a retry goes to the record after the one it gave, in the chain
as it is then, and `recorded/3` always leaves its choice point. An erased
record leads to the one that followed it when it was erased; erased as the
last of its chain it leads nowhere, whatever is recorded later. Without the
mode nothing changes.

Tests: `ArityRecordedLoopTests`.

## Quick reference

| Decision | See |
|----------|-----|
| Single-threaded engine, global tables | ADR-001 |
| Bytecode encoding (opcode sizes, operands) | ADR-006 |
| First-argument indexing | ADR-007 |
| Module visibility (static vs dynamic) | ADR-008 |
| Embedding API (`Query` / `QueryAll`) | ADR-010 |
