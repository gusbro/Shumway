# ADR-049: Backtrackable wakeups — the interrupted-goal model

## Status

Accepted. Stage 1 (Tier-0) shipped 2026-09-03 (#55); stage 2 (Tier-1 region
boundaries) implemented in the same arc — the interrupt core moved onto the
Activation so both tiers fire the same machinery, and the emitted region
flushes became suspend/resume points over the phase-16 resume markers.
Refines the deferred-wakeup design that has carried attributed variables
since phase 4. Supersedes the once-semantics drain for the non-cut goal
boundaries; the cut-boundary drain stays, deliberately (see Decision §5).
Amended 2026-10-03: compiled code wakes in front of builtins and inlined
calls, and inside CP-free guards (points 9 and 10), with continuation methods
(ADR-061) and in regions; a stretch of unifications is atomic, as SICStus
documents (point 11). Amended 2026-11-10: the wasm tier binds an attributed
variable itself, parks the wakeup, and asks the host for the interrupt at its
boundaries (point 12).
Amended 2026-12-03: a frame running code that a load in the goal retired
continues on Tier-0, at the point of the bytecode the code was compiled from
(points 13 to 17). Amended 2026-12, clause selection: in a region the
caller runs on in the same method after a load, so every cut and guard
commit reads after its drain whether a load retired the code, a goal the
drain wakes included (point 14).

## Context

When a unification binds attributed variables, the engine queues the
bindings and, at the next goal boundary, runs each module's
`verify_attributes` hook and every goal the hooks return. Today that run is
a **nested drain**: `FlushPendingWakeupsSlow` snapshots the X registers and
the choice-point level, executes the batch in a nested `Dispatch` with a
backtrack floor at the entry level, cuts back to the entry level on success
("once-semantics", by design), restores the registers, and resumes the
interrupted instruction.

The once-cut is not an accident. A choice point created inside the nested
drain refers to a C# driver frame (`RunGoalInEngine`) that no longer exists
once the drain returns, and any later re-entry would find the interrupted
goal's argument registers clobbered by the wake goals. Nested-interpreter
choice points cannot outlive the nesting; cutting them was the only sound
option within that structure.

The consequence is the defect this ADR removes: **a woken goal runs to its
first solution and that choice is final.**

```prolog
?- freeze(X, member(Y, [1,2])), X = a, Y = 2.
   false.                    % SWI and Scryer answer Y = 2
?- findall(Y, (freeze(X, member(Y, [1,2,3])), X = a), L).
   L = [1].                  % they answer L = [1,2,3]
```

Most wake goals in practice are (semi)deterministic — type checks, clp(FD)/
clp(Z) propagators, `dif/2`'s canonical wake — which is why the limitation
stayed unnoticed through four solver campaigns. But a nondeterministic
frozen goal silently commits, which can turn a sound program into an
incomplete one with no error pointing at the cause.

### The interrupted-goal model

The alternative structure — the classical one for attributed-variable
wakeups — keeps everything in the one flat machine:

1. **The wakeup is an interruption of the program, not a side loop.** At
   the boundary, execution simply continues at the wake driver; the
   interrupted goal becomes the driver's continuation.
2. **The interrupted goal's state is saved in an ordinary environment
   frame**: the live argument registers, the cut barrier, and the
   continuation. Nothing lives on the host stack.
3. **The driver is ordinary Prolog**: it calls each module's hook, collects
   the returned goal lists, and runs them through `call/1` — ordinary
   conjunctions creating ordinary choice points. Its last goal is a return
   primitive that restores the registers, barrier and continuation from the
   environment frame and resumes the interrupted instruction.

Backtracking then needs no mechanism at all: the wake goals' choice points
are ordinary, the environment frame holding the interrupted state is
protected by them (standard WAM stack discipline), and when a later failure
re-enters a wake alternative and the driver succeeds again, the return
primitive restores from the same frame and resumes the same instruction.

## Decision

Adopt the interrupted-goal model on our engine. `Dispatch` is already a flat
loop over engine state (P/CP/E/B), so the mapping is direct.

1. **The interrupt.** At a goal boundary whose wakeup check finds the queue
   non-empty (the existing inlined `HasPendingWakeups` test — the hot path
   does not change), the boundary no longer calls the drain. It allocates an
   environment frame holding exactly the live state: the interrupted
   goal's argument registers, `B0`, `CP`, and the resume point; takes the
   pending batch; loads it as the driver's argument; and jumps to the
   driver. One flat machine throughout.

2. **What "exactly the live state" is.** The register file is not
   snapshotted wholesale (today's drain saves all of it). At a `Call` /
   `Execute` / `CallBuiltin` / `CallIl` boundary the live registers are
   precisely `X0..X[arity-1]` of the callee, and the arity is static (the
   instruction operand). At `Proceed` / `DeallocateProceed` no argument
   registers are live — the frame saves none. The frame is therefore
   `arity + 3` cells: the registers, `B0`, `CP`, and the resume point.

3. **The driver is prelude Prolog.** `'$wake_driver'(Batch)` runs each
   module's `verify_attributes` hook (per-module 3/4-arity resolution as
   today, ADR-040), then every returned goal and every released frozen goal
   through `call/1`, then executes the return builtin. Hook goals that bind
   further attributed variables queue new wakeups, which fire at the
   driver's own goal boundaries — recursion replaces today's drain loop.
   The batch is taken atomically at interrupt entry, exactly as
   `TakePendingWakeups` does now.

4. **The return builtin** restores the saved registers, `B0` and `CP` from
   the environment frame and sets P to the resume point. The interrupted
   instruction re-executes; its wakeup check now finds the queue empty and
   proceeds. On a later backtrack into a wake alternative the driver
   succeeds again and the return builtin runs again against the same,
   still-protected frame. The frame is popped under the same rules as any
   environment (the phase-40 `Deallocate` floor already handles frames
   protected by younger choice points).

5. **Cut boundaries keep the once-drain.** The flush sites in front of
   `NeckCut` / `CutToLevel` (both tiers) stay as they are: the cut that
   follows immediately prunes every choice point the wake could have left,
   so injection and once-drain are observationally identical there — only
   the failure path matters, and it is the same. This is not a compromise;
   it is the same semantics for less machinery.

   **Amended (2026-11-18).** The failure path is the same only when the
   drain runs the batch as one goal. It ran it item by item, so an item that
   failed did not backtrack into an earlier item's choice points: a goal
   queued behind the hooks, as `append/3` queues to go on with its split,
   left one standing, and the backtrack after the failed drain resumed it
   with the drain gone (a type error under `( @A #= @B, append(A, B, L) ->
   ... )`). The drain now runs `'$wake_driver'(Batch)`, the interrupt's own
   driver, as one nested goal, whose boundaries take the batches its items
   queue.

6. **Cut inside a woken goal stays local to that goal.** The driver enters
   with a fresh barrier (`B0 = B`) and runs each goal
   via `call/1`, so `!` inside a frozen goal commits that goal — never the
   driver, never the interrupted continuation, never the caller that
   happened to trigger the binding. The pins from the #47 arc
   (`Freeze_CutInWokenGoal_StaysLocalToIt`) carry over verbatim as the
   specification. What changes is only that a `!` in a woken goal now also
   has alternatives *to* prune: `freeze(X, (member(Y,[1,2]), !)), X = a`
   leaves one solution, exactly as `call((member(Y,[1,2]), !))` does.

7. **The debugger sees the woken goal.** Because the driver and the woken
   goals are ordinary frames, ADR-035/036 stack capture shows them with no
   new machinery: the user's frozen goal appears in the call stack while it
   runs, its Call/Exit ports fire, and breakpoints inside predicates it
   calls bind and stop. The `$`-prefixed driver plumbing is presented the
   way the debugger already presents prelude internals; the woken goal's
   frame is the user-visible one. The stack thus answers "why is this goal
   running here?" — it is parented at the boundary that fired it — which
   the invisible nested drain never could.

8. **A queued wake lives as long as its binding.** Backtracking does not
   clear the queue: a failure inside a younger computation must not eat the
   wake of a binding older than the choice point it returns to. Each
   restore drops the wakes whose binding it undid, right after it resets
   the heap top: the variable's home lies past the new top, is attributed
   again, or is a plain unbound variable when its promotion was undone
   too. Checking later is not enough: the heap grows over a discarded home,
   and a cell there can look bound. A head that binds an attributed
   variable and then fails leaves such a wake, because the queue drains
   only at the next goal boundary. The wasm tier hands that restore to the
   interpreter while a wake is pending.

9. **Compiled code wakes where Tier-0 does.** Tier-0 wakes in front of
   every builtin and every call. Compiled code that runs a builtin, or
   inlines a callee, checks the queue at the same point: one predicted
   branch when it is empty. `=/2` is a unification and does not wake. With
   continuation methods (ADR-061), a delegate arms the interrupt with a
   marker that re-enters it at a wake cursor (from 2^18) placed before the
   point; a continuation method leaves for its cold method at the
   instruction's boundary, and the cold method arms it with a marker that
   re-enters the cold method there (from 2^20). The interrupt saves the
   builtin's or the callee's argument registers: at a `call_builtin` no
   other register is live, since every goal ends a chunk. Without
   continuation methods (regions, and the delegates of that mode) a point
   resumes at the continuation of the call before it when only argument
   staging lies between them (no argument register is live there, and the
   staging binds nothing); any other point hands the activation to the
   interpreter (point 10). The wasm tier binds an attributed variable
   itself when it carries one module, and parks the wakeup for the host's
   queue (point 12). A predicate with no bytecode of its own keeps the
   first form in every mode, and is not a region: a dynamic predicate's
   snapshot (ADR-023), whose functor runs the live clause chain, and in a
   bundle any predicate whose bytecode the bundle does not carry under its
   functor.

10. **A wake inside a construct that skipped a choice point hands the
    activation to the interpreter.** A CP-free guard (ADR-031), and a
    fail-direct callee inlined in one as a chain of clauses, keep in IL
    locals what their choice point would hold (the argument registers, the
    trail and heap marks) and raise HB at their entry, so every binding they
    make is trailed. A wake point inside one makes the machine Tier-0's
    there: it pushes the skipped choice points, outermost first; each
    inlined callee's frame returns after its call site, and the cut level
    its clause took becomes the choice point below its own. Then the
    interpreter runs the rest of the activation from that point of the
    bytecode and wakes there, as the wasm tier does when it steps aside; its
    next call enters compiled code again. A failure backtracks into the
    alternatives the woken goal left, then into the callee's next clause,
    then into the guard's next clause, as in Tier-0. A chain's later clauses
    are alternatives that enter the callee's bytecode. The callee's proceed
    is such a point when the callee has clauses left
    (`p(X, L) :- member(X, L), !.`). With ADR-033's shared copies the levels
    outside a copy are known at run time only: the continuation stack names
    the call site of each active copy, down to the guard's. The handover
    needs the predicate's bytecode. A dynamic predicate's snapshot (ADR-023)
    has none: one whose guard would take such a point is compiled with no
    CP-free guard, each clause pushing its choice point at its entry, where
    a wake point is of the first form of point 9
    (`DynamicSnapshotGuardTests`), and so is a bundle's predicate whose
    bytecode the bundle does not carry; the bundle's own compiled code of
    either is emitted the same way. A guard that inlines a dynamic snapshot
    (ADR-034) is not CP-free, since the woken goal could change what it
    inlined. A bundle's persisted IL has these points too, into the
    bytecode the bundle carries: each module's code is compiled from the
    bytecode that module ships (the baked prelude's from the baked prelude,
    whose helper predicates are numbered by the compile that made them), and
    under `--strip-wam` the bundle keeps the bytecode of every predicate a
    handover enters, its own or an inlined callee's. A persisted method whose
    emission fails ends in a throw and is left out of the bundle's table, so
    nothing binds it.

11. **A stretch of unifications is atomic with respect to woken goals**, as
    SICStus documents. The stretch is a clause's head unification and the
    `=/2` goals of its body, and it continues across the clause's exit; any
    other goal (a call, a builtin, a cut) ends it, and the woken goals run
    in front of that goal. So `=/2` does not wake, and a return does not
    wake unless it leaves a scope (the answer, a sub-run, the wake driver's
    return) or enters compiled code that wakes at its own returns rather
    than in front of every goal (code compiled for the debugger, which has
    no wake points; the wasm tier hands such points to the interpreter). A
    return into other compiled code, regions and bundles included, or into
    bytecode continues the stretch. An arithmetic goal whose operands are
    bound is part of the stretch, as in SICStus; one that reads an unbound
    operand ends it, by an interrupt that saves its operand registers and
    re-runs it from its first operand, so a woken goal that binds the operand
    is backtracked into when the goal fails. One difference from SICStus 4.8
    stays: it also wakes where a clause with a frame exits inside the
    stretch, which it does not document and which would tie the rule to our
    frames (lazy Y-slots, regions, CP-free guards). Here the stretch
    continues into the caller.

12. **The wasm tier binds and parks, and the host arms the interrupt.** A
    head match that meets an attributed variable with one module binds it as
    the unifier does (the value's cells on the heap, the cell trailed with
    its attributed value when older than HB, the record dropped when not)
    and parks the wakeup in linear memory, since the queue is the host's;
    the flags word says one is parked. Every boundary after it tests that
    word. A call, an execute, a proceed, and a cut or builtin the compiler
    gave a resume point of its own ask the host for the interrupt with the
    live registers and the resume: the callee's forward marker, the
    continuation in CP, or a marker back to the instruction. At a cut the
    module saves every register it uses, since what is live there is not
    computed, and a saved dead register only retains. The host queues what
    was parked and arms the interrupt; when the driver is on the tier the
    chain runs it, and when it returns the host restores the frame and
    follows the resume back into the module. Any other boundary, a variable
    with more than one module, and a backtrack while a wakeup is parked
    hand the activation to the interpreter, which drops the wakeups whose
    binding the restore undid (point 8). What the driver asks the engine on
    the way the module answers when the answer is plain: the cut barrier,
    the goal of a `verify_attributes/4` hook (from the hooks the host
    stages beside the module list, resolved once per program), a proxy with
    nothing to settle, and the unwind of extra-trail entries that only put a
    cell back. A /3 hook's proxy, a proxy to settle, and an entry that
    restores managed state are the host's.

13. **A frame running code a load retired continues on Tier-0.** ADR-034
    keeps compiled code from holding a copy of a dynamic predicate an assert
    can change, unless a check at run time guards the copy and nothing that
    could change the database runs between the check and the copy. Compiled
    code holds copies of static predicates freely (an inlined fact, a callee
    inlined in a guard, a `call/N` turned into a direct call), and calls the
    builtins and the callees its names resolved to when it compiled. A load
    evicts that code (ADR-015, amendment of 2026-12-03), and an eviction
    reaches the next call only: a continuation marker resumed the code it
    began with (`ResolveRetiredResume`, ADR-054), a choice point held the
    delegate of its code, and the method that called the load went on after
    it. So `run(R) :- load, last([a, b], R)` answered `b` where the load
    defines `last/2`, and `run(X) :- load, p(X)` answered `1` alone where the
    load adds `p(2)`; the next query answered `mine`, and `1` and `2`.

    Such a frame continues at the point of the bytecode the code was
    compiled from, which the load patched (ADR-015). The hand-over makes the
    machine Tier-0's as point 10 does: compiled code meets Tier-0's state at
    a call's continuation and at a wake point, and where it holds state of
    its own (an inlined callee's frame, the choice points a CP-free guard
    skipped) the hand-over pushes and returns what Tier-0 would hold.

    - Each compiled artifact keeps, for each cursor, the predicate, the
      bytecode offset and the kind of the point: the continuation of a call,
      a chain's clause, the else branch of an inline if-then-else, an
      inlined fact's clause, a wake re-entry. The compiler computes these
      and drops them today.
    - `CodeAddressOf` resolves the code the artifact was compiled from, not
      the functor's present entry, which after a reload in the goal runs
      other code. Before this point, a wake hand-over in retired code after
      such a reload jumped into the new code.

14. **Where a frame meets the code again.**

    - A continuation marker of retired code resumes through
      `ResolveRetiredResume`, which code that is not retired never reaches.
      For code a load retired it hands the activation to Tier-0 at the
      continuation.
    - The load walks the choice points of the running activations, as
      `ReleaseRetiredUnreached` does. A choice point whose alternative is
      code the load retired becomes the choice point Tier-0 holds there: its
      BP the instruction of the bytecode a choice point of Tier-0 names (a
      chain's next clause, an indexed chain's next node, the `trust_me` of
      an else branch), and a compiled one leaves the side stack. For an
      inlined fact's next clause it is the fact's own instruction, and the
      continuation it returns to the call's in the caller. The artifact
      records these points with its continuations. The code's own resume of
      a choice point no longer finds it, and the interpreter runs it. A
      builtin's redo continues at a continuation marker, as above; the
      return of a builtin's choice point lives in its cursor, which the
      walks read (`IReturnHolder`).
    - The walk runs again where the activation leaves the method a load
      retired (the cold path of the test below), for the choice points the
      method pushed after the load. A marker choice point no walk reached
      resumes through `ResolveRetiredResume` at its alternative.
    - Where a frame or a choice point of the goal stands in retired code at
      a point the interpreter cannot enter, the load raises a system error
      naming the predicate, and a resume that reaches such a point later
      raises one too: the old code never runs on. Rule inlining (off by
      default) leaves out a rule that calls a builtin that may load code,
      as a CP-free guard keeps its choice point below.
    - A method on the .NET stack: a builtin that may change code runs with
      the method's artifact named as running (`EmitArtifactStore`). When the
      load retires that artifact, it puts a mark in the activation's wake
      queue. Compiled code tests the queue in front of the goal after a
      builtin (points 9 and 11; a builtin may bind, so the test is never
      left out after one), and the test takes its cold path and hands the
      activation to Tier-0 there, dropping the mark. A CP-free guard
      (ADR-031) fails to the next clause past every test, so a guard that
      calls a builtin that may load code, or a callee compiled into it that
      does (a chain of clauses included), keeps its choice point. The first
      test that finds the mark in code the load did not retire drops it and
      goes on.
    - In a region the caller of a member runs on in the same method after the
      member returns, so the load may have retired the code that follows. A
      cut drains the queue at once (§5), the drain takes the mark with the
      wakes, and a goal the drain wakes may run a load itself. While the
      woken goals run, each drain in progress keeps the code under it named
      (`DrainAt`): a load that retires that code marks it, and the mark is
      set again when the drain returns to the code. After its drain every
      cut reads whether a load retired the code, before the drain or in it,
      and retired code goes on in the interpreter at the cut. The commit of
      a CP-free guard drains the same way, its choice point pushed; that
      choice point names the clause's alternative, or the index node of a
      bucket, and the artifact records these with the other alternatives.
      A load in the drain does not release the code under it. All of it is
      on the drain's cold path: one call that names the predicate and the
      point.
    - A backtrack drops the wakes whose binding it undid. The mark has no
      binding and stays: the backtrack may resume a choice point the retired
      code pushed after the load, which no walk reached, and the next test
      there hands the activation over.

15. **No cost without a load.** No instruction is added to the path compiled
    code takes with an empty queue, or to the dispatch loop. The work happens
    at the load, in the resume of retired code, and in the cold paths of the
    tests after the load. Each artifact holds its cursor table.

16. **The wasm tier does the same.** Its markers name a build address, and a
    reload drops the build: the artifact keeps the address the build was
    compiled against, so an address of a dropped build maps to the bytecode
    it was built from while a frame runs it, and that frame continues on
    Tier-0 there. A chain names no code an activation stores, so a load that
    drops a build marks every activation; after a builtin that ran such a
    load, the chain hands the activation to Tier-0 at the builtin's
    continuation in that bytecode.

17. **Code with no bytecode of its own, or no point after the builtin.**

    - A dynamic predicate's snapshot (ADR-023) has no bytecode of its own in
      the buffer (points 9 and 10). A load that changes a name a snapshot
      running in the goal calls lays a copy of the snapshot's bytecode in the
      buffer, as the wasm tier's shadow region already is (ADR-054), and
      patches it as it patches the old version of a static predicate
      (ADR-015): compiled again from the clauses the snapshot was taken from,
      in the context they compile in now. The snapshot's frames and choice
      points continue in the copy on Tier-0, and its clauses are still the
      ones the call saw. Only such a load lays a copy.
    - Code compiled for the debugger (`IlPredicateCompiler.DebugMode`) has
      no wake points (point 11), so no test after the builtin finds the
      mark. When such code runs the load and the load retires it, the load
      raises a system error naming the predicate, even where the builtin is
      the clause's last goal.
    - A bundle's persisted IL has no artifact when it is baked, and the
      bundle carries no source to compile its code again. Before a builtin
      that may change code, the code names its predicate (its functor id,
      negated, patched by name at load). When the load retires that
      predicate, the test after the builtin finds the mark and the hand-over
      raises a system error; where the builtin is the clause's last goal, no
      code of the method runs after it and nothing is raised. A frame waiting
      in such code makes the load raise the error, and so does a bundle
      compiled without wake points, as above. Under `--strip-wam` it is the
      same error: a bundle's code never continues on Tier-0 after a load
      that retired it.

Tests: `CodeRunningAtTheLoadAnswersAsTheProgramIs` on Tier-0, in regions and
as one method per predicate (`LoadInAGoalRunningTests`), and on the wasm tier
(`LoadInAGoalWasmTests`), over the same cases: a frame waiting in a load
inside a guard, a region, a disjunction and a dynamic predicate's snapshot,
an inlined fact's alternative, an else branch, a builtin's redo, and a
goal a binding wakes that loads at a cut, a neck cut, a soft cut and a
guard's commit, in a bucket too.
`LoadInAGoalNoHandOverTests` covers a bundle's code and code compiled for
the debugger. The deterministic
metric (`--alloc`) and an A/B against main show no change in a run without a
load.

### Staging

Tier-1's flush sites are goal boundaries too (region `Call`/`Execute`/
`Proceed`/`DeallocateProceed` emit the same flush the interpreter performs;
control passing through the dispatch loop gets the loop's own checks). The
constraint is not that IL cannot be interrupted — phase 16's resume markers
exist exactly to suspend an IL body at a call site and re-enter it later.
The constraint is breadth: every emission site must change shape from
"call a bool-returning flush" to "suspend with a marker, let the driver
run, resume", and that is its own round of IL-emission work with its own
canaries (`PreludeIlBakeTests`).

- **Stage 1 — Tier-0.** The interrupt, frame, driver, sentinel return, and
  the test suite.
- **Stage 2 — Tier-1.** The region-boundary flush sites became suspend
  points: the emitted IL arms the interrupt (a verdict call), bails to the
  dispatch loop via the tail-call protocol, the loop runs the same driver,
  and the resume is a forward resume marker — for a call boundary it
  dispatches the callee (whose cut barrier is re-established as B post-wake,
  so a callee cut can never prune the wake's alternatives); for a proceed
  boundary it jumps to the continuation CP. The IL cut sites stay on the
  once-drain per Decision §5, as do non-region IL bodies, which have never
  flushed at their call sites — their wakes surface at the surrounding
  region or interpreter boundaries, unchanged.
- **Stage 2b: continuation methods.** Points 9 and 10, for the delegates
  and the methods of ADR-061 (2026-10-03). A predicate with continuation
  methods is entered at a wake's re-entry by its cold method; the
  interpreter's table routes cursors from 2^20 there.
- **Stage 2c: the stretch of unifications.** Point 11, in the interpreter
  and the continuation methods (2026-10-03).
- **Stage 2d: regions.** Points 9 to 11 in regions and the delegates
  without continuation methods (2026-10-03): their points hand the
  activation to the interpreter or resume at a call's continuation, and a
  region's return no longer wakes. A bundle's persisted IL keeps the stage 2
  points.
- **Stage 2e: a test per stretch, not per goal (2026-10-25).** Compiled
  code leaves a wake test out where the queue is known empty: from a
  clause's entry, or from the last test that drained or interrupted, over
  code that binds no existing variable and calls nothing (puts, variable
  reads, frames, cuts, arithmetic into a first-occurrence variable). A wake
  enters the queue only when a binding meets an attributed variable, in a
  unification instruction, a builtin or a callee, so the test in front of
  the goal after such code stays; an arithmetic wake point leaves the queue
  as it finds it when its operands are bound, so nothing is known after
  one. Joins (an if-then-else's end, its else entry), the body of an
  inlined callee and a body whose head matched elsewhere start knowing
  nothing. The queue holds no live wake at a clause entry: a call boundary
  tested, a resume dropped what the undone bindings queued, a guard that
  failed left only wakes of undone bindings, and a catch unwind truncates.
  Not under continuation methods, whose cold method enters at any
  instruction boundary. `SHUMWAY_IL_HOIST_WAKES=0` tests at every goal, for
  measuring; `IlWakeHoistTests` compares both forms with Tier-0 on frozen
  variables bound by a head, a builtin, an inline unification, an
  if-then-else condition, a callee's last unification and a failing clause.
- **Stage 3 — retirement.** The nested drain (`RunWakeups`,
  `MetaCallInEngine`'s wake role) shrinks to what still needs it
  (`ReentrantSolve` keeps its documented once-semantics).

## Amendment (2026-12-30): the call that follows a load

Point 14 hands a retired method to Tier-0 at the wake test in front of the
goal after the builtin. Two cases had no such test.

- A clause that ends in a call, after a builtin that may load code, leaves
  the method by that call with no test of its own. The dispatch loop takes
  the mark at the call, where the method names itself no more, and made the
  call as the old code named it: `p :- consult(F), q.` raised an existence
  error for a `q` that F defines. The activation keeps the code a mark is
  for until the mark is taken (`RetiredArtifact`), and the loop's wake
  boundary at a call, the mark pending and no method on the stack, is the
  region's call boundary: the bytecode makes the call as the program makes
  it now. Nothing is added to a method, and the loop reads the mark only
  with wakes pending (point 15).
- `restore/0,1`, `restore_state/1` and `expand_term/2` change the program as
  a load does (the last one through the hooks it runs) and were not among the
  builtins that may change code: a compiled clause that restored a state went
  on in the code of the program it had replaced.

Tests: `CompiledClauseTests.AClauseGoesOnInTheProgramItChanges`, and
`CompiledClauseOnTheTierTests` on the wasm tier.

## Consequences

- `freeze/2`, `when/2`, and every `verify_attributes` hook gain full
  backtracking through their goals; the #51 examples answer as SWI/Scryer.
- The hot path is untouched: the inlined empty-queue check at every
  boundary is byte-for-byte what it was. The interrupt path allocates one
  environment frame where the drain allocated a register snapshot array —
  comparable cold-path cost. Verified by Van Roy/Blint A/B (back-to-back,
  per the phase-25 discipline) and `--alloc`.
- Wake ORDER within a batch is unchanged (queue order = freeze order);
  chained wakes change from "drained in a loop" to "fired at the driver's
  own boundaries", which preserves order for the deterministic case and
  must be pinned against SWI for the nondeterministic one.
- clp(FD)/clp(Z)/clp(B)/clp(R) propagators are deterministic wakes: their
  behaviour must be bit-identical. The dif battery (26), the clpz smokes
  (5), and the solver campaign suites are the regression net.
- Exceptions from woken goals propagate as ordinary exceptions through
  ordinary frames — the special nested-catch resolution
  (`ResolveNestedCatch`) stops being involved on this path.
- The debugger gains frames it never showed; the VSIX/DAP snapshot tests
  that count frames may need their expectations refreshed.
- Points 9 and 10 cost one predicted branch per builtin and per inlined
  call: under continuation methods the Van Roy set and Blint measured 0.99
  to 1.00 against the code without them (one process, ABBA, minimum over
  eight rounds). The handover is a rare path behind that branch, and the
  alternatives it pushes are stubs after the code of the cold method and of
  the delegates.

## Future (explicitly out of scope here)

- Running hooks against the still-unbound variable, re-establishing the
  binding afterwards — the original `verify_attributes` contract — which
  would lift the documented "attribute writes do not stick" limitation of
  the 3-arity hook bridge. The interrupt structure is the prerequisite; the
  trail/LUV interaction of unbind-rerun deserves its own ADR.
- Eliding the wakeup checks from IL emission for hook-less programs
  (the FUTURE note on `FlushWakeupsForIlCut` stands unchanged).
