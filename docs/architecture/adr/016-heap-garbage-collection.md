# ADR-016: Heap Garbage Collection

## Status

Shipped ([Phase 20](../../history/phase-20-closure.md)). Tag values cited
below are as of this decision; the tag space was compacted pre-v1
(ADR-002) — `Tag.RawInt` is now 0xC.

Amended pre-v1: the X-register root scan is PRECISE at the safe points
that know the callee — WAM registers are caller-saved, so at a call
boundary the live ones are exactly the callee's arguments and after a
return none are. A collection with that bound also CLEARS the dead
registers (a stale one would re-root its dead structure at the next
conservative collection — the "one register pins 400k cells" retention),
and `garbage_collect/0` collects with a bound of zero, so an explicit
request reclaims everything genuinely dead. Safe points reached through
a raw code address (no callee identity in hand) keep the conservative
full-bank scan, as does the control stack.

Amended 2026-11-11: the trigger places each collection from the log of the
last ones, within a ceiling (see the amendment at the end).

Adding a heap GC
is a "major decision" under [the decision policy](../decision-policy.md) (comparable to the atom-GC
strategy in ADR-003), so the design was settled here before code landed;
see "Status of implementation" below for the as-built notes, including
the chunk-213 correction (conservative scan + `Tag.RawInt` control
words) and the measured Blint heap drop.

## Context

Shumway's heap is a flat `Cell[]` (ADR-002). The engine allocates cells
by bumping `_heapTop`; it **never** allocates a managed object per cell.
The only mechanism that ever lowers `_heapTop` — i.e. the only heap
*reclamation* — is **backtracking**: when the engine backtracks into a
choice point it restores `_heapTop` to the value the CP saved at
`CpHeapTopOffset` (ADR-005). `SetHeapTop` (used by builtins that do a
trial allocation and roll it back) is the same coarse mechanism under a
different name.

This has a sharp consequence: **Shumway reclaims heap only at
choice-point boundaries, never by reachability.** Two cells can be
provably unreachable — no register, no environment slot, no choice
point, and no trail entry refers to them — and they will still sit on
the heap until execution backtracks past the point where they were
allocated. During a long stretch of deterministic, forward execution
(the common shape of real programs, which commit with `!` rather than
backtrack) nothing is reclaimed at all.

The pin is total in practice because **the top-level always holds a
choice point at the very bottom of the stack.** A query is run by
taking the first solution and leaving the remaining choice points in
place so `;` can re-satisfy it. That bottom CP is created at query entry
(heap top ≈ 5) and is never released while the first solution is
computed. Every cell allocated during the whole query lives *above* its
saved heap top, so backtracking — even Blint's millions of internal
backtracks into *younger* CPs — can never bring `_heapTop` back down to
it.

### Measured evidence (Blint linting a 72 KB source)

Instrumenting every heap grow (`SHUMWAY_PROFILE`):

```
[heapgrow] cap=131,072   heapTop=65,536    cps=6   bottomCpHeapTop=5  trappedAboveFloor=65,531
[heapgrow] cap=262,144   heapTop=131,071   cps=7   bottomCpHeapTop=5  trappedAboveFloor=131,066
[heapgrow] cap=524,288   heapTop=262,144   cps=52  bottomCpHeapTop=5  trappedAboveFloor=262,139
[heapgrow] cap=1,048,576 heapTop=524,288   cps=7   bottomCpHeapTop=5  trappedAboveFloor=524,283
[heapgrow] cap=2,097,152 heapTop=1,048,576 cps=17  bottomCpHeapTop=5  trappedAboveFloor=1,048,571
[heapgrow] cap=4,194,304 heapTop=2,097,152 cps=739 bottomCpHeapTop=5  trappedAboveFloor=2,097,147
[heapgrow] cap=8,388,608 heapTop=4,194,304 cps=7   bottomCpHeapTop=5  trappedAboveFloor=4,194,299
```

The oldest choice point's saved heap top is **5** at every grow, while
`_heapTop` balloons to 4.2 M cells. The heap reaches **8 M cells
(64 MB)** to lint a 72 KB file; essentially all of it is garbage trapped
above the bottom CP. The doubling re-growth allocates **~127 MB** of
intermediate `Cell[]` arrays (the dominant slice of the ~250 MB total
.NET allocation per query). For larger inputs this grows without bound.

### Why this is the absence of a GC, not a fixable point-leak

We investigated for a discrete leak first. There is none: the trapped
cells are genuine deterministic garbage, and the bottom CP is the
legitimate top-level enumeration CP. The behaviour is the textbook
consequence of a WAM with no reachability-based heap GC. Larger programs
will need it regardless; Blint just makes it visible.

## Decision

Add a **reachability-based, order-preserving (sliding) mark-compact
collector for the `Cell[]` heap**, run at engine safe points, triggered
by a heap-occupancy watermark and via an explicit `garbage_collect/0`
builtin (SWI-compatible). It reclaims unreachable cells **independently
of the choice-point stack** — open CPs no longer pin garbage, only
*reachable* state survives.

### Roots

The collector marks from every place a live heap index can be held:

1. **X (argument/temporary) registers** — a conservative scan of the
   whole register bank. Sound because every slot is a tagged `Cell`: a
   stale slot can only over-retain a still-addressable cell, never
   corrupt.
2. **The entire control stack `[0, _stackTop)`** — scanned
   *conservatively*, slot by slot, rather than by precisely walking the
   `E`/`B` chains and each frame's live-permanent count. This is both
   safe and complete: a genuine heap reference (a frame Y-slot, a CP
   saved argument) is a tagged reference cell and gets marked no matter
   which frame owns it, while every **control word** (CE, CP, B, BP,
   arity, trail tops, HeapTop, Hb, ViewGen, B0, perm-count, and the
   captured cut barrier from `get_level`) is stored as a
   `Tag.RawInt` cell (see below) so the marker treats it as a leaf and
   never follows or relocates it. This replaces the original precise
   frame-liveness walk, which **under-counted roots** in the tabling
   fixpoint's reused stack (see the chunk-213 resolution) — a missing
   root silently corrupts the heap, so completeness is non-negotiable
   and the conservative scan buys it cheaply.
3. **Both trails** (ADR-004). The binding trail holds heap indices; the
   extra trail's struct entries carry heap indices and a `CatchFrame`
   snapshots a heap top. All are roots *and* must be relocated.
4. **Attributed-variable tables** and any per-engine auxiliary tables
   that hold heap indices.
5. The **current goal / in-flight structure** being built at the safe
   point (held in registers, covered by 1).

#### `Tag.RawInt` — distinctly-tagged control words

The conservative stack scan only works if a control word can never be
mistaken for a heap reference. Before this design, control words were
written as `new Cell(value)`, which for a small positive value yields
`Tag.Ref` (tag `0x0`) — *indistinguishable* from a genuine heap
self-pointer. A conservative scan would relocate such a word as if it
were a heap index, corrupting (e.g.) a saved choice-point address or a
cut barrier. `Tag.RawInt` (`0xD`, ADR-002 reserved-tag space) tags every
control word distinctly: the marker and relocator treat it as a leaf.
The stored value occupies the 60-bit payload; integer slots round-trip
through a plain `(int)Data` cast (the tag lives above bit 31, so the
cast is unaffected, including the `-1` sentinel), and the one 60-bit
slot (ViewGen) reads via `Cell.Payload`. There is **zero hot-path cost**
— writing a `RawInt` is the same single store as writing any cell. The
two heap-top *boundaries* a CP saves (`HeapTop`/`Hb`) are RawInt-tagged
too, and are relocated specially by a CP-chain walk that maps them
through the forwarding table (they are heap-top counts, not cell
references).

Managed-object side tables (BigInteger, string, foreign refs — ADR-002
keeps these out of cells, addressed by integer id) are *not* scanned as
heap roots; their lifetime is a separate concern (ref-count or a
parallel sweep keyed by surviving id cells) and is out of scope for the
first cut.

### Relocation

Cells reference other cells **by heap index** (REF self-pointers, STR →
functor cell, LIS → pair). A compacting collector must rewrite those
payloads to the post-compaction addresses. Sliding compaction preserves
the relative order and the **contiguity** WAM structures rely on (a STR
cell's functor and argument cells, a list pair) because a live structure
is marked and moved as a unit and order is preserved. After compaction
the collector fixes up, to the new addresses:

- payloads inside surviving cells (REF/STR/LIS),
- every heap index on both trails,
- each CP's saved `HeapTop` / `Hb` and saved argument cells,
- environment Y-slots and X-registers,
- `_heapTop`, `_hb`, and any `CatchFrame.SnapHeapTop`.

The marks are a bitmap, one bit per cell, and the forwarding map is the
count of marked cells before each 64-cell word: a live cell's new address
is its word's count plus a popcount inside the word (`GcForwarding.Of`).
Computing the map is one pass over the words and the slide one pass over
the set bits, so a collection costs the words of the heap and the live
cells rather than every cell. Before this (2026-10) the marks were one byte
per cell and the map one int per cell, four passes over the heap per
collection, which a loop allocating large blocks (ADR-064) paid as about a
third of its time.

### Invariants preserved

- **ADR-002 cell layout** unchanged — the collector only reads tags and
  rewrites heap-index payloads; cells stay 8-byte blittable values with
  no managed refs.
- **Young-to-old binding rule / `Hb`** — order-preserving compaction
  keeps the age ordering of variables (a cell that was older stays at a
  lower index), so the rule and the trailing decision still hold; `Hb`
  is recomputed from the post-compaction CP boundary.
- **ADR-004 two trails** — both are relocated; their structure is
  unchanged.
- **Single-threaded engine (ADR-001)** — the GC runs inline on the
  engine thread at a safe point; no locking. Like the atom GC (ADR-003)
  it runs at safe points, **never** in the middle of a partially-built
  structure or between an STR cell and its functor.

### Safe points and trigger

- A safe point is an instruction boundary where engine state is
  consistent: the natural choice is the top of the dispatch loop
  (between WAM instructions) and the Call/Execute entry, mirroring where
  the atom GC already runs.
- **Watermark trigger**: when `_heapTop` crosses a configurable fraction
  of `HeapCapacity`, request a GC at the next safe point (cf. the
  chunk-158 dynamic-buffer compaction watermark). If a GC does not
  recover enough, *then* grow the array.
- **Explicit**: `garbage_collect/0`.
- **Tier-1 IL**: IL-compiled code allocates heap cells too. Its safe
  points are the Call boundaries where it already re-enters the engine
  (Phase 16 threaded dispatch); a GC request is honoured there. IL code
  must not cache raw heap indices across a safe point in CLR locals
  without re-reading post-GC — to be audited as part of implementation.
- **C# code that runs a goal** (the writer with a `portray/1` hook, `format/2`,
  `SolveOnce`, the nested drivers of the interpreter): the goal reaches safe
  points, so the cells and heap indices the C# code uses after it are
  registered first, with `HoldCells` or, for a structure of its own,
  `HoldHeap`. The collector marks and moves them.

### IL audit result (chunk 212)

Audited and **clear**: the Tier-1 IL compiler keeps all WAM state — X
registers and Y slots — in the engine arrays via
`engine.GetRegister`/`SetRegister`/`GetY`/`SetY`. Its CLR locals are
intra-instruction temporaries that hold no heap index across an
instruction boundary. Both IL Call and Execute return to the bytecode
dispatch loop (Phase 16 threaded dispatch); IL tail-call chains loop in
`DispatchToTier1OrBytecode`; non-tail returns come back through the
resume-marker path. At every one of those points all live heap
references are in the engine (registers / Y slots / CPs / trails), and
values live across a Prolog call are in Y slots by WAM convention — so
the GC root set is **identical for Tier-0 and Tier-1**, with no
IL-specific scanning and no extra cost. The watermark check is therefore
placed at those dispatch points and is correct for both tiers.

## Consequences

### Positive

- Heap stays proportional to *live* data, not to total work done.
  Blint's 64 MB high-water collapses to whatever is actually reachable
  (small — the dynamic error DB plus the current parse state).
- Eliminates most of the 127 MB doubling-realloc churn as a side effect
  (the array rarely needs to grow once collection keeps occupancy low),
  cutting per-query .NET allocation and GC pressure.
- Unblocks programs whose deterministic forward computation currently
  has no upper memory bound.

### Negative / risks

- Relocation correctness is the hard part: **every** holder of a heap
  index must be found and rewritten, or the heap corrupts silently. The
  blittable-cell design (no managed refs to chase) and the existing
  trail/CP layout make the root set enumerable, but the test burden is
  high — dedicated suites for each root kind, for cyclic terms, attvars,
  partial strings (PSTR), and GC-during-IL.
- Pause time: a stop-the-world mark-compact pauses the engine. For an
  embedded rules engine this is usually fine; a generational refinement
  (collect a young region first) is a possible later optimisation, not
  part of this ADR.
- PSTR (partial strings) and attvars have their own heap shapes that the
  marker/relocator must understand.

## Alternatives considered

1. **Status quo (grow only).** Rejected — unbounded heap for
   deterministic programs; the measured Blint behaviour is the
   motivation.
2. **Reference counting.** Rejected — cannot collect cyclic terms,
   per-mutation cost on the hot path, and cells holding indices make
   decrement bookkeeping intrusive.
3. **Segmented heap (list of fixed `Cell[]` blocks) to avoid the
   realloc copy.** Addresses only the 127 MB *re-growth churn*, not the
   64 MB *retained garbage*, and taxes the hottest path (`_heap[idx]`
   becomes `_blocks[idx>>k][idx&mask]`). Orthogonal; not a substitute
   for GC. May still be worth doing independently.
4. **Copying (Cheney semi-space) collector.** Viable and simpler to make
   correct than in-place sliding, but needs 2× heap reservation and
   reorders cells, complicating the young-to-old age invariant. Sliding
   mark-compact preserves order and peak footprint; chosen for that.
5. **Generational GC.** Deferred — a refinement on top of the basic
   collector once it exists.

## Status of implementation

- **Chunk 210** — env-frame live-permanent count (`EnvNOffset`) so the
  collector scans Y slots precisely.
- **Chunk 211** — the mark-compact collector (`Engine.HeapGc.cs`) and
  `garbage_collect/0`. Validated by mechanism tests and end-to-end
  explicit-GC tests.
- **Chunk 212** — IL audit (above) + watermark wiring at the dispatch
  safe points + `SHUMWAY_GC_STRESS` fuzz mode. The stress fuzz (collect
  at every safe point) passed plain execution but surfaced a **missing
  root in the tabling / meta-call machinery**: a ground query against a
  tabled predicate corrupted a goal into a `-/2` answer-table pair
  (`existence_error: -/2`); CLP reification, `bagof`/`setof` with `^`,
  and `listing` failed the same way. Auto-collection was held off
  (`GcThreshold = 0`) while the root was hunted.

- **Chunk 213 — root found and fixed; auto-collection re-enabled.** The
  "missing root" was not missing data — it was the *precise* frame-
  liveness root scan **under-counting** in the tabling fixpoint's reused
  stack, compounded by **control words stored as `Tag.Ref`**. The
  `get_level` WAM instruction captured the cut barrier (`B0`, a
  choice-point stack index) into a Y-slot as a plain `new Cell(B0)` —
  which is `Tag.Ref` for a small index, indistinguishable from a heap
  self-pointer. Any GC that scanned that slot relocated the barrier as
  if it were a heap reference; the next `!` then cut to a garbage
  barrier (`IndexOutOfRange` in `CompactTrails`). The fix (chosen for
  correctness over a heuristic, per the project's "must be right for any
  program" bar):
    1. **`Tag.RawInt` (0xD)** — every environment / choice-point control
       word *and* the `get_level` cut barrier is now a distinctly-tagged
       control cell that the marker/relocator treat as a leaf. Zero
       hot-path cost (same single store).
    2. **Conservative full-stack scan** replaces the precise frame-
       liveness walk in `MarkRoots` / `RelocateRoots`: scan every slot
       in `[0, _stackTop)`. RawInt control words are skipped; every
       genuine reference cell is marked/relocated regardless of which
       frame owns it. Complete by construction — no under-count
       possible. `MarkReferents` bounds-guards every payload and only
       follows a `Str` whose target is really a `Functor`, so a stale
       ref in a dead slot over-retains at worst, never crashes.
  Validated: the tabling closure repro and `bagof`/`findall`/`listing`
  run correctly under `SHUMWAY_GC_STRESS=1`; the full test suite is
  green with auto-GC enabled by default. **`EngineConfig.GcThreshold`
  now defaults to `1<<18`** (256 K cells). `SHUMWAY_GC_THRESHOLD=N`
  overrides it at runtime (`0` disables) for measurement.

  **Measured (Blint linting its own 78 KB source, same build):**
  GC off → heap grows to 8,388,608 cells (**64 MB**); GC on → bounded at
  1,048,576 cells (**8 MB**), same lint output. ~8× high-water drop, and
  the 2 M/4 M/8 M doubling-realloc churn is eliminated.

- **2026-08 — the collector runs with attributed variables live.** It used
  to stand down for the rest of the query the moment any ATTVAR existed —
  and since the attribute record survives the binding, a single resolved
  `dif/2` disabled collection permanently (measured: 2,400,926 cells for a
  workload whose attvar-free baseline is 320,119; with the bail removed,
  304,125). Removing the bail meant rooting and relocating the five holders
  of heap indices that live outside the ordinary root set: the attribute
  table (its KEYS are heap addresses — collection re-keys it), the
  attribute trail log (it holds the PREVIOUS value nothing else references;
  unmarked, backtracking would restore a dangling index), the pending-wakeup
  queue, `setup_call_cleanup`'s live cells, and `call_residue_vars`
  snapshots (relocated but NOT marked — they observe without retaining,
  via the nominal `AttrSnapshot` type). One trap the bail had been hiding:
  it also made the wakeup drain atomic. The drain holds heap indices in C#
  locals across meta-calls that reach safe points, so it runs under a
  scoped `GcInhibit` region. The attribute table also stops accumulating
  dead records: an entry is dropped exactly when trail compaction discards
  the `ValueChange` entry that would have restored its ATTVAR cell.

  What this does NOT deliver is bounded memory for lazy input (ADR-047):
  the conservative control-stack scan roots every slot of every frame,
  including dead slots of frames LCO reused, so a tail-recursive grammar
  retains consumed windows. Making the stack scan precise is its own arc —
  an under-count frees live data, which is why it was not folded in here.

## Implementation sketch (for the follow-up chunks)

1. Mark phase: tri-state mark bits (side array, not in the cell) seeded
   from the root enumeration above; iterative (no C# recursion — long
   list/structure spines must not overflow the CLR stack, cf. chunk-111).
2. Compute forwarding addresses (slide live cells left, order-preserving).
3. Relocate: rewrite cell payloads, trails, CP state, env frames,
   registers, `_heapTop`/`_hb`/catch snapshots.
4. Watermark hook in `EnsureHeapCapacity`; `garbage_collect/0` builtin.
5. Tests: structure/list/cyclic/attvar/PSTR survival and address
   rewrite; GC under deep CP stacks; GC mid-IL; Blint high-water drop.

## Amendment (2026-11-11): an adaptive trigger

The trigger re-armed at twice what survived, with
`ActivationConfig.GcThreshold` as the floor. It now re-arms from a log of
the last eight collections (`HeapGcPolicy`), kept per activation. An entry
holds the heap before the collection, what survived (L), the roots it
scanned (the control stack and both trails) and the margin it set. Every
size is in cells, so the decision is deterministic.

The next threshold is L plus a margin. The margin follows the yield, the
fraction of the heap a collection recovered, averaged over the last two
collections so that one odd collection does not swing it:

| yield | margin |
|---|---|
| 50% or more | max(L, floor) |
| 20% to under 50% | max(2L, floor) |
| under 20% | max(2L, roots, floor), and twice the previous margin when the previous collection also recovered under 20% |

A collection that recovers much keeps memory tight: a 1 GB heap that gave
back 768 MB collects next at 512 MB. One that recovers little spaces the
next one out: a 1 GB heap that gave back 100 MB collects next at 2.7 GB.
The roots count only in that band, where a collection that finds the same
live data under a large stack pays the stack's scan for little.

Four bounds keep the spacing safe:

- The margin is at most 8L.
- The margin takes at most half the room left below a ceiling T. T is
  `MaxHeapSize` when one is configured, and otherwise half the memory the
  runtime reports available to the process, which honours a container's
  limit. As the live data nears T the collections come closer together,
  whatever they yield.
- While L is under 75% of T, the next collection is no later than 75% of T.
- Once a collection leaves at least 90% of T live, the heap may grow to a
  configured T, where an allocation that does not fit is
  `resource_error(memory)`. An estimated T can be passed: past it the heap
  collects each time it grows by half its live data.

From a heap array of 16 MB on, the heap collects before the array grows.
The array grows inside an allocation, before the safe point that would
collect sees the heap past the threshold, so the limit is seven eighths of
the array. When a collection there cannot leave room for the live data (at
least the floor), the limit is the same point of the array doubled once.
The bands alone cost memory and saved no time. On a chess sample program
the first collection recovers 1.5% under a stack of 4 million words, and
the poor band moved the next one to 5 million cells. By then the stack had
grown to 13 million words, so two collections scanned only 6% less than the
four the old trigger ran, and the heap array doubled to 64 MB.

Measured on chess with the array bound, against the old trigger:

| trigger | collections | stack words scanned | live cells marked | heap array |
|---|---|---|---|---|
| old | 4 | 18.3 M | 4.77 M | 32 MB |
| adaptive | 2 | 12.1 M | 3.15 M | 32 MB |

The wall clock moves within its noise: a median 1.4% faster over four
A B B A rounds with the processor capped, from 2% slower to 10% faster by
round, at the same peak working set. What chess pays for collection is the
scan of a stack that keeps growing, which spacing the collections out
cannot remove. A loop of temporary lists over 1.6 million live cells
collects 14 times against 16, in the same 32 MB array.

A collection that did not run (`GcInhibit`) learns nothing and leaves the
limit where it is, so the first safe point after the region collects. The
region is the drain that runs the woken goals of a commit. In a loop with a
condition that wakes a goal, every crossing of the limit falls inside it, and
a limit moved to twice the heap let the heap double each time.

Tests: `HeapGcPolicyTests` (the rule, with the examples above and the edge of
each band and bound) and `HeapGcTriggerTests` (an activation with a small
`MaxHeapSize`, collected up to 90% of it and then exhausted, and a 16 MB
array collected before it grows).

## Amendment (2026-11-11): the stack scan skips its leaves

What chess pays for each collection is the conservative scan of its control
stack, 3.7 and 7.7 million words in its two collections. Half of those words
are `RawInt` control words, and each slot paid a call to `GcMarkReferents`
or `RelocateCell` that did nothing. The stack now has loops of its own
(`MarkStackRoots`, `RelocateStackRoots`) where a slot's tag decides first:

- leaves (`Int`, `RawInt`, `PstrBuffer`, and `Atom` and `Functor` unless an
  atom mark runs) are skipped;
- a `Ref` to a cell already marked stops at the bit test;
- relocation rewrites the low 32 bits of the six tags that keep a heap index
  there (`Ref`, `Str`, `Lis`, `AttVar`, `BigInt`, and `Float` with its high
  payload bits kept) and hands `Pstr` to `RelocateCell`.

What is marked and where it moves do not change.

The collector's methods also compile with full optimization at once
(`HelperImpl.Fixed`). A program collects a few times per run, so under tiered
compilation the collector's loops ran mostly in unoptimized code: on chess,
its two collections took 480 to 680 ms with tiering on and 300 to 410 ms
with it off.

Measured on chess, phase timers in a temporary build without the processor
cap: the two collections take 147 to 200 ms, against 480 to 680 ms before.
Over four A B B A rounds with the processor capped, the run takes a median
12.02 s against 12.48 s (3.7% faster), at the same peak working set. Test:
`HeapGcTests.Collect_ScansAndRelocatesEveryTagOfTheControlStack`, one stack
slot of each kind.

## Amendment (2026-11-12): one limit for every safe point

A safe point read five fields: the cancellation flag, the deadline, the
requests from other threads, the diag modes, and the heap top against the
threshold. It now compares the heap top with one volatile limit
(`_safePointLimit`): the threshold while nothing else is pending, 0 while
any of the others is, so the slow path runs and does what it always did,
in the same order, and re-arms the limit. A cancellation or a request from
another thread sets its flag and then lowers the limit; the query thread
re-arms by writing the limit, a full barrier, and reading the flags again,
so a request that arrives meanwhile is not overwritten. The limit is
volatile because a compiled loop must not keep it in a register. It is the
IL form of the wasm tier's watermark compare.

In a compiled call site the check is three instructions where it was
eleven; member/2's native code shrinks from 5,455 to 5,265 bytes. A member/2
scan runs 1 to 4% faster and the chess sample about 1% (A B B A, processor
capped). Tests: `SafePointLimitTests` in Core (a cancellation, an expired
deadline and a request each reach the next safe point, the threshold alone
otherwise) and in Embedding (a compiled loop that allocates nothing is
cancelled and runs out of time).

## Amendment (2026-12-29): a collection compacts the trails

A cut drops the trail entries it leaves with no use (ADR-004). Deterministic
code that writes over one place has no such cut: each `b_setval/2`
or `put_attr/3` of a loop added an entry, and each entry held the
value it replaced, so neither the trail nor the heap could be collected.

An entry is used only by going back to a place execution can go back to. Those
places are the choice points, the catch frames and, in a debug session, the
marks a rewind goes to. Each holds the tops of both trails and of the heap as
they were. A collection walks the two trails from the oldest entry, one segment
between two places at a time, and keeps in each segment:

- of the entries that restore the same heap cell, attribute or global variable,
  the oldest, which has the value to go back to;
- no entry for a cell or an attributed variable younger than the place before
  it, which going back removes;
- one entry for the rationals of the segment, since going back empties their
  table down to the oldest one's size;
- every catch record whose frame is still there.

The two side logs keep one record per entry kept. The tops held by the places
are rewritten, and a debugger gives and takes its marks through `ITrailMarks`.
The walk runs before the mark phase, so a value only a dropped entry held is
garbage in the same collection.

A loop that fills a trail and allocates no heap reaches no collection, so a
trail that has to grow past 4,096 entries asks for the next safe point
(`_safePointLimit`), which compacts. A write that finds room costs what it did.
A position in the trails is therefore good only up to the next safe point: a
builtin or compiled code that keeps one in a local may not cross one.
