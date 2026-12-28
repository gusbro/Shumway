# Shumway invariants

The consolidated catalog of the project's non-negotiable invariants. Each entry
states the rule, why it exists, and where it is enforced. **If a change requires
breaking one of these, stop and write/amend an ADR before proceeding.**

Scattered restatements of these rules in other docs are informative; THIS file
is the authority. ADR references give the full rationale.

## Memory and concurrency

- **`Shumway.Core.Activation` is the per-query WAM machine** — heap, stacks,
  trails, registers, choice points — born at every `SetupQueryFromTerm`, alive
  exactly as long as its solution enumeration. The durable instance (dynamic
  store, code space, consult history) is `Shumway.Embedding.PrologEngine`.
  Several activations may coexist over one engine (a suspended `QueryAll` plus
  a nested query).
- **Activations are single-threaded internally.** No locks inside activation
  state; the caller serializes access.
- **Activations are thread-agile.** No `[ThreadStatic]` engine state; an
  activation may hop threads as long as access is serialized.
- **Global tables (atom table, functor table, code cache) are thread-safe**
  (`ConcurrentDictionary` / fine-grained locks) — engines share them.
  (ADR-001.)
- **In code that can run on WebAssembly, a lock is a monitor (`lock` on an
  `object`), never `System.Threading.Lock`.** That is the engine and
  everything a browser host loads; a tool that only runs on the desktop may
  use either. The reason: on browser-wasm with threads
  `System.Threading.Lock` does not exclude. Two threads contending for one
  both get in, measured in Chromium, Firefox and WebKit, while the desktop
  runtime excludes as it should. It was the atom table's lock, and two
  engines interning one new name at once made two atoms of it, which then
  split a predicate in two at link time. `LocksAreMonitorsTests` checks the
  engine's assemblies by the type of their fields, because the failure
  cannot be shown on the desktop.
- **The heap is a `Cell[]` of 8-byte blittable values. Never put managed
  object references inside cells.** Managed payloads (string, foreign
  object, rational) live in per-activation side tables, reached by an
  integer id in the cell. A big integer is cells, not a payload: a `RawInt`
  header and 60-bit limbs on the heap, referenced by the `BigInt` cell's
  heap index (ADR-064). Enforced by the `Cell` type itself (a struct over a
  `ulong`). (ADR-002.)
- **Cells are 8 bytes: 4-bit tag + payload.** Do not change this layout.
  (ADR-002; field-level detail in `../design/cell-layout-detail.md`.)

## Heap well-formedness

Not checked in the hot path; debug assertions and the test suites keep them
honest (`../design/cell-layout-detail.md` §Validation rules):

- REF cells point within the heap; an unbound REF points to itself.
- STR cells point at FUNCTOR cells; FUNCTOR cells are reached only via STR.
- LIS cells point at a head cell with the tail adjacent.
- FLOAT header cells pair with an adjacent INT payload cell.
- CP and environment control words are tagged `RawInt` so the conservative GC
  scan can never mistake them for heap references. (ADR-016.)

## Packed text (PSTR)

- **A PSTR *is* a list**, stored packed. No predicate may branch on `Tag.Pstr`
  to produce a different answer than it would for the equivalent cons list —
  branching for speed is expected, branching for semantics is a bug. (ADR-047.)
- **A PSTR is a value, never mutated in place**; every content change produces a
  new header. GC relocation and the trail both depend on this.
- **The presentation (chars or codes) travels in the header**, not in a flag
  read at decomposition time: `double_quotes` decides only what a literal
  denotes when it is read.
- **Packing happens at explicit producers only** — there is no runtime
  recognizer that scans a list to discover it is text.
- **The representation is not observable at the .NET boundary**: a packed list
  and the equivalent cons list reach a C# method as the same thing.

## Atom management

- **Atoms have global integer ids; atom comparison is int comparison.**
- **Three tiers**: Permanent (eternal strong refs), Transient (strong refs in
  the table, swept by the custom GC), TransientWeak (kept alive only by C#
  retention via `WeakReference`). (ADR-003.)
- **The atom GC runs at safe points only** — the hot path just writes the id.
- **Atom ids are stable for the atom's lifetime**, across tier promotion.

## Modules and visibility

- **Each Prolog source file is one module.** Predicates are local by default;
  `:- public foo/N` exports to the flat global namespace. (ADR-008.)
- **`:- module(Name, [Exports])` (2-arg) is the sole trigger for scoped
  qualification** — all its predicates mangle `Name$x`; resolution is
  local → imports → bare-global, identically at compile time and runtime.
  (ADR-038.)
- **A module's private predicate is reached only by qualifying** (`m:p(X)`)
  from outside the module: the top level, another module and a file without
  a module directive all get `existence_error` for the bare name, as the
  linker does. (ADR-056.)
- **Static predicates are immutable once compiled.** `assertz`/`retract` on a
  static predicate is an error.
- **Dynamic predicates** are declared with `:- dynamic foo/N` or auto-promoted
  on first assert when the `implicit_dynamic` flag is true (the default);
  auto-promotion never applies over existing static clauses or builtins.
- **A dynamic predicate of an export-qualified module belongs to that
  module** (`:- module/2`, compiled with `arity_compat` off): it is keyed
  `Name$p` in the store as the module's statics are named, the module's own
  assert, retract, abolish, clause and current_predicate act on it, and
  another module or the global module reaches it only as `m:p(X)`. The
  predicate argument of a database builtin is a meta-argument: it names a
  predicate of the module it is written in. The legacy world, a plain file,
  a `:- module(Name)` module and anything compiled under `arity_compat`,
  keeps the global store. (ADR-038, amendment.)
- **Public predicates are globally unique**; two modules cannot both export
  the same bare-global `foo/N`, unless both declare it multifile. The load of
  the second is refused, with nothing of it added (`RefuseSecondPublicOwner`),
  and each query setup checks it again (`ValidatePublicUniqueness`). Export-qualified
  (`:- module/2`) modules coexist by construction.

## Bytecode

- **Opcode 0x00 is reserved as Invalid** — hitting it during dispatch means
  corruption; fail loudly.
- **Opcodes are numbered contiguously** so the interpreter's switch compiles to
  one dense jump table; new opcodes go at the end of the dense block; never
  cite numeric opcode values in docs (`Opcode.cs` is the truth). (ADR-006.)
- **All dispatched opcodes use fixed-size encoding** with operands as unaligned
  ints, sizes from the per-opcode table.

## Trails and backtracking

- **Two separate trails**: `BindingTrail` (int[], the hot path) and
  `ExtraTrail` (struct[], other reversible state — attribute changes,
  rational allocations; big-integer allocations until ADR-064 made a big
  integer heap cells the heap top reset reclaims). (ADR-004.)
- **HB check**: bindings to variables younger than the newest choice point are
  not trailed.
- **Young-to-old**: unifying two unbound variables binds the younger (higher
  heap index) to the older.
- **`assertz`/`retract` and global-state changes are NOT trailed** — they are
  permanent. Consequence: **exploring more clauses than ISO mandates is a
  correctness bug, not a cosmetic one** — extra backtracking re-runs side
  effects.
- **Trail compaction must preserve live `AttrModify`/`RationalAlloc` entries**
  (a dropped attribute-restore entry corrupts constraint stores on backtrack;
  a dropped side-table entry leaks the slot).
- **A cut that discards a `setup_call_cleanup/3` scope runs the cleanup
  before the goal after the cut, in every tier**: the interpreter after each
  cut instruction, Tier-1 IL inside `NeckCut` and `CutToLevel`, a wasm
  module by stepping aside to the interpreter's cut (`WasmAbi.CleanupReach`).
  A scope that an exception leaves runs its cleanup before the recovery goal
  of the `catch/3` that takes it (`RunRecovery`).
- **Whatever lowers B without backtracking drops the side-stack entries above
  it** (`DropIlChoicePointsAbove`): a cut, the unwind of a caught exception,
  the debugger's rewind, the end of a query. An entry is known by the stack
  address of its frame, a later frame can take that address, and a dead entry
  then resumes a goal that was abandoned. A wasm module cannot write the side
  stack: its cut notes how far down it went (`WasmAbi.LowestCut`), and the host
  drops the entries at the next sync.
- **A cut lowers B without `Cut` only where `Cut` would do nothing else but
  compact the trails**: no side-stack entry above the barrier and no cleanup
  handler at or above it (`_cutQuickFloor`), and the trails within the
  compaction budget (`_cutCompactAt`). A floor too high costs a transfer to
  the cold method; one too low skips a prune hook or a cleanup. (ADR-061, "A
  cut that only lowers B".)

## Logical update view

- A call to a dynamic predicate runs against the database **as of when its
  goal began**: choice points carry `ViewGen`; clauses carry born/died
  generations checked per clause (`check_visible`). Mid-query
  `assertz`/`retract` is visible to LATER goals of the same query, never to
  the in-flight call. (ADR-015.)
- **The one exception is `arity_compat`.** Under that flag a call sees each
  clause as it is when the call reaches it, and the next clause is fixed when
  the call enters one, as in Arity/Prolog32. A call in a snapshot, or in code
  the store built again, moves to the live chain when its predicate changes.
  (ADR-015, amendment of 2026-12-07.)
- **A dead chain entry is unlinked only while no goal is walking its
  predicate**: no choice point of any open activation on the buffer resumes
  at one of the predicate's entries. A goal that began before a retract sees
  the clause until it ends, and a query nested in another shares its
  buffer. (ADR-015, addendum on unlinking dead entries.)
- **A literal id is reused only once no live code names it.** Static code
  pins its literals for the engine's life; every other code unit (a clause
  chunk, a dynamic region, a query's region) references them for as long as
  it can run, and the sweep frees what nothing references. IL emitted at run
  time holds its literals as objects, never as ids. (ADR-015, addendum on
  the literal pools.)
- **Code linked while a query runs never calls the query's own code.** That
  code goes when the query ends, and the next query lays other code over its
  bytes. An asserted clause, a helper, a trampoline, a live link or a shadow
  calls a copy that stays, or the undefined sentinel. (ADR-015, amendment of
  2026-12-02.)

## Compilation tiers

- **Tier 0 (bytecode interpreter) is always available** and is the only tier
  under Native AOT.
- **Dynamic predicates execute on Tier 0, always.** Their mutation-driven
  in-place dispatch (patchable chains, JIT index tables) cannot be observed by
  a cached IL delegate. Enforced at promotion: a predicate whose bytecode
  opens with `enter_dynamic` is permanently excluded
  (`IlPromotionStore.IsExcludedByLayout`). The ONE sanctioned exception is
  the snapshot model: a STATIC-style snapshot of a dynamic predicate may run
  in IL only under eviction-on-mutation plus clause-entry staleness tests
  (ADR-023, ADR-034), and in the wasm tier only as a shadow region retired on
  the first mutation, with no direct jump to it (ADR-054); anything else must
  decline to Tier 0. (Historically "the chunk-159 invariant".)
- **Compiled IL is engine-agnostic**: it takes the activation as a parameter;
  the code cache is shared across engines. Persisted IL is name-relative
  (sentinel ids patched at load). (ADR-011, Phase 17.)
- **Promotion swaps are atomic**; a stale delegate must never be reachable
  after eviction (`EvictionStamp`, self-guarding snapshots).

## Region compilation (Tier-1 IL regions)

(`../design/il-region-compilation.md`.)

- **Dynamic predicates are never region members** (see the tier invariant
  above) — cross-region calls reach them through a trampoline.
- **Public predicates are never region members** (callable from anywhere);
  trampoline likewise.
- **Resume-cursor accounting must be exact**: every continuation a region
  member can suspend at has exactly one cursor, and the method-top dispatch
  must cover all of them — a missed cursor is silent solution loss.
- **Regions are bounded by the .NET 64 KB method-body limit**; a member that
  would exceed the budget stays outside (the region is just smaller).

## Garbage collection (heap)

- **The collector is an order-preserving sliding mark-compact** — relative
  heap order is what the young-to-old rule and the HB check rely on.
- The stack scan is conservative but must be **precise enough that tabling
  and attributed variables stay sound**: env Y-slots, CP-protected slots,
  query vars, global vars, debugger-held roots (`MarkHeapRoots` /
  `RelocateHeapRoots` seams) are all roots. (ADR-016.)
- **Every side table is a WEAK holder** — foreign and rational: an entry
  lives only while a cell naming it is reachable. Dead entries are NULLED
  (surviving ids stay positional, so no id is reused under a live reference)
  and only the tail is removed, while its last entry is provably dead.
  Judged by liveness, never by the stored value: null and zero are things a
  program can store on purpose. The RationalAlloc trail entries reclaim a
  slot only when BACKTRACKING unwinds past the allocation, which does
  nothing in the deterministic loop an embedded system lives in; the sweep
  is what covers that. (ADR-053.)
- **A big integer's block is marked through its `BigInt` cell and relocated
  as a unit**: the header's count says how many limb cells follow, every one
  a `RawInt` leaf, and the reference is bounds-guarded like a PSTR header's,
  so a stale `BigInt` cell the conservative scan reads can over-retain but
  never crash or corrupt. (ADR-064.)
- **The attribute table is a WEAK root** — a row does not keep its variable
  alive. The attribute value is reached from the live variable, never the
  variable from its row, and rows the trace disproves are swept before
  relocation. Adding the table back as a root reintroduces a leak that
  retained 54,570 of 54,574 live cells, and makes `call_residue_vars/2`
  report variables the program cannot reach. (ADR-052.)

## Debugger

- **`DebugWire.FormatVersion` moves engine and debugger together**: the wire
  definition is one file compiled into both sides; a version bump obligates a
  VSIX/extension release in the same change. A mismatched reader must refuse,
  never guess.
- **Debug codegen may add information, never behavior**: code compiled with
  debug metadata and no armed breakpoints executes exactly the instructions
  release code would (Break bytes are patched in by the debugger, not
  emitted). (ADR-035.)

## File formats

- **No `.shmo`/`.shum`/codec version bumps or compat readers before the first
  official release** — pre-release format changes rewrite the format in
  place and rebuild the tools.
- The two `.shum` writers (linker and librarian) must stay byte-identical in
  the sections they share.

## Paths

- **A builtin hands the operating system no path a program supplied without
  passing it through `Activation.OsPath` (or `FullOsPath`)**, and the engine
  through `EngineDirectory`. While an engine has a directory of its own
  (ADR-071) it never reads or changes the process directory; with the
  default scope the helpers return the path unchanged.
- **Only the host changes an engine's directory scope.** The flag
  `cwd_scope` is read-only: a program that could switch to the process
  scope could move the directory of every other engine.
- **A child process gets its directory as an argument of the call that
  creates it** (`ProcessStartInfo.WorkingDirectory`). Nothing moves the
  process directory around a call, and no lock guards it.

## Build

- **Zero warnings** — enforced by `<TreatWarningsAsErrors>` in the root
  `Directory.Build.props`. A genuinely unavoidable case is silenced narrowly
  (targeted pragma with a comment), never by relaxing the invariant.

## Documentation

- **ADRs are decision records; design docs, guides and the architecture
  overview are reference for how the system works now — and the two are held to
  different standards.** An ADR (`architecture/adr/`) may keep a superseded or
  never-built design in place, clearly marked (a "superseded"/"not built"
  banner pointing at what shipped), because its value is the record of the
  decision and its evolution. A reference doc (`design/`, `guide/`,
  `architecture/overview.md`) must instead **state what is true now**: it is
  verified against the code, carries no banner over incorrect content, and when
  a mechanism changes it is rewritten to describe the real one — concise,
  pointing at the authoritative source — rather than annotated as stale. A
  reference doc that describes a mechanism that was renamed or never built is a
  defect to fix, not to caveat.
