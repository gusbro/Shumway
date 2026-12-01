# ADR-041: Dynamic-chain clause selection at dispatch (tier-uniform determinism)

## Status

Shipped ([Phase 36](../../history/phase-36-closure.md), 2026-08-01).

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

## Conformance case

The repro above joins the regression suite: first-call `call_det(t(b), D)`
must yield `D = true` with the JIT threshold at its default, and equally
with the threshold forced high (never-hot) and low (always-hot).
