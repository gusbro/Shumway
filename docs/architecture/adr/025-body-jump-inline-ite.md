# ADR-025: Body `jump` opcode + inline deterministic if-then-else (Tier-0)

## Status

Shipped ([Phase 33](../../history/phase-33-closure.md)).

Stages (a) + (c) + (b): the `jump`
opcode, interpreter dispatch, dispatch-site relocation, the ClauseCompiler
inline lowering behind `PrologEngine.EnableInlineIte` (default OFF), and the
Tier-1 IL describe/emit for the shape. Stage (b) specifics: the mid-body
`try_me_else` becomes an arity-0 IL choice point pushed with
`IlIteHelper.Resume` as its callback and the ELSE resume MARKER in the cursor
slot — on backtrack the engine invokes the callback, which parks the marker as
the PC (`ResumeAtReturnPc`) so the dispatch loop re-enters the delegate at the
ELSE label (the chunk-218 protocol; sentinel-patched in persisted bundles);
`trust_me` marks the ELSE label (the CP pop happened at backtrack time);
`jump` is an unconditional `br`. Each ITE consumes ONE resume cursor, counted
via its `jump` opcode (exactly one per ITE, never present in dispatch
skeletons). The try_me_else-chain describer now derives clause boundaries by
FOLLOWING dispatch operands (the old linear me-else scan would mis-read an
inner ITE as clause boundaries); the legacy SwitchedChain / IndexedAtom
recognisers and the region/inline detectors reject `jump`-bearing bodies
(such predicates still compile through the main shapes). Bring-up findings:
the emitter's Y-initialization tracking needed branch-aware
snapshot/restore/intersect (only one branch executes at runtime), and
validation surfaced the pre-existing HELPER-NAME COLLISION latent bug (see
the Phase 33 backlog), fixed alongside.

**Stage (d) — measured (boyer surfaced two more bring-up bugs first, both
fixed):** (1) the barrier was captured with `get_level` (B0) — any pre-ITE
body call RESETS B0, so the commit cut pruned a preceding generator's choice
points (lost solutions); fixed with the second opcode **`get_level_b`**
(`Y[slot] := RawInt(B)` — CURRENT choice-point top at the try point; the
helper form never saw this because the helper CALL re-establishes B0 at its
own entry). (2) the ITE barrier Y slot sits above the named permanents and
the live-Y trim analysis didn't count it — a pre-ITE call's env trim let the
condition's callee overwrite the slot (garbage barrier → CompactTrails
crash); fixed like the pre-existing deep-cut-slot rule.
**Results (deterministic SHUMWAY_PROFILE dispatch counts; heap cells and
CP/backtrack counts identical between forms):** Tier-0 opcodes
boyer **−5.8%**, ite-recursion **−13.5%**, disjunction+findall **−2.9%** —
the saved helper Call + head unification, as predicted. **Tier-1 (promoted):
boyer +17% min wall-clock (3 consistent interleaved-ABBA runs)** — the
region lowering of the HELPER form is already CP-free for the deterministic
commit, while the inline form pays a real `PushIlChoicePoint` + `Cut` per
execution; ite-recursion is parity. **Stage (e) verdict: default stays OFF.**
The flag is a documented win for Tier-0-only contexts (Native AOT, threshold
0); flipping it globally would regress promoted real programs. Follow-up:
teach the IL emit to skip the ITE CP when the condition is guard-only
(fail-label redirection to ELSE), which would make the inline form dominate
at both tiers — revisit the flip then. Measurement lesson (harness, not
engine): `Profiler.Reset()` is `[Conditional("SHUMWAY_PROFILE")]` — a
harness built WITHOUT the constant has its Reset calls silently stripped and
accumulates across runs (the first read was +194%/3× until a dispatch trace
showed ~52 clean opcodes; define the constant in the MEASURING project too).

## Context

At Tier-0, `(Cond -> Then ; Else)` and plain disjunction `(A ; B)` lower via
`MetaTransform` to a **synthesized helper predicate** (`$shum_disj_N`) reached by a
full `Call`: the helper's 2-clause dispatch pushes a choice point
(`try_me_else`/`trust_me`), the host's free variables are marshalled through
the helper's head, and a deterministic if-then-else pays a call + CP + return
per execution.

Phase 29's region compilation fixed exactly this in **Tier-1 IL** — the
chunk-418 validation found the `(C->T;E)` lowering was the real lever (~2× on
ITE-recursion, qsort −22%, boyer −15%). The Tier-0 interpreter still pays the
helper shape, and the Arity-compat workload uses `;`/`->` directly (Blint hid
it behind user-defined `ifthen/2`, which is why the Phase-26 Blint comparison
declared it out of scope).

The classical inline lowering needs an **unconditional intra-predicate branch**
in body position — an opcode Shumway's WAM does not have (adding a top-level
opcode is a stop-and-propose decision per [the decision policy](../decision-policy.md); hence this ADR).

## Decision (proposed)

### 1. One new opcode

- **`jump <target:int32>`** — unconditional branch to an absolute code address
  (same operand convention as `try_me_else`). Numbered at the end of the dense
  dispatch block per the chunk-429 contiguity policy. No engine state touched:
  `Pc = target`.

### 2. Inline lowering in `ClauseCompiler`

For a body `(Cond -> Then ; Else)` whose parts are conjunctions of plain goals
(no internal `!` needing the chunk-408 barrier threading, no nested
disjunctions — those keep the helper), emit **in the host clause**:

```
get_level Yk          ; capture the barrier for the ITE's own CP
try_me_else ELSE      ; arity-0 CP — the else-branch resume point
<Cond>                ; compiled inline (real WAM, real indexing)
cut Yk                ; commit: pop the ITE CP (ISO ->/2 semantics)
<Then>
jump END
ELSE: trust_me        ; pop the CP on the else path
<Else>
END:  ...rest of the clause body
```

Plain `(A ; B)` is the same without `get_level`/`cut` — both branches stay
reachable on backtracking, `trust_me` pops the CP on entry to `B`.

**Variable discipline (the key simplification):** any variable the `Else`
branch (or the post-ITE continuation) needs is classified as crossing a chunk
boundary at the ITE — exactly as it is today when the branch is a helper call —
so it lives in a **Y slot**, and the ITE's `try_me_else` CP can be pushed with
**arity 0** (no X registers to save/restore). No new CP machinery.

### 3. Both tiers must understand the shape

The same bytecode feeds Tier-1, so `IlPredicateCompiler` must describe + emit
the new shape **before** the compiler starts emitting it (otherwise predicates
with body-ITE would LOSE IL promotion — a regression against today's
helper form, which IL compiles and regions optimize):

- `jump` → an unconditional `br` to the target's label (trivial);
- mid-body `try_me_else`/`trust_me` → the existing IL choice-point machinery
  (`PushIlChoicePoint` + a resume cursor at ELSE), the same pattern the clause
  chains already use;
- `cut Yk` → existing deep-cut emission.

Rollout order: (a) opcode + interpreter case + disassembler; (b) IL
describe/emit for the shape, gated OFF in the WAM compiler; (c) flip the
compiler lowering ON behind a flag; (d) A/B against the helper form (`--alloc`
+ interleaved wall-clock per the measurement discipline); (e) default ON,
remove the flag.

## Consequences

- Deterministic ITE at Tier-0 drops a Call + helper dispatch + head
  unification per execution; the CP push remains (semantically required) but is
  arity-0 and popped by `cut`/`trust_me` without the retry chain.
- `MetaTransform` keeps the helper path for: branch cuts (chunk-408 barrier),
  var/non-callable conditions, and nested disjunctions — the inline form is an
  opportunistic fast shape, not a replacement.
- One-time consumers to update: interpreter dispatch (one case), OpcodeTable,
  `shumway-disasm`, IL describe/emit, region-member eligibility (a body-ITE
  member is still region-eligible — the IL side lowers it natively anyway).
- Risk: the permanents/chunk-model interaction (Y-classification at the ITE
  boundary) must match what the helper call implies today — the discipline in
  §2 keeps it identical by construction. The Phase-25 chunk-model failure arc
  does NOT apply (no X-register lifetime extension is attempted).

## Amendment (2026-12-30): a goal argument compiled in place runs as called

`\+/1`, `call/1`, `findall/3`, `forall/2`, `catch/3` and the control
constructs compile their goal arguments in place. ISO 7.6.2 converts such a
goal to a body when the construct is called, with the bindings its variables
have then: a variable in a goal position stands for the goal it is bound to,
so with `X = !` the cut of `\+ (X, fail ; q)` commits the disjunction, and a
goal with a number in a goal position raises `type_error(callable, _)` for
the whole goal before any part of it runs. In place, the variable is
`call(X)`: the cut is local and the goals before the number run.

- The two differ for few values of the variable, so a goal argument with a
  variable beside other goals is compiled twice behind a guard:
  `( '$runs_as_called'(X, Place) -> <in place> ; <the construct on call(Goal)> )`.
  The guard holds when the value of X runs as `call(X)` what it would run as
  a part of the construct: no number in a goal position, no `!` where a cut
  would reach the construct, and no if-then-else condition left of a `;`.
  A goal argument with no such variable is compiled as before, with no
  guard.
- A variable that is the first goal of the argument, under conjunctions
  only, has no guard. Nothing of the argument ran before it, so a cut in it
  reaches what the cut of `call(X)` reaches, and it is no condition. The one
  difference left is the culprit when its value does not convert, which is
  the whole argument and not the value. So it is compiled as
  `'$call'(X, Whole, V1, ..., Vk)`: `Whole` names a helper of the clause,
  `Whole(V1, ..., Vk, X) :- call(Goal)`, with `Goal` the argument as written
  and `V1..Vk` its other variables. The dispatch runs X as `call/1` does,
  and calls the helper only when X does not convert, which raises the error
  of the whole goal. A call that succeeds pays for the extra registers and
  no test in the clause. The wasm tier takes it as it takes `call/1`: a goal
  that is a predicate is called inside the module, and the rest step aside
  to the host. A variable that is also a goal elsewhere in the argument, or
  an argument with more than six other variables, keeps the guard.
- The culprit of a goal that does not convert is the goal as the program
  wrote it. Its parts were compiled as goals of their module, under the names
  they are stored by and with a module tag on each variable goal. The error
  names each predicate of a loaded module by its own name and carries no
  tag: `G = 1, call((G, own(3)))` raises
  `type_error(callable, (1, own(3)))`.
- `forall/2` and `catch/3` guard their first argument. The recovery of a
  `catch/3` becomes a body once the ball has bound its variables: one with a
  variable goal runs as `call(Recovery)`, and a cut in a branch of a recovery
  written in the clause cuts the recovery.
- A goal that is a list calls `'.'/2`, which consults the files it names, on
  both tiers; `call([a])` is no `type_error`.
- The result of `findall/3`, `bagof/3` and `setof/3` is checked before the
  goal runs, in place as in the prelude's clause: a result that is no partial
  list raises `type_error(list, _)`.
- A construct gives a cell to every variable that first occurs in one of its
  branches, whichever branch runs: `( a *-> X = X ; b ), Y = X` left X with no
  cell.

Tests: `GoalConversionConformance`, and `GoalShapeTests`
(`GoalShapeOnTheTierTests` on the wasm tier), which compare random clause
bodies with a model of the constructs written apart from the engine,
interpreted and compiled. The conformance suite runs each goal three ways
(`SHUMWAY_GOAL_FORM`): as a query, as the body of a clause, and as that
clause compiled.

## Alternatives considered

- **Mandatory link-time unfold of the helpers** (extend `MetaWrapperUnfold`):
  removes the cross-module call but still leaves the helper's own clause
  dispatch + CP chain; doesn't reach consult-time-only programs (REPL, plain
  `ConsultString` embedding). Weaker win, similar IL-side work.
- **Superinstruction fusing Call+helper**: does not remove the head
  marshalling or the second clause's retry chain.
