# ADR-041: Dynamic-chain clause selection at dispatch (tier-uniform determinism)

## Status

Shipped ([Phase 36](../../history/phase-36-closure.md), 2026-08-01).
Amended 2026-09-11 (the key per entry) and 2026-12-01 (candidates iterated).
Amendment of 2026-12-02 proposed: a quiet predicate's calls go through an
index built over its chain.

Includes live-link coverage: mid-query trampolines register their address in the chain table (TrampolineFids), so the selector serves consult-compiled AND live-linked chains. Measured: Logtalk linear_algebra 27/72 -> 72/72, types 148/149 -> 149/149 (the long-standing determinism edge closed).

## Context

An **unindexed** dynamic predicate compiles to a `try_me_else` /
`retry_me_else` chain. Dispatch pushes a choice point blindly, so a call that
matches any non-last clause reports **non-deterministic** even when no later
clause could possibly match:

```prolog
:- dynamic(t/1).  t(a). t(b). t(c).
?- call_det(t(b), D).   % D = false — GNU/SWI report true
```

Once the predicate crosses `JitIndexProfile.Threshold` and recompiles indexed,
the same call reports det. That makes **observable semantics depend on a
performance knob and on call history** — unacceptable: determinism must be
uniform across Tier-0 WAM and Tier-1 IL (whose ADR-023/031 machinery is
already CP-disciplined) and independent of hotness. This is the dominant
failure of the Logtalk library sweep (lgtunit `deterministic` tests over the
multifile-as-dynamic type-check library).

Raising/lowering the JIT threshold is explicitly rejected as a fix (it
conflates JIT with semantics, and was measured to break nothing less than the
bundle dynamic-seeds path while not even covering Logtalk's live-link chains,
which bypass the JIT profile).

## Decision

Select candidate clauses **at dispatch time, in the Tier-0 chain machinery
itself**, keyed by the call's first argument — uniformly for cold, hot,
live-linked and mid-query-consulted chains:

1. **Per-entry first-arg key.** Every chain entry record in the per-engine
   `DynChainTable` gains the clause's first-argument key, known at clause
   compile time: `Atom(id)` / `Int(v)` / `Struct(fid)` / `List` / `Var`
   (catch-all). The key rides the SAME registration/mutation paths the table
   already maintains (append / prepend / retract / in-place extend), so it
   stays correct under every mutation the chunk-155/156 machinery supports.

2. **Selection in `enter_dynamic`.** At the trampoline, dereference the
   call's first argument:
   - argument **unbound**, or predicate arity 0 → no selection (chain runs
     exactly as today);
   - bound → candidates are entries whose key equals the call key or is
     `Var`;
   - **0 candidates** → fail immediately (no chain walk, no CP);
   - **exactly 1 candidate** → jump straight to that entry's clause code
     (past its `try_me_else`, landing on `check_visible`, which still
     enforces the logical update view — a dead clause then fails the call,
     which is correct because nothing else could match) — **no choice point
     is created**;
   - **2+ candidates** → the selection declines and the chain runs from its head unchanged (the CP
     is semantically justified: another clause may match). A later
     refinement may add last-candidate-as-trust.

The lookup is keyed by the chain-head address the trampoline's `execute`
targets (the trampoline carries no functor id), via a per-engine map
maintained alongside `DynChainTable`.

The functor of a trampoline address comes from the address map of the setup
that linked the running program, then from the activation's own chain table,
where a trampoline materialised mid-query is recorded. Never from the
engine's current map: a query nested in this one (a directive of a file it
consults) links a program of its own and replaces that map, and there the
same address can be another predicate's trampoline.

## Consequences

- `call_det`/`deterministic` answers become a property of the program, not
  of temperature: the two-line repro reports det on the FIRST call, matching
  GNU/SWI, and keeps reporting det at every tier and hotness.
- Logtalk's live-link chains get the same discipline (same table, same
  dispatch), which the JIT-threshold approach could never reach.
- Compiled shapes do not change: no new opcodes, no bundle-format impact,
  the dynamic-seeds path untouched.
- Cost: one deref + one small table lookup per dynamic dispatch of a
  bound-first-arg call.
- The JIT indexed compile remains purely a performance upgrade (O(1)
  dispatch), as it always should have been.

## Amendment (2026-09-11): the key really is per entry now

As shipped, the selection did NOT do what point 1 above says. The key was
re-derived from the clause's AST on every dispatch — interning the head atom
per clause, per call — and the candidates were found by walking every entry.
The original cost note excused that as "the same order the chain walk itself
would pay", which does not hold: the walk stops at its first match, while the
selection must see every entry to prove there is no SECOND candidate. So it
always paid the full O(entries), including on the path it was meant to speed
up.

That is invisible while the JIT's indexed recompile is doing the real work,
because that recompile happens at query SETUP. It is not invisible for a
predicate built and used inside ONE query, which never reaches it — which is
what `setup_call_cleanup/3` does, asserting a `'$cleanup_pending'` clause per
level. A nest of it was quadratic for this reason.

Point 1 is now true: the key is decided once in the entry's constructor, and
`DynChainState` keeps buckets beside its list — one per key, plus the entries
that match anything — maintained by the only four operations that change the
list. 20,000 calls on one key, varying only the predicate's size: 0.86s ->
0.20s over 2,000 clauses, and 20.0s -> 0.08s over 32,000.

Ordering is unaffected BY CONSTRUCTION, which is what makes this safe: the
buckets answer only "exactly one candidate" or "none". Two or more still
declines and the chain runs from its head, so nothing here can reorder a
solution.

`retract/1` is NOT covered: it walks the clause list itself rather than
dispatching, so it stays O(clauses) and the `setup_call_cleanup` nest stays
quadratic until that is addressed separately.

## Amendment (2026-12-01): several candidates are iterated, not walked past

Point 2 left the call with two or more candidates to the chain: "the
selection declines and the chain runs from its head unchanged". So a call
whose key several clauses carry tried every clause of the predicate, the
ones before its first candidate, the ones between two, and the ones after
its last. A predicate that is a table of facts grouped by its first
argument is all such calls. Logtalk keeps its entity and predicate
properties that way, built with `assertz` as files load, 4,838 and 4,514
clauses after loading one tool, every key with two or more clauses; a look
up of a property an entity does not have took 423 microseconds, against
under 1.5 in another engine, and drawing one diagram executed 87 million
`retry_me_else` for 0.6 million calls. The indexed recompile does not reach
such a table: it happens at the setup of the next query, and a test run is
one query.

A call with several candidates now goes from one to the next and tries
nothing else:

1. **Entered at the first candidate, with a choice point at the second.**
   `enter_dynamic` finds the first clause the call could match and its view
   of the database holds, and the one after it. With no second, the first is
   entered with no choice point, as a sole candidate always was. With one,
   the selector pushes the choice point itself, its alternative the address
   of the second candidate's chain instruction, and enters the first.
2. **A resumed entry moves the choice point to the next candidate.** A
   `retry_me_else` that opens a dynamic clause, resumed with the call's
   first argument bound, asks the host for the next candidate after its
   entry and leaves the choice point there, where it used to leave it at
   its own `next`. With none left, it leaves it at the fail stub, and the
   clause, being visible, drops it: **the last candidate leaves no choice
   point**. The registers at that instruction are the call's, restored by
   the backtrack, so the key is read from them again and the choice point
   carries nothing new.
3. **Candidates are the clauses the call can see.** The selector reads the
   stamps a clause's `check_visible` reads and passes over a clause born
   after the call began or retracted before it. So a call with one visible
   candidate is deterministic even while retracted clauses of its key still
   sit in the chain, which point 2 could not say: it counted entries.
4. **The index is data beside the chain.** Each key has its entries in
   clause order, in a sequence an `assertz` extends at the end and an
   `asserta` at the front, searched by halving for the entry after a given
   one; the clauses that match anything are one more such sequence, and the
   candidates of a call are the two merged by position. It is kept by the
   operations that change the chain, exists from the first clause, and
   needs no threshold and no count of calls.
5. **A retracted entry stays in its group until the sweep unlinks it.**
   The logical update view requires it: a call that began before the
   retract still has that clause among its solutions, and a group that
   dropped the entry at the retract would send the call's choice point past
   it. The sweep that re-threads the chain past retired entries, which runs
   only once no choice point of any activation is inside the chain, is
   where they leave the groups.

What does not change, and why it is safe:

- **A choice point's alternative is still an address of a chain
  instruction of the predicate.** That is what dead-chain reclamation looks
  for before it frees a clause's bytes, so its invariant stands as written.
- **Order.** The candidates are taken in clause order and only clauses that
  cannot match are passed over: a clause whose key is another key than the
  call's cannot unify with it.
- **Anything the index does not know answers the entry's own `next`.** An
  entry not in the table's map, a chain that is not the flat one (the
  indexed layout has chains of its own), an entry with no chain instruction
  to resume at, an argument of a kind that keys nothing: the chain runs as
  it always did. Right, and only slower.
- **No instruction, no layout, no saved format.** The selection lives in
  Tier-0 alone: IL and WebAssembly never compile code that opens with
  `enter_dynamic`; they run a snapshot of the predicate, indexed as a
  static one is, or leave it to the interpreter and this selector.
- A call with its first argument not bound is not selected, as before.

Also here: a call whose first argument is an empty packed string is `[]`,
an atom to a clause, and was keyed as a list. It is not keyed now, and such
a call runs the chain.

Not covered, to be decided after measuring: a call with the first argument
free and the second bound (the chain has one key, the first argument's),
keys inside the first argument deeper than its functor, and whether the
indexed recompile of a hot dynamic predicate is still worth keeping.

## Amendment (2026-12-02, proposed): a quiet predicate's calls go through an index

The amendment of 2026-12-01 left three things to measure: a call with the
first argument free and the second bound, keys deeper than the first
argument's functor, and whether the indexed recompile is still worth
keeping. Measured on Logtalk's `$lgt_entity_property_/2` as it is after
loading one tool, 4,858 clauses grouped by entity, microseconds per call:

| Call | Chain and selector | Next query, indexed recompile | The same clauses, static | SWI |
|---|---|---|---|---|
| a property `lgtunit` lacks (a group of 724) | 116 | 83 | 0.9 | ~0 |
| a property `entity_diagram(_)` lacks | 54 | 54 | ~0.9 | 0.07 to 0.1 |
| an entity with no clauses | 0.14 to 0.2 | 620 to 760 | 0.4 to 1.2 | 0.03 to 0.1 |

The selector goes through every clause of the group to find that none has
the property. The indexed recompile does too, and walks the whole chain for
a key it does not hold. A static predicate's index answers both in under a
microsecond: a switch on every argument with keys, a second switch inside a
bucket on a sibling argument or inside a compound (ADR-027, ADR-028), and a
fail for a key no clause has, also inside a bucket (ADR-007, amendment of
2026-11-30).

ADR-007 recorded this as the intent for dynamic predicates: the index
rebuilt lazily at the first call after a change, invalidated by `assertz`
and `retract`, a heuristic deciding whether to build it, and a decision at
run time dispatching to the indexed version. What shipped was a cache
between queries and then the indexed recompile, which waits for the next
query's setup. Tier-1 gives a dynamic predicate the static index (ADR-023),
but not here: promotions are suspended while a file is consulted, a
predicate changed in the running query gets no snapshot until the next
setup, a Logtalk run is one query, and with Tier-1 off, under Native AOT
and on the wasm tier, which refuses a snapshot of more than 3,000
instructions (ADR-054, amendment of 2026-11-25), the chain is all there is.
ADR-023's snapshot is also costly: it compiles every clause again, 115 to
200 ms for this table once the compiler is warm and 723 KB of new code, 78%
of it compiling clauses the chain already holds compiled.

A dynamic predicate whose calls go through many clauses now gets a
SNAPSHOT INDEX: the index the compiler gives a static predicate, over the
clauses the chain already holds. While the predicate does not change, its
calls go through it.

1. **An index, no clause code.** The snapshot is what `CompileIndexed`
   emits for a static predicate with the same heads: the switches on each
   argument, the nested switches of ADR-027 and ADR-028, the buckets of
   `try`, `retry` and `trust`, and the fail for a key no clause has. Where
   a static predicate has a clause's code, the snapshot has a `jump` to the
   clause's entry in the chain, past its chain instruction, onto its
   `check_visible`: the address the selector enters a clause at
   (`ChainEntryHeaderSize`). No clause is compiled again. A `jump` keeps
   the cut barrier the call set, as it does in the indexed recompile. A
   fact asserted at run time is kept as the image of its head (ADR-063),
   and the index reads its keys from the image's cells: no term is built
   for it, and none is left on the clause.
2. **The clauses it holds.** The chain's live entries when it is built, in
   chain order, less those retracted before then. A clause retracted
   afterwards stays a leaf, and its `check_visible` turns away the calls
   that began after the retract. A clause added afterwards is not in it
   (point 6).
3. **Where it lives.** It is appended to the code space the way an
   `assertz` in the middle of a query appends a clause
   (`Activation.AppendCode`), and its switch tables join the program's, as
   ADR-054 appends a shadow region. It is built in the middle of a query,
   at a call, from the chain as it is then, and needs no setup and no
   source clauses. Its tables take slots past every table a query has set
   up, and the queries after it keep them there, as they keep the tables
   of adopted code. An activation that has other tables in those slots, one
   set up before the snapshot was built and interrupted by a nested query,
   keeps selecting on the chain.
4. **Dispatch.** `enter_dynamic` reads the view generation as always, and
   the selection hook, which already finds the predicate's chain, sends the
   call to the snapshot when the predicate has one and the call cannot
   match a clause added since it was built (point 6). Any other call is
   selected as before.
5. **When it is built.** The selector counts, per predicate, the clauses it
   offers calls past each call's first since a snapshot was last built: the
   size of the call's key group less one, or every live clause less one
   for a call whose first argument is not bound. When that count reaches K
   times the predicate's clauses, the snapshot is built at that call. A
   predicate whose calls the selector narrows to one clause never reaches
   the count, and one whose calls keep going through many pays for its
   snapshot with a fraction of what it already spent. K is 16: building
   costs 2 to 5 microseconds per clause once the compiler is warm, and the
   selector about 0.27 per clause it offers. Only a chain of at least 8
   clauses, all with a chain instruction and a `check_visible`, gets one,
   and only the activation that owns the code space's buffer builds it.

   The snapshot indexes the arguments the predicate's calls have come bound
   in, which the selector notes, one bit per argument: an argument no call
   binds only makes the index larger and slower to build. A call through
   the snapshot that binds an argument it leaves out has it built again
   with that one, once per argument at most, since the bits are never
   cleared. A chain whose keys are all in arguments no call binds is
   refused until a call binds another.
6. **Clauses added after it, and retirement.** An `assertz` or `asserta` of
   the predicate leaves its snapshot in place. Every entry has a place in
   clause order, an append counting up and a prepend down, and the snapshot
   holds the places the chain had when it was built. While no clause has
   been added since, every call goes to the snapshot. Once one has, the
   hook asks the selector's groups whether the call's key group, or the
   group of clauses that match any first argument, holds an entry outside
   those places that the call's view can see. A call that may match such a
   clause is selected on the chain, which holds every clause in order, and
   what the selector offers it counts toward point 5: when the count
   reaches K times the clauses, the snapshot is built again over the whole
   chain. A call whose first argument is free, or keyed by nothing, may
   match any added clause.

   The sweep that unlinks the predicate's dead entries, the indexed
   recompile, and anything that builds the code space again retire its
   snapshot: no new call enters it, and the count of point 5 starts over. A
   `retract` alone does not, by point 2. A retired snapshot is dropped code,
   released once no activation reaches it, as a bypassed clause chunk is
   (`ReleaseUnreached`, which follows the address operands of reached code,
   so a reached snapshot keeps the chunks its leaves jump to).
7. **The call in flight.** A call enters a snapshot only when the snapshot
   holds every clause the call's view can see and match, less those its
   `check_visible` turns away. A clause added while the call runs is
   outside its view, and a snapshot retired while it runs is no concern of
   it: the call goes on through its choice points in the snapshot, seeing
   the clauses it began with, the logical update view.
8. **Dead entries.** The sweep's condition does not change: it unlinks
   dead entries while no choice point is inside the predicate's chain, and
   a choice point a snapshot makes is not, since it resumes at a `retry` or
   a `trust` of the snapshot. So the sweep can run while a call is open in
   the snapshot. It retires the snapshot before it drops the entries it
   unlinks, and the release of point 6 follows the reached snapshot's
   jumps, so the clause chunks the call can still resume into stay until
   no activation reaches the snapshot. ADR-015's invariant on unlinking
   dead entries holds as written.
9. **Recursion.** A clause's code is the chain's, so a call it makes to its
   own predicate goes through `enter_dynamic`, and reaches the snapshot
   only if it is still live. ADR-054 linked its shadow under a functor of
   its own to get this; here it holds by construction.
10. **The indexed recompile** does not change. A snapshot is built only
    over the flat chain, where the selector works; a predicate the next
    query's setup compiles indexed has its chain built again, which retires
    its snapshot (point 6). Whether the recompile still earns its cost next
    to the snapshot is measured after this one.
11. **Not in debug code**, as the indexed recompile is not, nor while a
    debugger is attached or evaluating.
12. **When the interpreter sends a call into a snapshot built at that call,
    it reads the program again.** Building it appends to the code space,
    and the interpreter skips that check after an instruction that stays
    inside its clause.

What does not change: clause code, the chain, its patching by `assertz`
and `retract`, the selector, and every saved format, since a snapshot
exists only at run time. Dynamic predicates still execute on Tier 0;
Tier-1 and the wasm tier compile their own snapshot (ADR-023, ADR-054) and
never see this one. `enter_dynamic` already calls the selection hook. A
call to a predicate with a snapshot costs it a few field reads and a
register per argument the snapshot leaves out, and saves it the selector's
lookup; once clauses were added since the snapshot was built, the lookup of
the call's key is back.

Consequences:

- A call by its second argument, or for a key absent from a large group,
  runs at the speed of a static predicate's index: on the table above,
  from 54 to 116 microseconds to about 1.
- On Tier-0 a quiet dynamic predicate is indexed as Tier-1 indexes it, and
  also where Tier-1 does not reach: during a consult, in the query that
  changed it, under Native AOT, and for a table too large for the wasm
  tier.
- A snapshot costs its index: 2 to 5 microseconds per clause once the
  compiler is warm (10 to 25 ms for the table above, where ADR-023's
  snapshot takes 115 to 200 ms), and a `jump` of 5 bytes per clause where
  that copies every clause.
- A predicate asserted between its calls keeps its snapshot for the calls
  that cannot match the new clauses. A table filled by key, as a memo table
  is, has the selector serve the new keys, each a sole candidate, and the
  snapshot serve the rest. A clause that matches any first argument sends
  every call to the chain until the snapshot is built again.
- The snapshot is not extended in place: its buckets are runs of `try`,
  `retry` and `trust`, a key no clause has goes to a `fail` the predicate
  shares, and every nested switch of ADR-027 and ADR-028 would need the
  clause put in it. The layout that takes clauses in place, the indexed
  recompile's, has no nested switches.
- With the wasm tier on, dropped code is not released, and retired
  snapshots stay until the code space is built again. Point 5 bounds how
  many: each one follows K times its predicate's clauses in calls, or a
  call binding an argument no call had bound before.

Tests, every answer checked against the chain with no snapshot:

- calls by the second argument, by a key no clause has, inside a group and
  with the first argument free, on facts and on rules;
- a counter shows the calls went through the snapshot, and that a
  predicate whose calls take one clause never builds one;
- a `retract` during an enumeration in the snapshot: the enumeration still
  returns the clause, a call that begins after it does not, and the
  snapshot is not retired;
- an `assertz` and an `asserta` during an enumeration: the enumeration does
  not see the clause, a call that begins after it does, from outside and
  from a clause of the predicate itself, and the snapshot is not retired;
- an `assertz` and an `asserta` keep the snapshot: calls with another key
  stay in it, and a call with the clause's key is selected on the chain
  and returns it; a clause that matches any first argument sends every call
  to the chain until the snapshot is built again, with it;
- the arguments the calls bind: a snapshot over the second argument alone
  is smaller than one over all three; a call that binds the first has it
  built again with that one; a chain whose only keys are in an argument no
  call binds is refused until a call binds another; each fails when its
  part is undone;
- the index reads a fact's head image and leaves no term on the clause;
- the sweep under a call open in the snapshot: the call still returns the
  clauses it began with while new clauses take the freed bytes; fails when
  a retired snapshot is not kept as dropped code;
- a query nested in another on the same code space;
- a selection hook that appends code past the program the interpreter had
  read; fails when point 12 is undone.

## Conformance case

The repro above joins the regression suite: first-call `call_det(t(b), D)`
must yield `D = true` with the JIT threshold at its default, and equally
with the threshold forced high (never-hot) and low (always-hot).
