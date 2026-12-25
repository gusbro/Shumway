# ADR-041: Dynamic-chain clause selection at dispatch (tier-uniform determinism)

## Status

Shipped ([Phase 36](../../history/phase-36-closure.md), 2026-08-01).
Amended 2026-09-11 (the key per entry), 2026-12, clause selection
(candidates iterated, an index over the chain) and 2026-12, fact tables
(a call of a predicate of facts is answered from a table; the indexed
layout is gone).

Includes live-link coverage: mid-query trampolines register their address in the chain table (TrampolineFids), so the selector serves consult-compiled AND live-linked chains. Measured: Logtalk linear_algebra 27/72 -> 72/72, types 148/149 -> 149/149 (the long-standing determinism edge closed).

## Context

A dynamic predicate compiles to a `try_me_else` /
`retry_me_else` chain. Dispatch pushes a choice point blindly, so a call that
matches any non-last clause reports **non-deterministic** even when no later
clause could possibly match:

```prolog
:- dynamic(t/1).  t(a). t(b). t(c).
?- call_det(t(b), D).   % D = false — GNU/SWI report true
```

When this was decided, a predicate whose calls crossed a threshold was
recompiled with an indexed layout, and the same call then reported det. That
made **observable semantics depend on a performance knob and on call
history** — unacceptable: determinism must be uniform across Tier-0 WAM and
Tier-1 IL (whose ADR-023/031 machinery is already CP-disciplined) and
independent of hotness. This is the dominant
failure of the Logtalk library sweep (lgtunit `deterministic` tests over the
multifile-as-dynamic type-check library).

Raising or lowering that threshold was rejected as a fix: it conflates a
tuning value with semantics, and it did not cover Logtalk's live-link
chains.

## Decision

Select candidate clauses **at dispatch time, in the Tier-0 chain machinery
itself**, keyed by the call's first argument — uniformly for every chain,
live-linked and mid-query-consulted ones included:

1. **Per-entry first-arg key.** Every chain entry record in the per-engine
   `DynChainTable` gains the clause's first-argument key, known at clause
   compile time: `Atom(id)` / `Int(v)` / `Struct(fid)` / `List` / `Float` /
   `Var` (catch-all). Every float has the one key `Float`: a float unifies
   with a float or a variable alone, and which float is not told apart. A
   big integer or a rational has the catch-all. The key rides the SAME registration/mutation paths the table
   already maintains (append / prepend / retract), so it stays correct
   under every mutation.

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
  of call history: the two-line repro reports det on the first call, matching
  GNU/SWI, and keeps reporting det at every tier.
- Logtalk's live-link chains get the same discipline (same table, same
  dispatch).
- Compiled shapes do not change: no new opcodes, no bundle-format impact,
  the dynamic-seeds path untouched.
- Cost: one deref + one small table lookup per dynamic dispatch of a
  bound-first-arg call.

## Amendment (2026-09-11): the key really is per entry now

As shipped, the selection did NOT do what point 1 above says. The key was
re-derived from the clause's AST on every dispatch — interning the head atom
per clause, per call — and the candidates were found by walking every entry.
The original cost note excused that as "the same order the chain walk itself
would pay", which does not hold: the walk stops at its first match, while the
selection must see every entry to prove there is no SECOND candidate. So it
always paid the full O(entries), including on the path it was meant to speed
up.

It showed in a predicate built and used inside one query — which is
what `setup_call_cleanup/3` did, asserting a `'$cleanup_pending'` clause per
level. A nest of it was quadratic for this reason. It no longer uses the
dynamic database: the cleanup handler keeps the copy of the goal.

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

## Amendment (2026-12): clause selection, candidates and an index over the chain

Two things serve, on Tier 0, the calls a fact table does not take (fact
tables amendment): those of a predicate with rules.

### A call with several candidates goes from one to the next

Point 2 left such a call to the chain, which tried every clause of the
predicate. Now:

1. `enter_dynamic` finds the first clause the call could match and its view
   holds, and the one after it. With no second, the first is entered with no
   choice point. With one, the selector pushes the choice point, its
   alternative the second candidate's chain instruction.
2. A resumed `retry_me_else` of a dynamic clause, with the call's first
   argument bound, asks for the next candidate and leaves the choice point
   there. With none left the choice point goes: the last candidate leaves
   none.
3. Candidates are the clauses the call can see: the selector reads the
   stamps `check_visible` reads.
4. The index is data beside the chain: per key, the entries in clause order,
   and one more sequence for the clauses that match anything. The operations
   that change the chain keep it; it exists from the first clause.
5. A retracted entry stays in its group until the sweep unlinks it, as the
   logical update view requires.

What keeps it safe: a choice point's alternative is still a chain
instruction of the predicate, which is what dead-chain reclamation looks
for; order is clause order; and anything the index does not know (an entry
not in the map, an argument that keys nothing, a first argument not bound)
runs the chain as before. The selection lives in Tier 0
alone.

### A quiet predicate's calls go through an index over its chain

A dynamic predicate whose calls go through many clauses gets a snapshot
index: the index the compiler gives a static predicate with the same heads
(`CompileIndexed`, with the nested switches of ADR-027 and ADR-028 and the
`fail` for a key no clause has), over the clauses the chain already holds.

1. **An index, no clause code.** Where a static predicate has a clause's
   code, the snapshot has a `jump` to the clause's entry in the chain, onto
   its `check_visible`. A fact's keys are read from its head image
   (ADR-063).
2. **When it is built.** The selector counts the clauses it offers calls
   past each call's first. At 16 times the predicate's clauses the snapshot
   is built at that call, over a chain of at least 8 clauses, by the
   activation that owns the buffer. It indexes the arguments the
   predicate's calls have come bound in, and is built again when a call
   binds one it left out.
3. **Where it lives.** It is appended to the code space as an asserted
   clause is, its switch tables past every table a query has set up. An
   activation with other tables in those slots keeps selecting on the
   chain. The interpreter reads the program again when a call is sent into
   a snapshot built at that call.
4. **Dispatch.** The selection hook sends a call to the snapshot when the
   snapshot holds every clause the call's view can see and match. A clause
   retracted after it was built stays a leaf, turned away by its
   `check_visible`. After an `assertz` or `asserta`, a call that may match
   an added clause is selected on the chain; the others stay in the
   snapshot.
5. **Retirement.** The sweep that unlinks dead entries and anything that
   builds the code space again retire it. A
   retired snapshot is dropped code, released once no activation reaches
   it; a reached snapshot keeps the chunks its leaves jump to, so a call
   open in it goes on with the clauses it began with.
6. **Not in debug code**, nor while a debugger is attached or evaluating.

Dynamic predicates still execute on Tier 0. Tier-1 and the wasm tier compile
their own snapshot (ADR-023, ADR-054) and never see this one. No instruction,
layout or saved format changes.

Tests: `DynamicChainCandidateTests`, `DynamicChainSnapshotTests`, every
answer checked against the chain with no snapshot: calls by the second
argument, by a key no clause has, inside a group and with the first argument
free; a retract, an `assertz` and an `asserta` during an enumeration; the
sweep under a call open in the snapshot; a query nested in another on the
same code space.

## Amendment (2026-12): fact tables

A dynamic predicate has one layout, the chain. The indexed layout a
predicate was recompiled to once its calls crossed a threshold is gone, with
the profile that counted them: the selection reads the chain, so a predicate
laid out indexed lost it, and one filled again inside a query was laid out
again at the next setup.

A call of a dynamic predicate is answered from a table of its clauses, with
no clause code run for a fact.

1. **Rows.** The table has a row per clause of the chain, in clause order.
   A fact's row is its head as a term image (ADR-063). A clause with a
   body, and a fact no image carries (one with a big integer or a rational),
   is a row with the keys of its head and is never answered from: it marks
   where a call goes back to the chain. Below, a rule is any such row.
2. **Keys on every argument.** An argument a call comes bound in gets a
   hash of the rows by that argument, built the first time one does. An
   atom or an integer is keyed by its cell; a ground structure or list by a
   hash of the whole term; a call's argument that is not ground goes by its
   functor and its first argument together when that argument is an atom
   or an integer, and by its functor alone when it is not. A row whose
   argument holds a variable has no key of the whole term; one whose
   argument's first argument is a variable none by that either; and a
   variable, a float or a string none at all: those rows are candidates of
   every key they have none of. The key by the first argument is held once
   the table has a row that is not of atoms and integers. The call takes
   the bound argument with the fewest candidates and unifies them in clause
   order. An attributed variable is unified as a clause's head unifies it:
   its goals wake when the call returns.
3. **Atoms and integers.** A table whose rows hold nothing else compares
   cells and unifies nothing.
4. **Solutions.** A call with one candidate leaves no choice point. With
   several it leaves one whose alternative is the table's cursor, which
   finds the next candidate when it is retried and removes the choice point
   at the last.
5. **The logical update view.** A row is stamped when its clause is
   retracted. A call sees the rows that existed when it began and whose
   stamp is past its view.
6. **Following the chain.** `assertz` appends a row, `asserta` puts one
   first, `retract` stamps one. When the dead rows outnumber the live ones
   the table is dropped, and a call open in it goes on with the rows it
   began with. A table is built once the calls since the predicate last
   changed wholesale are half its clauses. Nothing is compiled for it, so a
   change drops nothing compiled.
7. **Facts beside rules.** In a predicate with a rule among its clauses, a
   call whose first candidate is a fact is answered from it, and with more
   candidates the choice point's alternative is the second one's chain
   instruction: the chain goes on from there. A call whose first candidate
   is a rule is not taken, nor is any call of a predicate whose clauses are
   all rules.
8. **Not taken**, and the chain runs: a predicate with deterministic modes
   declared, whose clause code is specialised; and any call while a
   debugger or a tracer is attached, which stops at clauses. The chain's
   selection does not ask the table again for a call it did not take.
9. **Where calls enter.** In Tier-1 IL, a call site whose callee is a
   dynamic predicate asks the table before it makes the call
   (`Activation.FactCall`). A predicate declared and with no clause fails
   there, with no call made; one abolished, or known only by the scan of a
   clause body that asserts it, is undefined, and its call is made for the
   `unknown` flag to decide. The site is no goal boundary (ADR-049): with a
   woken goal pending it does not ask, and the call is asked where it is
   dispatched, after the goal ran. A call from bytecode is asked at its
   dispatch when the predicate is of facts alone (no clause with a body, no
   deterministic modes, at least one clause): the dispatch of the query
   holds the table's entry for it as it holds a predicate's compiled code,
   the predicate is not counted, and no snapshot is compiled for it
   (ADR-023). Whether a predicate is of facts alone is read when its call is
   first dispatched in a query: one that takes a rule while the query runs
   keeps its entry, and rule 7 gives the calls a rule may answer to the
   chain. A predicate with a rule is counted and compiled as a snapshot,
   which answers the calls dispatched to it. A bundle follows the same rule:
   it bakes no snapshot of a predicate of facts alone, whose enter_dynamic
   form the callers it carries compiled ask at their sites, and bakes the
   snapshot of one with a rule. Any other call asks the table in the
   selection hook at `enter_dynamic`. With the wasm tier on the dispatch
   holds no entry of the table: a module calls the snapshot from inside,
   and where the predicate has none it reads the table itself (ADR-054).

`SHUMWAY_FACT_TABLES=0` turns the tables off.

Tests: `FactTableTests`, every answer checked against the chain with no
table, `FactTableDebuggerTests`, for a bundle `DynamicPersistedIlTests`, and
on the wasm tier
`DynamicShadowTests.APredicateOfFactsAloneIsCountedTowardItsSnapshot` and
`FactTableModuleTests`.

## Conformance case

The repro above joins the regression suite: first-call `call_det(t(b), D)`
must yield `D = true`.
