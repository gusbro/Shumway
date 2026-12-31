# ADR-031: Delayed choice point (CP-free guard commit)

## Status

Shipped (default on) ([Phase 33](../../history/phase-33-closure.md); five widening rounds).

The delayed choice point landed as a **Tier-1 codegen
recogniser** (`IlPredicateCompiler.TryGetCpFreeGuard`), not the originally
sketched clause→ITE AST fold (proven a structural no-op — see Investigation).
A non-last chain clause of the shape `Head :- Guard, !, Body.` is emitted
WITHOUT its entry `PushIlChoicePoint`: guard failure branches to the next
clause (directly, or through a restoring stub), and the commit tears down
nothing. The lazy choice point (materialised at the commit only under pending
attribute wakeups, carrying the clause-entry marks) preserves the attvar-hook
semantics without paying for a CP anywhere else.

## Consolidated state (what ships, per tier)

| Tier | Guard contents | Machinery | Measured |
|------|----------------|-----------|----------|
| A | `a_int_cmp` comparisons | pure branch, zero restore | **2.6×** (guard-fail loop, 30 M) |
| B | unify family (`get_*`/`unify_*`), reg moves, staging (`put_variable_y`/`put_structure`/`put_list`/`put_pstr`), `a_int_bin`, det builtins | 4-int snapshot (`BeginIlGuard` HB raise, `FailIlGuard` restore), argument-register save | **~1.8×** (binding loop); Blint 58 clauses |
| G (leaf) | call to a single-clause leaf | chunk-69 forced inline — callee failure is a direct branch | ~2× (guard-call loop) |
| G2 | call to a multi-clause / self-tail-recursive fail-direct callee | sequential-alternative-chain inline + in-place loop; per-alternative untrail (callee-entry marks + NESTED HB raise); framed clauses get deallocating fail stubs | ~10% (5-elem walk loop) |
| G2+cuts | callee-internal neck cuts | clause split at the first cut: pre-cut fails → next alternative, post-cut fails → exit the callee; det callees (all-non-last-cut) may sit MID-guard | **~15%** (classify loop); Blint 63 accepted |
| G3 | callee bodies calling OTHER fail-direct predicates | recursive describe (visiting set — mutual recursion rejected; nested det-or-before-cut rule; `FailDirectMaxTotalBytes` = 1536 budget); the emit recursion was structural | runtime-only win (file-level census unchanged, as predicted) |

**Soundness rules discovered en route** (each with a regression test):
first-argument det is mode-dependent (ADR-030 lesson, applies here too); a
MULTI-solution callee must be det or immediately before the commit cut; a
partially-matched callee alternative must be untrailed (callee-entry marks —
and guard-staging fresh vars need the NESTED HB raise to trail at all); a
self-tail recursion must be in the last clause or cut-committed.

**Sizing instruments:** `shumway-disasm --cpfree` (per-file TSV + `CPFREEOP`
guard-op ranking + `CPFREESH` shape-detail), `shumway-link --verbose`
optimization summary, `SHUMWAY_CPFREE_STATS=1` (runtime promotion). Corpus
(556 files, 10 011 cut-shaped chain clauses, file-level view): 479 accepted;
residual buckets: unresolved 6 617 (cross-FILE — resolves at link/runtime),
shape 941 = "ranges" (callee dispatch layouts the describers cannot decompose:
ADR-027/028 sub-switches, var-bucket try/retry chains — the next
describe-coverage widening if pursued), callee-cut residue 1 012 (deep cuts ⇒
calls ⇒ G3-class), guard-op 651 (head ops before allocate), G3 256, caps 187.
Blint runtime (whole-program calleeMap): **63 of 129 cut-shaped clauses
(≈49%) CP-free**. Caps verdict: 187 (1.9%) does NOT justify raising
`FailDirectMaxClauses`; when data justifies it, the raise MUST ship with a
proper IL switch emission, never a wider linear chain.

Original phase-1 measurement: the guard-fail recursive hot loop
(`loop(N):-N=<0,!. loop(N):-M is N-1,loop(M).`, 30 M iterations, Tier-1
promoted, ABBA min-of-N same session) runs 2.6× faster (≈133 ns → ≈46 ns per
iteration); boyer/qsort/tak/nreverse never regressed across the rounds. Gate
at consolidation: Embedding 2954 / Compiler 351 / Core 436 / Interpreter 105 /
ISO 277.

## Phase 1 implementation (2026-07-09)

- **Recogniser** `IlPredicateCompiler.TryGetCpFreeNeckCutGuard`: the clause
  byte range is `[a_int_cmp | Meta]* ; neck_cut ; …` — a frameless guard of
  **non-binding, non-allocating, register-preserving** integer comparisons
  committing via a neck cut. Those three properties are what make the direct
  fail-branch sound: the guard mutates NO engine state (no bindings → nothing
  to untrail; no allocation → no heap reset; no register writes → the next
  clause sees the entry arguments), so failing into the next clause needs no
  restore at all, and the skipped choice point's job is fully covered.
- **Emission** (both `EmitTryMeElseChainBody` and the region
  `EmitRegionMultiClauseMember` — runtime promotion AND persisted bundles):
  the clause is emitted as three `EmitClauseBody` slices — guard prefix with
  `failLabel := next clause's label`, then `EmitCpFreeGuardCommit`, then the
  post-cut body with the normal fail label. No changes to `EmitClauseBody`
  itself and none to the Engine.
- **The wakeup caveat → the choice point is materialised LAZILY.** The
  standard emit flushes attribute wakeups before a cut, and a failing hook
  must have the clause CP to backtrack into. `EmitCpFreeGuardCommit` checks
  `Engine.HasPendingWakeups` (one field read): fast path (every non-attvar
  program) → just `engine.NeckCut()` (a runtime no-op unless self-tail-loop
  body CPs exist, where it must prune exactly as today); rare path → **push
  the skipped CP here**, then flush + cut exactly as the standard emit. The
  lazy push is state-identical to an entry push because the guard changed
  nothing. This is the "delayed choice point" in its purest form.
  With continuation methods a wake point inside the prefix, or at the
  proceed of a fail-direct callee with clauses left, pushes it the same way,
  with the callee's own choice point over it, and the interpreter runs the
  rest of the activation from there (ADR-049 point 10).
- **Gate lever:** `IlPredicateCompiler.CpFreeGuardCommit`
  (`SHUMWAY_CPFREE_GUARD=0` disables) — the A/B was run with the same binary.
- **Tier-0 unchanged** (measured flat, as expected — the CP cost being
  removed is Tier-1's push + `TryBacktrack`/`PopIlChoicePointAndRestore`
  round-trip per guard failure).
- **Case B SHIPPED (2026-07-09) — binding guards (tier B).** The recogniser
  accepts the head-unification / `=/2` op family in the guard prefix
  (`get_atom`/`get_integer`/`get_value_x`/`get_structure`/`get_list`/
  `unify_*`…, plus the register-writing moves `get_variable_x`/`put_value_x`/
  `unify_variable_x` gated on target ≥ arity so the entry argument registers
  survive). These BIND and allocate, so the clause carries a 4-int snapshot:
  entry emits `Engine.BeginIlGuard()` (sets `HB := heapTop`, so every guard
  binding to a pre-existing variable is trailed — closing the untrailed-young-
  binding hole) plus the two trail tops and the heap top into IL locals; guard
  failure lands on a restore stub — `Engine.FailIlGuard` (untrail to the marks,
  heap reset, HB restore, pending-wakeup clear) — before branching to the next
  clause; the commit restores HB via `Engine.CommitIlGuard` and compacts
  what the guard trailed for cells past that HB, from the guard's two trail
  marks, as the cut of the skipped choice point does (a cut with no choice
  point to pop compacts nothing; without this, deterministic code that keeps
  committing guards grew both trails, and the heap they reference, without
  bound). The rare
  pending-wakeups path materialises the lazy CP via
  `Engine.PushIlChoicePointWithMarks`, which overwrites the four restore slots
  with the CLAUSE-ENTRY marks — so a failing attribute hook backtracks into a
  CP that undoes the guard's own bindings (verified by a clpfd test: an
  attvar bound out-of-domain in the guard fails the hook at the commit flush
  and falls to the next clause with the domain intact). Four small Engine
  additions (`BeginIlGuard`/`CommitIlGuard`/`FailIlGuard`/
  `PushIlChoicePointWithMarks`), no invariant changes. **Measured (same
  binary, `SHUMWAY_CPFREE_GUARD` A/B, ABBA min-of-N, Tier-1 promoted): the
  binding-guard recursive loop (`bloop(N):-N=0,!. bloop(N):-M is N-1,
  bloop(M).`, 30 M iterations) runs ≈1.8× faster (min 2112 ms vs 3613 ms);
  qsort min-of-12 1013 vs 1079, nreverse 944 vs 1036 (≈6–9% in favour); boyer/
  tak parity.** Gate green: Embedding 2914 / Compiler 351 / Core 436 /
  Interpreter 105 / ISO 277. Corpus sizing (`--foldcensus` guard classes):
  tier A+B cover the comparison (0.3%) + binding-unify (6.8%) fold-candidate
  guards.
- **Case G SHIPPED (2026-07-09) — guard CALLS to inlinable leaf callees (plus
  cases E and F for free).** `p(X) :- check(X), !, …` (91.9% of fold candidates
  have a user-call guard). Instead of the originally-sketched fail-continuation
  threading, the shipped mechanism is **forced inlining**: the recogniser
  accepts a FRAMED clause (`allocate_get_level; get_variable_y*; staging;
  call; cut slot`) whose every `Call` resolves through the calleeMap to an
  **inlinable single-clause leaf** (`IsLeafPredicate` /
  `IsInlinableLeafRule` — no frame, no CPs, no user calls, det builtins only);
  the guard slice is emitted with `forceLeafRuleInline` so the chunk-69 inline
  path emits the callee's body IN PLACE — its failure is then a direct
  `BranchIfFalse` to the guard's restore stub. Fail-direct without any new
  control machinery; no `DeterminismAnalysis` plumbing needed for this tier
  (an inlinable leaf is trivially det). Also accepted in guards:
  **deterministic non-meta `CallBuiltin`** (type tests, `==` — the old case E,
  34 preds) and **`a_int_bin`** (`is/2` fast lane — case F); both already fail
  via a direct branch. The clause carries the tier-B snapshot plus an
  **argument-register save** (staging and callee temps clobber A0..arity-1 —
  saved in Cell IL locals, restored in the stub) and the stub **deallocates
  the frame**; the lazy CP gains a fifth entry mark (`entryE` patched into
  CpCe) because the frame moved E before the commit. In regions the guard
  slice is emitted with `regionCtx: null` (bypassing the region `br`-call
  whose failure would go to the region fail label — past the clause) and the
  plan's forward-resume cursors for the inlined calls are marked dead;
  `localSalt` threading fixes the pc-named-local collisions this introduces
  (also fixing a latent collision in the gated-off `SHUMWAY_INLINE_RULES`
  path). **Measured (fresh Release, same binary, `SHUMWAY_CPFREE_GUARD` A/B,
  ABBA min-of-N, Tier-1): guard-call recursive loop 30 M iters min 3093 ms vs
  6055 ms (≈2×); boyer min-of-8 627 vs 866 (−28% — boyer's guard shapes now
  fire); qsort/tak/nreverse parity.** A stale-binary lesson en route: the
  first Release rebuild silently failed (`EngineEGetter` was `#if DEBUG`-only)
  and the cross-process `PreludeIlBakeTests` caught the resulting
  `MissingMethodException` — the getter binding is now unconditional. Gate
  green: Embedding 2923 / Compiler 351 / Core 436 / Interpreter 105 / ISO 277.
- **G2 SHIPPED (2026-07-09) — fail-direct multi-clause / self-tail-recursive
  callees.** `TryDescribeFailDirectCallee` proves a callee **emits zero choice
  points**: every clause frameless (or `allocate`-first / `deallocate`-before-
  tail framed), body ops in the non-CP whitelist (unify family, integer
  arithmetic, register moves, det non-meta builtins — no user calls, no cuts),
  terminator `proceed` / `deallocate_proceed` / a SELF-tail `execute`; clause
  ranges recovered from the chain/indexed describers, capped (≤ 4 clauses,
  ≤ 512 bytes). This is the bytecode-level counterpart of ADR-030's
  determinism proof, strengthened from "det" to "CP-free" — which is what
  fail-direct actually requires (a det callee with TRANSIENT CPs still exits
  through the engine's backtracking on exhaustion). The guard-slice emission
  (`EmitFailDirectCalleeInline`) inlines the callee as a SEQUENTIAL alternative
  chain: clause i's failure branches to clause i+1 — restoring the callee's
  entry argument registers first, since a partial match clobbers them
  (`unify_variable_x` writes the arg bank) — and the last clause's failure
  branches to the guard's restore stub; a framed clause's mid-body failure
  detours through a deallocate-then-fail stub; the self-tail `execute` becomes
  a branch back to the inlined entry with a throttled cancellation poll
  (`Engine.BacktrackSafePoint`) but **no heap-GC safe point** — a collection
  would move the heap under the guard's snapshot locals, so allocation during
  the walk grows the heap until the guard exits (tier-B acceptance). The
  callee's own dispatch machinery (which would push CPs) never runs — the
  sequential chain replaces it, sound because indexing is only an optimisation.
  **Why not the dynamic fail-continuation:** IL locals die when the dispatch
  loop re-invokes the region delegate (CP-pop re-entry, the wakeup lazy-CP
  path), so a run-time continuation needs an engine-level continuation stack
  with catch/3 interplay — an ADR-worthy backtracking-model change, not
  attempted; the static inline covers the dominant validator shapes without
  it. **Measured: 3 M iterations of a 5-element `allpos` guard walk: min
  2297 ms vs 2544 ms (≈10%; the walk itself dominates — the saved CP+cut
  amortises over the calls); Van Roy sweep parity.** Gate green: Embedding
  2929 / Compiler 351 / Core 436 / Interpreter 105 / ISO 277.
- **Deferred — beyond G2:** callees needing a TRUE dynamic fail-continuation
  (transient CPs, non-tail body calls, mutual recursion, > 4 clauses) — the
  engine continuation-stack design (ADR-032, soft-rejected; ADR-033 shipped
  the same-method prototype); a_eval comparison guards (1 corpus pred).
- **INDEXED BUCKETS SHIPPED (default ON; `SHUMWAY_CPFREE_IDXBUCKET=0`
  disables) — the arc's largest extension.** Indexed predicates were 100%
  invisible to the chain-driver machinery; the census
  (`SHUMWAY_CPFREE_IDXCENSUS=1`) sized them at test/ 20 934 bucket-CP nodes /
  14 294 cut-shaped / 6 359 recognizer-acceptable (testGen 35 182 / 20 962 /
  7 445) — ~9-12× everything the chains accept. Mechanism ("lazy bucket
  CP"): a chain node whose clause is an accepted guard skips its
  `PushIlChoicePoint` — it stores the next node's ENGINE cursor in a
  per-member IL local (`idxnext`, −1 for a chain tail) and branches to the
  clause's ONE shared guard block; guard failure restores and dispatches on
  the local (an IL `switch` over the method's cursor labels — the −1
  sentinel falls through the unsigned switch to the method fail), replacing
  the push + engine round trip. That switch is emitted once per method and
  every guard's failure branches to it; in a region, once per region, on a
  cursor local each member stores its `idxnext` into. A switch in every
  guard made the flow graph quadratic in the clauses: the JIT took 17 s
  on a table of 500 facts, 0.5 s with the one switch. The rare paths (pending-wakeup lazy CP,
  ADR-034 staleness fallback) materialize the skipped CP FROM the local,
  skipping the push on the sentinel. ONE local per indexed member suffices:
  its live range is [node entry → guard resolution] and fail-direct guards
  never re-enter a node (an indexed callee is not fail-direct-describable),
  so the windows cannot nest — if guards ever accept indexed callees this
  must graduate to the ADR-033 continuation stack. Var-head clauses (one
  node per chain) share the guard block; only the 1-instruction cursor
  store is per-node. **Whole-program links: test/ 724 → 2 796 accepted
  (tierB 253 → 2 065 — the dispatch-then-validate idiom), testGen/ 601 →
  3 014 (5×); bundles +9-12% (the shared guard blocks + stubs).**
  **A/B (same binary, ABBA ×4, min-of-4, `SHUMWAY_IL_PROMOTE=32`): a 20 M
  iteration dispatch-then-validate loop (3-guard bucket; ~0.56 guard fails
  plus one always-saved entry push per iteration) runs 4 353 vs 6 860 ms —
  1.58× end-to-end, ~1.7× on the loop net of constant startup; every ON
  sample beat every OFF sample.**
  **Shipped with a LATENT CASE-B/G FIX the extension exposed
  (`Chunk339Tests` / clpfd): the lazy-CP rare path pushed the CP with the
  CURRENT registers — already clobbered by the guard's staging
  (`choose(X,[V|_]) :- X = V, !.` clobbers A1 via `unify_variable_x`); a
  failing wakeup hook then backtracked the next clause/node into staging
  values. `Engine.SetTopCpArgRegister` now patches the CP's saved args back
  to the clause-entry values (the cf_r locals) right after the push —
  chain drivers had the same hole, unhit because no chain-shaped test
  clobbered args under a failing wakeup.**
- **Known emission-quality debt — the inlined callee is a LINEAR chain, not an
  IL switch.** `EmitFailDirectCalleeInline` tries the callee's clauses
  sequentially (nested test-and-branch), discarding the callee's own index.
  With the current caps (≤ 4 clauses) the linear scan is fine; **if the
  `RejectCalleeCaps` statistics ever justify raising the caps, the raise MUST
  come with a proper IL `switch` emission** (dispatch on the bound argument's
  tag/key, like the indexed-dispatch emit does) — inlining a wide callee as a
  linear chain would regress exactly the predicates the raise targets.

## Original investigation (the fold that was NOT the answer)

Recognise the multi-clause `p :- Guard, !, Body.  p :- Rest.` shape
and fold it to `p :- (Guard -> Body ; Rest)`, routed to the **CP-free** region-
helper lowering, so a committing guard **never pushes** the clause-selection
choice point the cut would otherwise tear down. Targets hot Tier-1 recursion
(`!, tailCall`).

## Investigation (2026-07-09)

- **Sizing (`--foldcensus`, `ClauseFold` recogniser).** Over the 556-file Arity
  corpus: **3 581 fold candidates = 11.6% of 30 820 predicates** (7 183 clauses),
  of which **3 321 (93%) have trivial var-heads** (fold with a plain variable
  rename, no head-argument threading) and 260 need threading (`max(X,Y,X)`-style
  repeated-var heads). Size is real.
- **The fold-through-existing-machinery is a structural no-op — proven by
  disassembly.** With `EnableInlineIte = false` (the default), MetaTransform
  lowers `(Guard -> Body ; Rest)` to a helper `$shum_disj :- Guard, !, Body. $shum_disj :-
  Rest.` The disassembly of the folded form is:
  - `p/1` → `execute $shum_disj_1` (a 5-byte trampoline), plus
  - `$shum_disj_1/1` → **byte-for-byte identical** to the original multi-clause `p/1`:
    `try_me_else ELSE; allocate_get_level; …; call; cut; …; ELSE: trust_me; …`.

  So routing the fold through the existing helper path just **moves the same
  `try_me_else`+`cut` into a helper and adds a call indirection** — the CP is
  still pushed and torn down. There is **no CP-free region-helper lowering for
  this shape today**; the ADR's premise ("route to the CP-free lowering")
  assumed one exists, but it does not. The inline path (`EnableInlineIte = true`)
  is the one ADR-025 measured *losing* (+17% boyer) precisely because it too
  pushes an arity-0 IL CP.
- **Consequence — the fold is unnecessary; the lever is codegen.** Since the ITE
  helper is byte-identical to the multi-clause form, a CP-free emission for the
  `Guard, !, Body / Rest` shape would apply **directly** to the multi-clause form
  (recognise it in `ClauseCompiler` / the region IL emit and redirect the guard's
  fail label to the else clause instead of emitting `try_me_else` + `cut`). The
  AST-fold step is a red herring; the whole win is the new CP-free codegen, which
  is exactly ADR-025's deferred step-3 follow-up. That is a Tier-1 region-emit
  change (a **major decision** per [the decision policy](../decision-policy.md)), high-risk (ADR-025's measurement
  warns the naive version regresses), and gated on a back-to-back A/B beating the
  plain `try_me_else`-chain-plus-cut.

**Decision pending:** invest in the CP-free guard-commit codegen recogniser
(the real ADR-031), or defer with this finding recorded. The `ClauseFold`
recogniser + `--foldcensus` sizing tooling are committed regardless.

---

The decisive risk — the inline ITE lowering was measured to *lose* in Tier-1 — is
addressed by mandating the CP-free lowering and validating with a benchmark
before commit.

## Context

For `p :- Guard, !, Body.  p :- Rest.`, WAM pushes the clause-2 choice point at
clause 1's `try_me_else` — **before** `Guard` runs — and the `!` removes it once
`Guard` succeeds. So every committing call pays a `PushChoicePoint` +
`Cut` (Tier-0) or `PushIlChoicePoint` + `engine.Cut` (Tier-1) for a choice point
that never survives. This is the classic *shallow-backtracking* / *delayed choice
point* opportunity.

`!, tailCall` (a cut immediately guarding the final recursive call) is the base
of deterministic recursion in the Arity corpus: **6 626 clauses = 36.2% of all
tail-call clauses, 9.2% of all clauses** (ADR-029 census). It runs hot, so it
promotes to Tier-1 — which is where the CP push/teardown cost actually lands.

This is the complement of ADR-030: there the cut sits in the *last/only* clause
(no clause CP → redundant → elide); here the cut sits in a *non-last* clause and
genuinely commits clause selection — the CP is real, so we must restructure so it
is never pushed rather than remove the cut.

## Decision

Fold the shape at compile time:

```
p(H1) :- Guard, !, Body.
p(H2) :- Rest.
              ⟶       p(A) :- ( Guard' -> Body' ; Rest' ).
p(Hk) :- ...
```

and compile the resulting `(Guard -> Body ; Rest)` through the **CP-free
region-helper** lowering (ADR-025's measured finding: the region lowering of the
helper form is **already CP-free for the deterministic commit**, whereas the
*inline* ITE form pays a real `PushIlChoicePoint` + `Cut`). The guard becomes a
conditional whose failure branches to the else **without** a clause CP ever being
pushed; on guard success the commit is structural (no cut opcode at all).

### Soundness of the fold

`p :- Guard, !, Body.  p :- Rest.` is **semantically** `(Guard -> Body ; Rest)`
**regardless of `Guard`'s determinism**: the `->` provides exactly the
once-commit the `!` gave (commit to `Guard`'s first solution and to this clause),
and on `Guard` failure the `->` backtracks — undoing `Guard`'s bindings — before
running `Rest`, matching the clause-tried-next semantics. So the transform needs
**no** determinism analysis (unlike ADR-030).

Constraints:
- **Head folding.** Clauses whose heads are distinct variable-argument patterns
  (`p(X):-…` / `p(Y):-…`) fold trivially into one head `p(A)` with the args
  threaded into the body. Heads with *different structure*
  (`p(f(X)):-…` / `p(g(Y)):-…`) are already separated by first-argument indexing
  and the cut is not doing cross-clause selection there — such predicates are
  **not** folded (indexing already gives the deterministic dispatch).
- **Shape.** Only the leading `Guard, !, Body` + trailing else(s) shape is folded.
  A `!` deeper in the body, multiple cuts, or a first clause without a leading
  cut-committed guard are left as-is.
- The fold is applied where it strictly helps: a predicate whose clause selection
  is *already* deterministic via indexing gains nothing and is skipped.

## Risk and why it is prototype-gated

ADR-025 stage (d) **measured the inline ITE lowering LOSING in Tier-1** (`boyer`
+17% min wall-clock, interleaved ABBA) precisely because the inline form pushes an
arity-0 IL choice point and pays `PushIlChoicePoint` + `Cut`, while the region
helper is CP-free. So the win of this ADR exists **only** through the CP-free
lowering; naively feeding the fold to the inline path would reproduce that
regression. ADR-025's own follow-up — "teach the IL emit to skip the ITE CP when
the condition is guard-only (fail-label redirection to ELSE)" — is the mechanism
that makes the folded form CP-free at Tier-1.

Therefore this ADR is **prototype-first**: implement the fold, route to (or
build) the guard-only-CP-free lowering, and A/B on a cut-guarded recursive
benchmark **back-to-back same session** ([[wallclock-ab-must-be-back-to-back]])
before committing the default. If the CP-free lowering does not beat the plain
`try_me_else`-chain-plus-cut on Tier-1, the ADR is rejected with the measurement
recorded (the ADR-021 / ADR-026 discipline: measured ceiling, not speculation).

## Corpus impact

`!, tailCall` = 6 626 clauses (ADR-029 census). The **foldable** subset is the
multi-clause form (a `Guard,!,tail` first clause with a following else clause) —
a census refinement (`--census` extension, or a dedicated pass) will size it
before implementation; the single-clause `!, tailCall` cases are ADR-030
territory (redundant-cut elision) not clause-folding.

## Implementation plan (prototype order)

1. A recogniser for the `Guard, !, Body / Rest` multi-clause shape (var-arg heads;
   skip indexing-separated / deep-cut / multi-cut shapes).
2. The fold to `(Guard -> Body ; Rest)` with head-arg threading, feeding the
   existing `MetaTransform` / ADR-025 ITE lowering — but forced onto the **region
   / CP-free** path.
3. The guard-only-CP-skip in the IL emit (ADR-025 follow-up): when the ITE
   condition is a deterministic guard, redirect its fail label to ELSE instead of
   pushing an IL choice point.
4. A/B measurement (Tier-1 promoted, ABBA, min-of-N) on a cut-guarded recursive
   benchmark; deterministic CP-count drop as the structural metric.
5. Decide the default from the measurement.

## Verification

- Semantic differential: the folded predicate yields identical solutions and
  backtracking to the original clause form (including guard-failure → else, and
  guard with multiple solutions committing to the first).
- Deterministic CP-count: the folded form pushes **zero** clause-selection CPs on
  a committing call (the structural proof of the win).
- Tier-1 wall-clock A/B beating the plain chain-plus-cut — the go/no-go.
- Full five-project gate.

## Alternatives considered

- **Delay the CP in the WAM chain directly** (emit the guard, then push the
  clause CP only on guard success): this *is* the ITE lowering expressed in WAM;
  folding to `(->;)` reuses the existing, tested ITE machinery rather than a new
  chain-emit mode.
- **Do nothing at Tier-1, rely on indexing**: where the guard is a first-arg
  test, ADR-028 indexing already gives deterministic dispatch (no CP, cut
  redundant → ADR-030). This ADR targets the residual: guards that are *not*
  first-arg tests (`X > 0`, a call), which indexing cannot discriminate.

## Related

ADR-025 (inline ITE + the CP-free region finding + the guard-only-CP follow-up —
the direct foundation); ADR-030 (redundant-cut elision — the last-clause
counterpart); ADR-028 (indexing handles the first-arg-test guards); ADR-021 /
ADR-026 (measured-ceiling discipline for rejecting/accepting); [[tier1-register-cost-poc]].

## Amendment (2026-11-11): head facts

A non-last clause that is its head alone (head-unification ops and type
tests, then `proceed`, no call) runs that head as a tier-B guard with no
entry choice point. A head that fails is undone (`FailIlGuard`) and the
next clause runs having pushed nothing. A head that matches cannot commit,
since the clauses after it are still alternatives: it pushes the skipped
choice point then, with the clause-entry marks
(`PushIlChoicePointWithMarks`, the rare path's), so a backtrack into it
undoes the head as the clause's own choice point would have, and goes on to
its `proceed`. At an indexed bucket's tail there is nothing to push, and the
guard commits. The recognizer takes this shape only from the emission sites
that ask for it (`allowKeepAlternative`); the census and the fail-direct
analysis see the cut-shaped guards as before.

The case that motivated it is member/2's helper, `'$member3'(_, X, X)`:
first-argument indexing leaves a choice point on every element but the
last, and in a scan most elements fail the head. On a chess sample program,
member/2 tried 20.7 million elements in one run, 3.5% of
them matching. A scan of a 30-element list with the prelude's member/2, every
element failing, runs 14 to 18% faster (A B B A, processor capped). The chess
run gains 2 to 6%, inside its own run-to-run spread of about 5%: what is left
of member/2 there is the head unification itself, which binds the pattern's
variables before it meets the argument that fails.

In a region the choice point a match pushes is the region's own: a WAM
choice point whose BP is the resume marker of the next alternative
(`PushChoicePointWithMarks`, ADR-058), so the region resumes it in place as
one it pushed, and a choice point left when the region's code is retired
belongs to the region. An indexed member knows its next node at run time;
the marker is chosen by comparing it with the clause's nodes, each marker
written as a constant so a persisted region patches it. A method keeps the
helper push. At runtime a multi-clause root compiles as a region of one, so
both forms run: regions for the program's code, methods for the libraries'
baked IL, the prelude's member/2 among them. The wasm tier has no CP-free
guards yet. `SHUMWAY_CPFREE_HEADFACT=0` turns it off;
`SHUMWAY_CPFREE_STATS=1` counts it. Tests: `Adr031HeadFactTests`.

A guard whose first instruction is `get_value_x` looks at its two cells
before it opens (`EmitGetValueSurelyFails`), and a head that cannot match
goes to the next clause with no snapshot, no unifier call and nothing to
undo. Each cell is followed one reference at most. A value further away, the
same cell, a variable, an attributed variable or a packed string on either
side go on to the guard, so bindings and wakeups are the unifier's as before.
Two cells of different tags, two distinct atoms or small integers, or two
compounds of different functors reject. Two compounds of one functor are
compared again in their first arguments, two levels down at most whatever
their arity: further than that the look would walk the terms the unifier
walks, and an out-of-line clash test that did so cost more on the heads that
match than it saved. Each case rejects only where the unifier fails at its
first test, before it binds anything.

The levels are one loop body with a counter, not unrolled: about 180 bytes of
IL per site against 460 unrolled, at the same speed. The helpers of `\+`
carry most of the sites in real code (their first clause is a cut guard on
the negated unification); Blint's IL grows 0.09%.

On the chess sample the calls to `UnifyCells` drop from 36.3 to 18.8 million,
the same successes and bindings; the run takes a median 12.24 s against
13.36 s over six A B B A rounds with the processor capped, in a noisy spread.
Micro-benchmarks of member/2 in one process, the switch off and on, A B B A
with the processor capped (median time ratio): a bound atom absent from 32
atoms 0.84, a functor that differs 0.64, the chess shape (`piece(z-9, _, _)`
against `piece(a-1, _, _)`) 0.47, enumeration with the element free 0.96, and
`p(_, a)` against 32 elements that all match 1.08: the one case that pays
for the look and gains nothing. `SHUMWAY_IL_GUARD_QUICKREJECT=0` turns it off.

## Amendment (2026-11-16): a guard with a catch/3 keeps its choice point

`'$catch_begin'/2` is not one of the deterministic builtins a guard may hold.
The catch frame it pushes records the choice point register, which is where
a failing recovery backtracks to, and the continuation in the environment
header of the helper it runs in, which is where the clause resumes after a
recovery that succeeds. A guard that inlined the helper of a `catch/3` gave
it neither. The guard's alternative was in IL locals, so the recorded choice
point was the one below the clause: the guarded goal raised, the recovery
failed, and the clause failed without trying its else branch or its next
clause. The helper's frame was opened inline, with the continuation of the
clause's caller: the recovery succeeded and the rest of the clause was
skipped.

The recognisers refuse the builtin (`BuiltinEntry.OpensCatchScope`): the
guard itself, the fail-direct description of a callee, and the two rule
inliners. The clause keeps its choice point and calls the helper. The shape
that was taken is a `catch/3` whose goal is deterministic builtins alone,
as a condition or before a clause's cut; a goal with a call was already
refused.

Nothing is lost when nothing is raised: four million iterations of
`( catch(atom_length(X, _), _, fail) -> R = then ; R = else )` take a median
1.14 s with the choice point against 1.16 s without (A B B A, processor
capped). The catch frame is what the shape costs. The wasm tier has no
CP-free guards and answered correctly. Tests: `Adr031CatchInGuardTests`,
`CatchInAConditionTests`.

## Amendment (2026-12-28): a guard whose builtin may run a goal keeps its choice point

`print/1`, `format/2` with `~p` and `write_term/2` call `portray/1`, and
`garbage_collect/0` moves the heap. A cut in the goal, and a collection,
compact the trails against the choice point on top, which is older than the
guard: the entries of the guard's own bindings go, and its marks are in IL
locals nobody relocates. When the guard then failed, the next clause saw its
bindings, or lost a solution.

`BuiltinEntry.MayRunGoal` says it of a builtin that can reach the re-entrant
solve or the collector, found by the walk that finds a builtin that pushes a
choice point. The recogniser of a guard and the description of a callee
inlined in one refuse it. Tests: `GuardThatRunsAGoalTests`.

## Amendment (2026-12-30): a builtin that names the choice point on top keeps the clause's

`'$choice_level'/1` and `'$soft_cut'/1`, which the lowering of `*->` calls,
name the choice point on top. While a clause keeps its alternative in IL
locals that is an older one: a soft cut followed by `!`, or inside `\+`,
removed the caller's clauses. `BuiltinEntry.NamesChoicePoint` says it of a
builtin; the recogniser of a guard and the description of a callee inlined in
one refuse it, as they refuse a builtin that may run a goal.
Tests: `GoalShapeTests`.
