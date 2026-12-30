# ADR-054: Dynamic Predicates in the wasm Tier (shadow snapshot + retire-on-mutation)

## Status

Accepted (2026-09-26). Extends [ADR-023](023-dynamic-predicates-in-il.md) to
the wasm backend of [ADR-050](050-wasm-tier1-backend.md). Amended 2026-11-22:
a bundle carries the snapshots of its dynamic predicates, and a host installs
one at the predicate's first call. Amended 2026-11-25: a snapshot is compiled
in the background, and a large one is not compiled.

## Context

The wasm tier compiles static predicates only. A `:- dynamic` predicate's
bytecode opens with `enter_dynamic` and is patched in place by every
`assert`/`retract` (ADR-015), so a module compiled from it would go stale;
the compiler has no lowering for that opcode and the promotion store marks
the predicate unpromotable. Every call to one from a promoted caller is a
foreign exit: the chain closes, the interpreter runs the callee, a fresh
chain reopens for the continuation.

That is the largest thing left in clp(Z) on the tier. `clpz_neq/2` is
declared dynamic and has source clauses generated at load; it is never
mutated afterwards. On queens24 x2 it is 2,760 of 2,904 foreign exits, 95%,
and `#wasmexits` prices a dynamic call from the module at 18 to 23 us
against 2 to 6 on Tier-0 (`docs/benchmarks/wasm-split-spike.md`). Every
library that declares a predicate dynamic for `goal_expansion` or
`multifile` convenience and then only reads it has the same shape.

The IL tier solved this in ADR-023: a dynamic predicate is compiled as a
static-style SNAPSHOT of its visible clauses, guarded by a mutation stamp,
evicted by `InvalidateDynamicCache` on every mutation, and pinned to Tier-0
after too many evictions. IL needs no bytecode of the snapshot: the delegate
is the whole implementation.

A wasm module is not. A chain can leave the module at any guard (a deopt),
and the interpreter continues at the deopt's pc in the live program. A
snapshot compiled to wasm therefore needs its bytecode LINKED at a real
address, or every deopt inside it lands nowhere.

## Decision

A dynamic predicate promotes to the wasm tier as a snapshot, the way ADR-023
promotes it to IL, with two additions: the snapshot's bytecode is linked
into the persistent program as a SHADOW region, so the interpreter can run
it, and a mutation RETIRES the member rather than evicting it, so the call
in flight can finish in it.

1. **Candidate.** `WasmPromotionStore.RecordDispatch` receives the live
   `enter_dynamic` predicate and the running activation (the dispatcher
   adapter hands both over). When its bytecode opens with `enter_dynamic`
   and the host can retire a snapshot (it wires `ShadowRetired` and
   `StaleEvicted`, as the browser and the test harness do), the store asks
   the engine for a shadow snapshot instead of compiling the chain. No
   visible clause is a retry, as in ADR-023, and so is ADR-023's churn pin,
   shared with the IL store (`DynamicChurnPinned`). A host that wires
   neither keeps the old behaviour: the compiler refuses the chain.
2. **The clauses.** The query setup compiles a dynamic predicate's chain
   from two sources, the module's clauses first and the dynamic store's
   after them, and `BuildDynamicSnapshot` read the store only. The two
   disagreed for `clpz_neq/2`: its 18 clauses, produced by a
   `term_expansion` hook of clp(Z)'s own file, were left among the module's
   clauses by the consult's re-expansion pass, where the chain ran them but
   `retract/1` and a module-qualified `clause/2` never saw them. That pass
   now stores them in the dynamic store like any other clause of a dynamic
   predicate (`ExpandedDynamicClausesTests`). The snapshot still reads both
   sources, the chain's own order, so it is the chain whatever the consult
   does. A mutation leaves those sources stale until the next setup, so a
   functor mutated since then gets no snapshot until it runs.
3. **Shadow region.** `PrologEngine.BuildShadowSnapshot` takes that
   snapshot, links it alone,
   `Linker.Link([clone], loadOffset: end of the code space, externalSymbols:
   the running address map)`, and appends the bytes with
   `Activation.AppendCode`, the path a mid-query `assertz` uses. Its switch
   tables take the same slots in the list of every open query and of every
   later one. A module steps aside to an address, whoever called it, so the
   region is linked only while every open query runs on the same program: with
   one open since before a load, the predicate stays on Tier-0 for the query
   that asks, and a later one asks again. The clone carries a functor of its own
   (`$snapshot$name/arity`), so a call inside it to the predicate itself
   links to the live `enter_dynamic` chain and not to the shadow: after a
   deopt, a recursive call from the shadow's bytecode reaches the predicate
   as it is then. No name maps to the shadow's address. The snapshot handed
   to the wasm compiler keeps the predicate's own functor, which is what the
   member is installed under, and the shadow's address is its bias.
4. **Install.** The member is a module of its own, never part of a batch,
   and no other module bakes a direct jump to it: every call to it goes
   through its entry row, but its own last call to itself, a jump the
   engine guards as on the IL tier (ADR-023, amendment of 2026-12). The
   store keeps it apart from the relink bookkeeping (`ReconcileWithLink`
   never sees it); the translation of a build pc leaves a shadow address as
   it is, since a shadow never moves.
5. **Retire on mutation.** `PrologEngine.InvalidateIlForFunctor`, which
   every mutation reaches, evicts the IL store's delegate and then tells the
   wasm store, which RETIRES the member (`WasmModuleRegistry.Retire`): its
   entry row and call markers are cleared, so a new call from a module or
   from the interpreter goes to the `enter_dynamic` chain, and its resume
   rows stay, so a choice point or a continuation inside the old module
   still lands there. The next promotion waits for the threshold again.
6. **The call in flight.** A call that began before the mutation finishes
   on the clauses it began with, which is the logical update view. Inside a
   chain its resumes resolve through the rows the retirement kept. From the
   interpreter, a resume marker needs a delegate for its functor, and the
   IL store's is gone: `EvictDelegate` now keeps the evicted delegate for
   RESUMES only (`ITier1Dispatcher.ResolveRetiredResume`), which the
   interpreter asks for when a marker's cursor is past the entry and no
   delegate is bound. A fresh call never takes it. Before this, that case
   threw ("a Tier-1 promotion must have unwired itself mid-query").
7. **Code space rebuilt.** A consult or an abolish builds the persistent
   program again, and the shadow regions go with the old buffer: at that
   point every snapshot, retired ones included, is evicted from the world
   (its rows cleared) and promotes again on demand. That eviction does not
   count toward the churn pin.

## Consequences

- A `:- dynamic` predicate with source clauses runs in the wasm tier between
  mutations, in-module, reached through its entry row like any member: the
  foreign exit and the two chain boundaries it cost are gone.
- A shadow costs its bytecode once per promotion, appended and never
  reclaimed until the code space is rebuilt; a mutation costs a retirement
  and, on demand, a re-promotion; the churn pin bounds how often that
  repeats.
- A retired module's resume rows stay until the next rebuild, so the calls
  running in it can finish; they are unreachable once those calls end.
- The interpreter's resume path gains one fallback, taken only where it
  used to throw; it also covers an IL delegate evicted under an open
  continuation.
- The IL tier promotes a module's dynamic predicates too, under ADR-023's
  rules, since it reads the same snapshot.

## Tests

`DynamicShadowTests`, every answer checked against Tier-0: the snapshot is
promoted; a mutation reaches the next call; the call in flight finishes on
the clauses it began with; a call that starts after the mutation sees it,
from inside the snapshot's own recursion; a deopt continues in the shadow's
bytecode, and a recursive call from there reaches the live predicate; a
mutation-heavy predicate is pinned; a rebuilt code space evicts the
snapshot and the next call promotes it again; and, with the diagnostic
counters, a promoted caller reaches the snapshot with no foreign exit
where a host that cannot retire leaves on every call. A predicate declared
dynamic in a module promotes and sees an assert and a retract of its source
clauses, on the wasm tier (`DynamicShadowTests`) and on IL
(`DynamicIlPromotionTests`). Three of these fail
when their fix is undone: without the retired resume the in-flight call
throws, with a baked self-jump the new call misses the new clause, and a
shadow linked under the predicate's own functor breaks the recursion after
a deopt. The staleness guard of point 2 turns no test red: neither tier
promotes a predicate again inside the query that mutated it. It stays,
because a snapshot of stale sources would be a silent wrong answer.

## Out of scope

Dynamic predicates with no source clauses (runtime-assert-only) stay
Tier-0, as in ADR-023. Reclaiming retired shadow regions is the dead-region
reuse question ADR-015's layout already carries, unchanged here.

## Amendment (2026-11-22): a bundle carries its snapshots

The IL tier's bake of a bundle compiles each dynamic predicate that has
clauses as its snapshot, and a process that loads the bundle runs the
predicate from that snapshot at its first call (ADR-023, priming). This
backend baked the static predicates only. A dynamic predicate of a library
started on the interpreter in every process, and was compiled there once it
had been called enough.

The bake now compiles the snapshot of each dynamic predicate the bundle gives
clauses to, as the tier would promote it, into a module of its own
(`WasmBundleTier.BakeLoaded`). It is a module of its own for the reason every
snapshot is one: it is retired alone. The module names the helpers of the
predicate's rules as every process does (the amendment of the same date to
[ADR-050](050-wasm-tier1-backend.md)), and carries a digest of the clauses it
was compiled from (`PrologEngine.DynamicClauseDigest`): each clause's term up
to a renaming of variables and its place in its file, in order.

A host does not install that module when the bundle loads. A snapshot runs
over a shadow region, and a shadow region is linked into a goal's code. The
host holds the module (`WasmPromotionStore.HoldBakedSnapshot`) and at the
predicate's first call links the shadow as it does for a promotion, resolves
the module against it and installs it. Nothing is compiled. When the code
space is built again the shadow goes, as point 7 says, and the first call
after that installs the module again over a new one.

The snapshot stands for the predicate only while its clauses are the ones it
was compiled from, which the IL tier decides by counting them. Here the
digest decides, checked before the first install and again after each
rebuild of the code space. The predicate's code under those clauses is
compared too, by its length and call sites, as every member of a baked
module is. A predicate another bundle also gave clauses to, or the program
asserted into before calling it, fails the check: the module is dropped and
the predicate is promoted the ordinary way, at the threshold. The first
mutation retires the snapshot as it retires any, and drops the module:
after it the predicate is no longer the one that was baked.

`jit_compile(bundles_off)` retires the snapshots running from a bundle and
holds the rest, and `jit_compile(bundles_on)` lets them install again.

Tests: `BakedDynamicSnapshotTests`, with a synthetic library: the snapshot is
baked; it is installed at the first call with a promoter that would throw; a
mutation retires it and the bake is not used again; a consult between two
goals has it installed again; an engine whose clauses are others does not
use it; bundles off and on. `BakedDynamicHelpersTests` covers the helpers.

## Amendment (2026-11-25): a snapshot is compiled in the background

When a dynamic predicate became hot, its snapshot was compiled to
WebAssembly on the engine's thread, inside the goal that called it. For a
table of hundreds of clauses that stopped the goal for seconds.

A host can now give the store a compiler that runs elsewhere
(`WasmPromotionStore.SnapshotCompiler`). The page runs it on a pool thread.
With one:

- the snapshot is taken on the engine's thread and handed to the compiler,
  and the predicate keeps running its bytecode;
- when the module is ready it is held as a bundle's snapshot is, and
  installed at the predicate's next call, over the same bytecode it was
  compiled from;
- if the predicate changes while the module compiles, the module is
  dropped;
- the module does not depend on any address, so after the code space is
  built again it is installed again with no new compile;
- while its snapshot is compiling or waiting, the predicate is not laid out
  again for being hot: its calls are about to leave the bytecode.

Without a compiler (the desktop, the tests) the snapshot is compiled where
the predicate is called, as before.

On the page, with a runtime and its 967 library modules attached and the
goals paced, the query that made a snapshot of a large table went from 2.4 s
to 0.5 s.

Tests: `SnapshotCompiledAsideTests`.

## Amendment (2026-11-25): a large snapshot is not compiled

A browser compiles a function of a WebAssembly module the first time the
function is called, on the thread that calls it. A snapshot is one function,
so the first query to call a large table's snapshot waited while the browser
compiled the whole table. Compiling the module when it is installed only
moves that wait to the install.

- A snapshot with more instructions than
  `WasmPromotionStore.MaxSnapshotInstructions` (3000) is refused, and the
  predicate runs its bytecode. A bundle does not carry one either.
  `jit_compile(status)` lists it with the reason.
- When the code the predicate's clauses already have in the buffer puts its
  snapshot over the limit, it is refused before the snapshot is taken. Each
  clause's code there, less the link and the visibility check the chain adds
  to it, is in the snapshot too. Taking the snapshot of a large table cost a
  query 0.3 to 0.8 s in a page only to see it refused.
- A snapshot refused while it compiled in the background is not taken again
  by the call that finds the refusal.

Measured on the page, with a runtime and its 967 library modules attached,
the goals paced and the processor capped at 99%. The query in which a large
table became hot went from 1.1 s to 0.15 s. The runtime's bundle no
longer carries its large snapshots: the `.tar.gz` of the runtime and the
libraries went from 18.3 MB to 17.5 MB.

Tests: `SnapshotSizeLimitTests`.


## Amendment (2026-12-03): a load does not resume the code it retired

Point 6 holds for a mutation: a call that began before it finishes on the
clauses it began with, and its resumes take the retired code. Code a load
retires, because a name it calls changed meaning or a predicate it copied
changed, is not resumed: the frame continues on Tier-0, in the bytecode the
code was compiled from, which keeps the clause the frame runs and its
alternatives (ADR-049, point 13). For a snapshot that bytecode is its
shadow region, which the load patches as it patches any code a frame runs
(ADR-049, point 17). `ResolveRetiredResume` tells the two retirements apart,
and a load's wins when both retired the code.

## Amendment (2026-12): a module reads the host's fact table

A dynamic predicate has no snapshot while a query mutates it, or when its
snapshot is past the size limit. A call of it left the module for the host:
about 15 us in a browser, against 0.2 us for a call inside a module. The
host answers such a call from a table of the predicate's facts (ADR-041). A
module now reads that table.

1. **What the host publishes.** Its tables of facts, as a directory by
   call marker and a descriptor a table with the addresses of the table's
   arrays (`WasmAbi.FactArity` and on): the cells of the rows, the
   generation each row died at, the rows in clause order, the address of
   each row's chain instruction, and the hashes of each argument the host
   has built: by the whole term, by the functor alone, and by the functor
   and the first argument together (ADR-041, rule 2). For a table with
   a row no module reads (rule 7) also, by row, whether a module reads it
   and its place in clause order, and by argument the rows with no key in
   it. A table has a number no other table of the process has. In a browser the arrays are
   the engine's own, pinned by the image for as long as its tables live. A
   world with a memory of its own takes a copy. The host writes them only
   while no module runs, and a module sees a change at the staging after it.
2. **Rows with terms.** A table with a structure, a list or a float in a row
   has three arrays more, which the host fills when the image is described
   and not before, so a program with no module pays nothing for them: the
   cells of each such row's image, relocated into one array, and by row and
   argument the cell a variable takes (the argument's own, or the root of
   its term in that array) and where the term's block ends. A row is read
   by a module when its terms are of atoms, integers, floats, strings and
   variables: not a rule, not a row with one variable twice, not an integer
   past a cell, not a term deeper than the host hashes
   (`WasmAbi.FactMaxDepth`). Such a row is the host's alone (rule 7), and
   the table's other rows are read. A row whose arguments share a term has
   a term that is no block of its own: its image is copied whole, once, and
   each argument is its part of that copy. A variable in a shared term is
   one variable twice. A variable the row has once is read: an
   argument that is one has no value in the arrays, and inside a term it is
   the cell that names itself. A row with a string is read by a call that
   compares no string: each of its arguments an atom, an integer, or an
   unbound variable that no other argument is. Each variable of such a
   call takes a copy of the row's term, strings and all, and nothing is
   unified with a second term. Under any other call that row is the host's
   too: no module compares a string.
3. **The call.** A call whose callee has no module calls the function of the
   fact module (rule 10) with the callee's marker. The function finds the
   table and takes the rows under the key of the bound argument with the
   fewest. An atom or an integer keys by its cell. A ground structure or
   list keys by its hash, computed as the host computes it; one with a
   variable keys by its functor and its first argument when that is an atom
   or an integer, and by its functor alone when it is not, the choice the
   host makes: a module that asked for a hash the host does not build for
   such a call would wait for it for good. A float keys nothing. No hash is
   asked of an argument once a key has brought the candidates down to a
   row: the host builds none for it either. Of those rows the function
   skips the
   ones dead at the generation the staging gave, and the ones with a term
   that cannot unify with the call's in an argument the call came bound in:
   the comparison is the host's (`FactRowTable.MayMatch`), in a function of
   the fact module. A variable of the row takes any term of the call there.
   The call then returns as a call of a module does.
4. **The bindings.** A variable among the arguments takes the row's cell, or
   a copy of its term's block at the heap top, relocated as a block of an
   image is (ADR-063). An argument bound to a term with variables takes the
   same copy, and the comparing function, asked to bind, gives each of
   those variables its part of the copy. The comparison counts the
   variables a binding would trail, and the room for them is asked before
   any is bound: there is no stepping aside after. A ground term of the
   call copies nothing. A variable of the row binds nothing in the call: a
   variable of the call that meets it takes it, a new variable of the copy.
   One variable of the call in two arguments takes the row's term in the
   first and is unified with the row's term in the second, which is copied
   too when what it took has a variable of the row. No binding of a row's
   copy is trailed: every copy is above the mark the row is unified under.
5. **The rows after the first.** When a second row may match, the function
   pushes a choice point before it unifies the first. It is a choice point
   of the machine: its alternative is the chain instruction of the second
   row's clause and its view is the call's, so the host can retry it along
   the chain with no knowledge of the table, as it does for its own
   (ADR-041, rule 7). After the arguments it saves eight cells more
   (`WasmAbi.FactCursorCells`): the call marker, the table's number, the
   next row, the rows the table had at the call, the arguments the call
   bound, the argument whose key the rows are followed by, and the rows
   after the next one, under the key and among those with no key. A failure
   that finds that choice point the newest goes on from the table: the fact
   module restores the machine as a retry does, unifies the row, and moves
   the choice point to the row after it, or pops it at the last. The rows
   are the ones the call began with: a row added since is past the count
   saved, and a row retracted since died after the view.
6. **When the host goes on instead.** The fact module goes on only where it
   can tell that nothing changed under the call: the directory has a table
   under the marker with the number saved (a table built again has
   another), the choice point saves the table's arity and eight cells, its
   alternative is still the chain instruction of the row saved, and the
   hash the rows are followed by is still built. The host moves the
   alternative on when it retries the choice point itself, so a call the
   host took a row of stays the host's. A restore a module does not make is
   the host's too: one with a woken goal pending, or with an entry of the
   other trail that is no cell put back. So is a row whose terms the heap
   has no room for, or whose bindings the trail has none for. In each case
   the failure returns to the host with nothing moved.
7. **A row no module reads**: a clause with a body, a fact the host
   unifies from its whole head, or a row with a string under a call that
   compares. In a table with one, or with a row that has a variable or a
   string, a call's candidates are taken one at a time in clause
   order, as the host takes them: the rows under the key and the rows with
   no key in that argument, which a row with a variable there is. The
   choice point keeps the call's place among both. Such a row is a candidate by
   its keys alone: an atom or an integer of its head that is another than
   the call's rules it out, and the host tests the rest. A call whose first
   candidate is one is the host's. One met after other rows is where the
   module stops: the choice point rests on that row's chain instruction
   already, so the failure returns to the host, which runs the clause and
   goes on along the chain. A predicate of facts with a rule among them is
   so answered from its facts inside the module, in clause order.
8. **Not taken**, and the call leaves for the host as before: no table; a
   row waiting for its place; a clause with no chain instruction of its
   own; a call whose first candidate is a row no module reads; an
   attributed variable among the arguments, or in a term of them; a string or an integer past a cell in a
   term of the call; a bound argument whose hash the host has not built,
   which the host builds answering that call; no room on the trail for the
   bindings, on the stack for the choice point or on the heap for the row's
   terms.
9. **The snapshot.** A predicate of facts alone whose table a module
   reads every row of has no snapshot compiled, as in Tier-1 IL (ADR-023):
   a call by one key is answered from the table in 0.15 s a million,
   against 0.55 s through a snapshot, which is another module to enter.
   The calls the host answers meanwhile are not counted toward one: those
   before the host builds the table, and the first by an argument whose
   hash it has not built. A table with a row that is the host's alone
   (rule 7) leaves the predicate its snapshot, counted as before, and so
   does a rule among the facts; a snapshot, once installed, is called
   ahead of the table.
10. **One module holds the code.** The functions that read a table are in a
   module of their own, the fact module, which holds no predicate and names
   nothing of an engine: one compile serves every world of a process. A
   world registers it in each thread's function table before any module of
   its own, and the mailbox says where it sits (`WasmAbi.FactsModule`). A
   call site calls its function through the table, wherever a callee has no
   module, with no knowledge of the callee when the caller is compiled. A
   partition whose failure finds a choice point no module pushed hands it
   to the fact module with a tail call, as one module hands control to
   another: the fact module goes on from the table (rule 5) or answers the
   host. A module's own resolver is handed no failure. A module baked into
   a bundle reaches the fact module the same way, so a bundle holds none of
   that code. It has code for each kind of table, none with another's
   tests: of atoms and integers, with terms, and with a row no module
   reads.

   Why it is so, measured. Held in every module, that code was 8 KB of
   each: a program compiled a predicate at a time carried 11 KB a module,
   against 3.4 KB before the tables, and carries 3.9 KB now; the fact
   module is 18 KB, once. The baked modules of the libraries are
   0.16% larger than before the tables, for the call sites. One code for
   the tables of atoms and integers and those with terms cost 5 to 8% on
   the first, and the tests of a table with a row no module reads 3 to 8%
   on a table with terms. A failure handed through the module's own
   resolver first cost 6 to 7% on a call that goes on over its rows.

Measured on the page, the processor capped at 99%, back to back: a table of
200 facts filled by the goal that reads it, the fill included (about 0.2 s
of each figure). A million calls, but for the rows that say 50,000.

| | Tier-0 | The tier |
|---|---|---|
| by one key | 4.4 s | 0.36 s |
| by two keys | 4.6 s | 0.47 s |
| 20 solutions a call, 50,000 calls | 1.6 s | 0.40 s |
| the last of 20 rows, then a cut, 50,000 calls | 0.9 s | 0.41 s |
| a term taken by a variable, by one key | 4.7 s | 0.45 s |
| a term of the call with variables, by one key | 4.8 s | 0.66 s |
| a ground term as the only key | 5.0 s | 0.64 s |
| a term with a variable as the only key, 50,000 calls | 1.6 s | 0.54 s |
| by one key, a rule after the facts | 5.6 s | 0.49 s |
| by one key, rows with a variable after the facts | 4.6 s | 0.46 s |
| a text by one key | 4.1 s | 0.44 s |
| a term two arguments share, by one key | 4.7 s | 0.53 s |
| two texts and a term with a text by one key | 5.0 s | 0.54 s |
| 20 solutions a call and a rule after them, 50,000 calls | 2.4 s | 2.0 s |

About a hundred of those calls leave for the host, the ones before it has
built the table and its hash. With every call leaving for the host the rows
with terms took 15.3 to 15.8 s, a million calls by one key with a rule
after the facts 15.6 s, and 200,000 calls by one key of atoms 3.2 s. In the
last row the rule is a candidate of every call, and the host tries it each
time.

A case that runs for tens of milliseconds does not compare two builds on
the page: the modules are compiled again for each pass, and the time the
browser takes to optimize them changes with any change to their bytes.

The key with the fewest rows is chosen because it was measured: 200,000
calls by two keys, one with 100 rows and one with a single row, take 0.06 s
apart from the fill, and about 0.2 s when the rows of the first bound
argument are followed.

Tests: `FactTableModuleTests`. The tests whose subject is the snapshot of a
predicate of facts turn the tables off.
