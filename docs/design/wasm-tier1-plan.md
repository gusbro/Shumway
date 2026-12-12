# WebAssembly Tier-1 — JIT and AOT from WAM to native wasm

## Context

WebShumway runs the whole engine in the browser, but **Tier-0 only,
interpreted by the Mono interpreter** (no `RunAOTCompilation`): an interpreter
on an interpreter. Tier-1 does not exist there because `Reflection.Emit` does
not work under browser-wasm, and the `Shumway.RuntimeCodegen=false` feature
switch trims the IL subsystem out of the payload. On the desktop, Tier-1 is
worth 1.9–5.5x (geomean ~3.3x) over a Tier-0 that already runs JITted
(`docs/benchmarks/analysis.md:38-58`); against the browser's interpreted
Tier-0 the possible margin is larger. No browser-vs-native benchmark existed.

**The idea**: a parallel backend that compiles WAM directly to **WebAssembly
modules** — JIT (promote hot predicates by emitting and instantiating a module
at runtime inside the browser) and AOT (`shumway-link` baking `.wasm` into
bundles). **No interpreted IL** (user decision): the goal is native code on
the browser's wasm engine. Benchmarks decide whether the arc continues.

What the exploration established (verified in the tree):

- **The consuming side is already backend-agnostic.** `ITier1Dispatcher`
  (`src/Shumway.Core/ITier1Dispatcher.cs`), the
  `bool PredicateDelegate(Activation, int cursor)` contract
  (`src/Shumway.Compiler.Il/PredicateDelegate.cs:28`), the resume markers +
  `IlTailCallPending` (interpreter path: `BytecodeInterpreter.cs:512-617`),
  and the ADR-014 IL choice points (`PushIlChoicePoint`, BP=-1, `_ilCpStack`)
  work identically for any producer of delegates. **Zero interpreter
  changes.**
- **The producer is not abstracted**: the IL emitter runs
  through ~7k lines. The wasm backend is a fork of the emitter, not a
  retro-abstraction.
- **The real ABI is ~93 helper calls** (68 `Activation`, 14 `ArithEvalStack`,
  ~9 `Cell`); `Cell` is `struct{long}` (maps to i64), `Activation` does not
  marshal. The obstacle ADR-042 §2 named — the heap is a managed `Cell[]` —
  is resolved with pinning + shared `WebAssembly.Memory`.
- **AOT already has a template**: `PersistedIlBuilder` + `IlPatchSite` +
  load-time patching (`BundleLoader.ApplyIlPatches`) and functor binding
  (`RegisterBoundDelegate`, unconditional install — works in the browser).
- **Browser**: a second module can import the .NET runtime's memory (shared,
  via `WasmEnableThreads`); synchronous instantiation is legal in workers;
  wasm 3.0 tail calls (Chrome 112+/FF 121+/Safari 18.4 — WebShumway already
  requires modern browsers for threads). The engine runs on pool threads; JS
  interop is affine to the runtime thread (reference pattern:
  `PageInput.cs:58-82`).

**Emitter** (user decision: hybrid): the `WebAssembly` NuGet package
(dotnet-webassembly, **Apache-2.0**, active — 2.1.0 as of Jul 2026, wasm 3.0,
zero deps; its wasm-to-IL execution engine gives xUnit tests with no browser),
isolated behind our own interface so an in-house emitter can replace it later.

## Design decisions (D1–D7)

- **D1 — Call path: raw `calli` through a table index, no JS on the hot
  path.** At instantiation (JS, runtime thread), `Module.addFunction(export)`
  registers the function in the dotnet module's table and returns an i32
  index; C# invokes it via `delegate* unmanaged<int,int,int>` from the pool
  thread. If this does not work under the Mono interpreter → **spike No-Go**
  (the JS-thunk path is rejected as a product: thread affinity + per-call
  marshalling).
- **D2 — Memory contract: mailbox + bases pinned per entry.** The module's
  view is (i) the imported shared dotnet memory
  (`(import "env" "memory" (memory 0 65536 shared))`) and (ii) a pinned (POH)
  `long[]` **mailbox** per `Activation`. The C# wrapper, on **every entry**,
  inside `fixed(Cell* …)` over `_heap/_stack/_registers/trails`, writes fresh
  bases + the WAM scalar registers into the mailbox, does the `calli`, and
  copies the scalars back. The heap can only be replaced (growth/GC) by
  managed code, and managed only runs when the wasm has bailed ⇒ bases are
  stable by construction during each wasm activation. This settles ADR-042's
  open question.
- **D3 — Bail protocol: the wasm never calls managed.** Export
  `(mailbox: i32, cursor: i32) -> i32 verdict`: 0=Fail, 1=Success,
  2=SuccessTailCall (mailbox Pc → `IlTailCallPending`), 3=BuiltinRequest,
  4=PushChoicePoint, 5=Safepoint (GC watermark or the wakeup/interrupt flags
  word, checked on every back edge). The wrapper **is** the
  `PredicateDelegate`: a loop that refreshes bases, calls, handles verdicts
  3–5 (invokes the builtin / `PushIlChoicePoint` / `MaybeCollectHeap` +
  wakeups) and re-enters at a continuation cursor (extra `br_table` cases,
  the same mechanism as the IL resume cursors).
- **D4 — Choice points via verdict 4** (no pre-registration): the delayed-CP
  forms (ADR-031) push mid-body; the push is already a boundary. Uses the
  existing `PushIlChoicePoint` with the wrapper as the delegate.
- **D5 — Isolated emitter**: our own `IWasmModuleWriter` interface with one
  implementation over dotnet-webassembly. If the library lacks the memory
  limits `shared` flag, that byte is post-patched in the import section (a
  well-defined binary location).
- **D6 — Id binding: constants for JIT, imported globals for AOT.** JIT
  compiles in-process with live ids → `i64.const`. AOT imports immutable
  globals resolved at instantiation from a `WasmBindSite[]` table
  (Kind/Name/Arity/Cursor, mirroring `IlPatchKind` incl. ResumeMarker) — the
  import object is the natural mechanism, no byte patching.
- **D7 — Capability + trimming**: `RuntimeCaps.SupportsWasmCodegen` with
  `[FeatureSwitchDefinition("Shumway.WasmCodegen")]`, default false; only
  Shumway.Web turns it on. Desktop trims `Shumway.Compiler.Wasm` + the
  package, symmetric to `Shumway.RuntimeCodegen`. Consult the property, never
  cache it (rule documented in `RuntimeCaps.cs`).

## Phase 0 — Go/No-Go SPIKE (~1.5-2 weeks)

A hand-built module for the self-tail counter
(`loop(N) :- N > 0, N1 is N - 1, loop(N1). loop(0).`), interop + memory only.

Files:
- NEW `src/Shumway.Compiler.Wasm/Shumway.Compiler.Wasm.csproj` (net10, refs:
  the WebAssembly package + Shumway.Core).
- NEW `src/Shumway.Compiler.Wasm/WasmAbi.cs` — the mailbox layout (named
  slots) + the verdict enum. Reused as-is by the full backend.
- NEW `src/Shumway.Compiler.Wasm/SpikeCounterModule.cs` — builds the module
  through the library: open-coded X0 deref, small-int tag test, i64
  arithmetic, self-tail as `loop`/`br`, watermark+flags check on the back
  edge → verdict 5. `BuildForTest(shared: false)` variant for xUnit.
- NEW `src/Shumway.Web/WasmTier.cs` — instantiation service (post to
  `_jsThread` in the `PageInput` style, async) + a spike wrapper implementing
  `PredicateDelegate` over the mailbox.
- NEW `src/Shumway.Web/wwwroot/wasmtier.js` — `getDotnetRuntime(0)`,
  `Module.wasmMemory`, `WebAssembly.instantiate` (async), `addFunction`,
  returns the index.
- MODIFY `src/Shumway.Web/wwwroot/main.js` (~:1633, beside `#selftest`) +
  NEW `wwwroot/wasmspike.js` — the `#wasmspike` hook: counter N=10⁷ Tier-0 vs
  wasm (installed via `IlPromotionStore.RegisterBoundDelegate`), median of 5,
  a table.

Mandatory measurements: (1) the `calli` boundary cost (degenerate module, 10⁶
entries; the JS thunk only as a comparative record); (2) base stability under
heap growth/GC between re-entries (verdict-5 bail → collect → re-enter with
fresh bases); (3) library fitness (the shared flag; validates and
instantiates in Chrome and Firefox; the non-shared variant runs in xUnit on
the library's wasm-to-IL engine).

**Go criterion (numeric): wasm ≥ 2.0x over interpreted Tier-0 on the counter,
in Chrome AND Firefox, with the boundary ≤ 1 µs per entry.** Less than that
in the friendliest possible shape = the boundary/memory tax ate the win →
No-Go, findings to `docs/benchmarks/browser-spike.md`, end of the arc.

### Status: PHASE 0 CLOSED — GO (1067x, boundary 285 ns)

The measurements are in [browser-spike.md](../benchmarks/browser-spike.md),
including an intermediate WRONG verdict worth more than the numbers:

- **The first attempt produced a false No-Go.** The calli hung because the
  index came from the PAGE's `addFunction`: with threads, every worker has
  its OWN WebAssembly.Table (only the memory is shared), and a foreign index
  either does not exist (a silent trap = the hang) or names a DIFFERENT
  function (worse: it would run the wrong code without failing). Measured in
  both variants.
- **The way through**: register IN THE CALLING THREAD'S REALM, via `spike.c`
  linked into dotnet.native.wasm (the relink already happens for threads):
  `shumway_wasm_register` (EM_JS: instantiates against the shared memory and
  addFunctions into THIS thread's table) + `shumway_wasm_call` (one line, one
  call_indirect). With a thread-local index, **D1's raw calli also works**
  (285 ns): the mechanism was never broken.
- **Chrome numbers**: wasm counter 5.4-9.8 ns/iteration against 5,783 ns of
  the browser's Tier-0 (600-1100x; the gate asked for 2x); boundary 250-420
  ns (ceiling 1000). D2 confirmed: the module imports the runtime's memory
  and addresses the mailbox and registers inside it.
- **Product shape**: bytes compiled once; every pool thread registers lazily
  and caches ITS index (a per-thread map). Firefox was not measured (not on
  this machine); what failed and got fixed belonged to the runtime, not the
  browser.

Phase 1 (the real backend) follows, with the mailbox ABI already pinned by
the desktop tests and this registration mechanism as the base.

### Status: desktop half DONE

These exist and work, with no browser:

- `src/Shumway.Compiler.Wasm/` (net10, `WebAssembly` package 2.1.0,
  Apache-2.0, zero dependencies of its own) with `WasmAbi` (a mailbox of 16
  64-bit slots + the six verdicts), `SpikeCounterModule` (the hand-built
  counter) and `WasmSharedMemory`.
- `tests/Shumway.Tests.Wasm/` — 16 tests that **execute** the module on the
  library's engine against a harness that places mailbox, registers and heap
  inside the imported memory. It is the same view the module has in the
  browser: it only addresses by offset within the memory it is handed.

What got pinned: the X0 deref reading the base from the mailbox, the tag
test, unpacking and repacking a whole cell (sign included), `loop`/`br` as
the tail call, the flags and watermark bail on the back edge, and the cursor
re-entry finishing the count where it left off.

Brought forward from the risk register: **the `shared` flag is no longer a
risk**. The library does not emit it, so the import's limits byte is patched
(0x01 → 0x03, one byte for one byte, no section moves) and tests pin it,
including that the patched module parses back whole.

The browser half remains, which is where the three mandatory measurements
live: `WasmTier.cs` + `wasmtier.js` (instantiation and `addFunction`), the
`#wasmspike` hook, and the table-index `calli` under the Mono interpreter,
which is what decides D1.

### Phase 1, first slice: DONE (real compiler, corpus green, 4.7x gate)

`WasmPredicateCompiler` compiles WAM→wasm against the engine's REAL state:
the same frame layout (CE/CP/N + Y), the same CP words (11+arity, BP
included), the same trail rule (young-to-old, bind if addr<HB). Control = a
dispatcher loop with a br_table over cursors; the cursors are ALSO the
re-entry vocabulary (resume markers and CP BPs name cursors), so a call's
return and a backtrack land in the same dispatch.

Translated set: switch_on_term/integer/atom (+ the ADR-028 `_arg` variants),
try/retry/trust OPEN-CODED (the whole CP in wasm, restore and trail unwind
included; the local fail path compares BP against its own encodings and
returns Fail only for foreign CPs), allocate/deallocate(+proceed) with the
faithful stack reclamation, get/put of constants and X/Y registers,
get_value_x/y (unify with the young-to-old discipline), a_int_bin/cmp on the
small-int lane (overflow → deopt). Everything else REJECTS the predicate;
everything hard at runtime (attvar, bigint, full trail, watermark) is
**Deopt** (verdict 6): scalars synced + Pc = the bytecode address of THE
instruction, and the interpreter continues as if the predicate had never
been compiled — the deopt is cheap because the state IS the engine's.

37 tests (`WasmCompilerTests` + the gate): 100k counter, factorial with
frames and marker resumes, mutual recursion, enumeration with backtracking
inside the wasm, indexing, a Y-slot accumulator, rejection. Measured gate:
**4.7x over Tier-0** on the desktop with the per-round CP included (the gate
asked for 2x); Tier-1 IL gives 8.6x here — in the browser Tier-0 is ~34x
worse and the wasm is not, so the projected ratio there is ~150x.

Harness TRAP noted: REGISTERS are working state — CP restores overwrite
them; an answer is read through the variable's HOME captured at query setup,
never through the final register.

Left of phase 1: structures/lists (get/put/unify_structure, ADR-017/019),
cut, ITE regions, the rest of the arithmetic lane, and the engine wiring
(phase 2: per-thread registration + WasmDelegateFactory).

### Phase 1 COMPLETE (slices 2-4: structures, cut/builtins, and the close)

Slice 2 (structures/lists): get/put/unify_* with ADR-017 inline cells and
ADR-019 last-arg nested builds; the unify machine (WriteMode + S) lives in
locals synced through mailbox slots 22/23 so a mid-sequence deopt is
resumable. Slice 3 (cut/builtins): cut = B down to the barrier with the
stale-barrier no-op (ISO); engine extras (cleanups, IL-CPs) via the Flags
word → deopt; call_builtin/execute_builtin leave through BuiltinRequest (id
+ cursor; tail = cursor -1); ADR-025 inline ITE (try_me_else with the
sentinel arity + jump). Slice 4, the phase close:

- **Floats**: get_float/put_float with the double's bits baked from the
  literal pool; dynamic paired cell (header | H+1); -0.0 is born 0.0 (the
  MakeFloat funnel). Binding is var → Ref(header), as the engine's unify
  does.
- **a_eval_*** (ADR-018): the RPN stack simulated at compile time over 8 i64
  locals — a deopt anywhere in the sequence rewinds to the FIRST push
  (pushes are read-only ⇒ re-running is sound). Bin {Add,Sub,Mul,IntDiv,Mod}
  and Un {Neg,Pos,Abs,Sign,BitNot} on the small-int lane with the Fits60
  check; everything else (float division, transcendentals, bigint/float
  literals) deopts at sequence start. A sequence cannot cross a leader
  (external re-entry ⇒ locals lost): the predicate is rejected.
- **ADR-020 reserved builds**: put_structure_r/put_list_r with the
  write-frame cascade (PushWriteFrame/OnReservedArgWritten) REPLAYED at
  compile time — the build tree is static, so the whole region flattens to
  ONE upfront heap guard + straight stores at fixed offsets from H0.
  Deopt-free by construction (pure writes); a leader inside rejects.
- **General unifier**: the module's wasm function 2 (internal, not exported,
  `(a i64, b i64, mailbox i32) → 0 fail / 1 ok / 2 deopt`), a worklist of
  pairs ABOVE the stack top (nothing pushes frames while it runs), functor
  arities via a host-mirrored i32 table at the new FunctorArityBase slot
  (24; SlotCount → 32). Walks Str/Lis/Float; attvar, bigint, rational and
  PSTR deopt (engine logic). Deopt after partial binding is sound: what got
  bound was required, is trailed, and the interpreter re-unifies
  idempotently. Called from get_value/unify_value when both sides are bound
  compounds.

89 tests green (WasmArithFloat + WasmReservedUnify new; the rejection pin is
now a bigint literal). Trap caught while building it: two DIFFERENT
immediates of the same tag (Int 2 vs Int 3) fell to the unifier's deopt
fallthrough instead of failing — the "same immediate tag, different cells"
case must answer 0.

Still rejected (a v1 decision, not correctness): ADR-023 dynamics, native
blocks, bigint/rational literals, indexed dispatch in odd shapes. With the
Deopt verdict, every exclusion is a PERFORMANCE decision.

## Phase 1 — Backend (~3-4 weeks, conditional on Go)

`WasmPredicateCompiler.Compile(CompiledPredicate, WasmIdSource) → (byte[],
WasmEntry)`, a fork of the emitter (reuses the neutral analyses: the
`CanCompile` census, shape classification, the ADR-018 RPN streams).

- **Open-coded in wasm**: deref, tag tests, small-int box/unbox (direct
  `i64.load/store`), bind + push to both trails (bases and cursors in the
  mailbox), X/Y moves, structure and list build/match, scalar cut,
  compare/branch, the 14 `ArithEvalStack` RPN ops over small ints as pure
  i64 (overflow or a non-small operand → bail).
- **Bail**: call/execute to another predicate (= the existing threaded
  continuation: `Cp = EncodeResumeMarker(selfFid, cursor)`, Pc, verdict 2 —
  the interpreter's marker path does the rest), builtins (3), CP push (4),
  safepoints (5), bigint/rational, attvar binding.
- **Wasm imports: none in v1** (memory + id globals only).
- **Opcode tier table** (`WasmOpcodeTiers.cs`), over the universe of 57:
  T=translatable, B=bail, R=reject the predicate (v1: indexed dispatch, ITE
  regions, ADR-023 dynamics, native blocks — revisit post-benchmark). First
  milestone: self-tail + head matching + arithmetic (tak/nrev-class bodies).

Files: `WasmPredicateCompiler.cs`, `.Emit.cs`, `WasmOpcodeTiers.cs`,
`IWasmModuleWriter.cs` + `DotnetWebAssemblyWriter.cs`, `WasmIdSource.cs`,
`WasmEntry.cs`/`WasmBindSite.cs`; in Shumway.Web `WasmDelegateFactory.cs`
(the verdict loop, generalising the spike wrapper).

Phase gate: the T corpus green in xUnit + the counter still ≥2x with the real
compiler.

## Phase 2 — JIT (~1.5-2 weeks)

- NEW `src/Shumway.Embedding/WasmPromotionStore.cs` — a parallel store (do
  not generalise `IlPromotionStore`, which holds `PredicateDelegate` and
  calls the IL compiler directly): per-functor counters + threshold + a
  background compile worker mirroring the existing shape, gated by
  `SupportsWasmCodegen`. Compiles bytes on a pool thread, instantiates via
  `WasmTier` (async, runtime thread), installs through the **existing**
  `IlPromotionStore.RegisterBoundDelegate` (`IlPromotionStore.cs:541`,
  unconditional install) → reuses the Call→CallIl rewrite, `IlByFunctorId`
  and `ITier1Dispatcher` untouched.
- MODIFY `src/Shumway.Core/RuntimeCaps.cs` (D7),
  `src/Shumway.Embedding/IlPromotionStore.cs:555` + `BundleLoader.cs:639`
  (`IsPermanentlyBytecodeOnly` must be false under `SupportsWasmCodegen` —
  today the linker rewrites to `CallBytecode` and statically removes the
  dispatch on web), `src/Shumway.Web/EngineBoot.cs` (`Tier0Only`) and
  `Shumway.Web.csproj` (new switch true; `Shumway.RuntimeCodegen` stays
  false).

Until the install completes, the predicate stays on Tier-0 — the same UX as
today's background compile.

### Phase 2 status: DESKTOP half DONE (the tier runs in the live engine)

The engine wiring is complete and proven on the desktop with the REAL
engine — only the browser half (pinning + calli + boot) remained:

- **`WasmAbi` moved to `Shumway.Core`** (the ABI mirrors engine state; the
  engine does not depend on the compiler). `Activation.Wasm.cs`: the mailbox
  bridge — `TryFillWasmMailbox`/`SyncFromWasmMailbox` + array views +
  `WasmModeCompatible` (trail-everything / occurs_check ⇒ per-entry fallback
  to bytecode).
- **Deopt with no interpreter change**: the delegate returns true with
  `IlTailCallPending` + `Pc` = a bytecode address — the existing
  post-delegate path (BytecodeInterpreter 603-616) continues at that Pc,
  marker or bytecode alike. Tail call and deopt are THE SAME mechanism.
- **`EngineWasmCompileEnv`**: every encode is an interned resume marker
  (`EncodeResumeMarker`) — call target = marker(callee, 0), a CP's BP =
  marker(self, retry-cursor), a continuation = marker(self, cursor); deopt
  pc = linked base + local offset (the pre-link CompiledPredicate offsets
  match the linked program 1:1; the linker only rewrites operand VALUES).
  Indirect builtins (IsCall/IsDollarCall) deopt at the call site;
  call_builtin carries the env trim in the high half of the BuiltinId slot.
- **`WasmTierDelegate`** (Embedding): the verdict loop as a
  `PredicateDelegate`; mirrors the interpreter's CallBuiltin/ExecuteBuiltin
  (TrimEnv before the impl, `BuiltinReturnPc` = marker or Cp, StampBuiltin).
  Fail returns false and the interpreter's backtracking re-enters through
  the wasm CP's marker BP — proven with findall enumerating through wasm
  CPs.
- **`DesktopWasmRunner`** (Compiler.Wasm): a copy-in/copy-out image over the
  library's wasm-to-IL engine — EVERYTHING in a cell is an INDEX, never an
  address, which is what makes the copy model sound; the FINAL tops bound
  the copy-back (whatever sits above is dead). Arity mirror via `TryLookup`
  (the id space has HOLES from atom GC + publication races).
- **`WasmPromotionStore`** (Embedding, no reference to the wasm backend —
  the world injects `Promoter`): counters + threshold + rejects; installs
  through `RegisterBoundDelegate` ⇒ markers, rewrites and EVICTION shared
  with IL. Hooks: `Tier1DispatcherAdapter.OnDispatch` (ahead of the IL path)
  and `IsPermanentlyBytecodeOnly` (with wasm on it consults the wasm reject
  set — without this the linker rewrites to CallBytecode and kills the
  dispatch).
- **TRAPS CAUGHT**: (1) the `__query__` wrappers reuse one functor id with a
  different body per query — promoting one REPLAYS the old query (the IL
  store's exclusion is now shared); (2) markers are sequentially interned
  pairs, NOT base+fid*stride arithmetic; (3) consulted functor ids are
  module-scoped — do not guess fids by re-interning names in tests.

Tests: `EngineWasmTierTests` (4) — nrev/app recursion via markers,
cut+findall backtracking into wasm CPs, floats + reserved builds + the
general unifier, a control engine. 92/92 of the wasm project green.

### PHASE 2 COMPLETE — runs in the browser, MEASURED

Browser half: `RuntimeCaps.SupportsWasmCodegen` (the `Shumway.WasmCodegen`
switch, default false, only Shumway.Web turns it on); `BrowserWasmRunner`
(`fixed` pins over the real arrays — D2: managed only runs with the wasm
bailed, so the pins last exactly the call; pinned mailbox; table index
cached PER THREAD via ThreadLocal + synchronous registration through spike.c
— the EM_JS registration is synchronous in the calling thread, no runtime
thread needed; bytes patched to shared with WasmSharedMemory; per-module
register demand — `EnsureWasmRegisters` BEFORE taking the view, an
out-of-range store corrupts whatever lies next); `BrowserWasmTier.Attach` in
`BootEngine` (process-wide pinned arity mirror, append-only). The
`#wasmtier[=rounds]` probe (two engines side by side, correctness
cross-checked first).

**Run in headless Chrome, measured** (docs/benchmarks/browser.md):
- correctness: all 3 goals (counter/nrev/tak) agree, tier vs Tier-0;
- **counter 300k: ~100-220x** (8-16 ms vs ~1665 ms — the self-tail stays in
  wasm, the only boundary is the one `is` per turn);
- **nrev 200×5: 1.2-1.4x** (call+alloc heavy: the per-element nrev→app
  handoff bounces through markers, and heap pressure deopts at the
  watermark);
- **tak: bounded** — NOT by builtins (its arithmetic is open-coded:
  `a_int_cmp`/`a_int_bin`, zero BuiltinRequest); the tax is the 3 NON-TAIL
  calls to tak per invocation (the tail `execute` stays in wasm), each with
  two boundary round-trips. Verified by disassembly.

The spread NAMES the three bail seams and none is a correctness limit (deopt
returns them to the tier they were on). The MEASUREMENT reorders the plan:
the dominant seam for tak AND nrev is the **non-tail inter-predicate call**
(it bounces through the interpreter), NOT builtins. The big lever is a
direct wasm→wasm call (resolve the callee's index and call it instead of
verdict 2) — the measured priority for the next phase. Open-coded builtins
help builtin-dense code, but the data says calls come first.

Test trap caught: `EngineWasmTierTests` runs LIVE engines ⇒ shares the
global AtomTable/FunctorTable; in-process assembly parallelism must be
DISABLED (as Embedding does), or another class interns functors under a
running engine's feet.

## Phase 3 — AOT: RETHOUGHT (baking bytes is redundant)

The original design (baking `.wasm` + `WasmBindSite[]` into the bundle) does
NOT pay for its complexity, unlike persisted IL, for a concrete reason:

- Persisted IL bakes ASSEMBLY bytes because compiling IL is EXPENSIVE
  (`Reflection.Emit` + JIT); skipping that at load time is worth it.
- Generating WASM bytes is CHEAP (`WasmPredicateCompiler` just emits bytes,
  no JIT). The expensive cost — instantiating/JITting the module — is paid
  by the browser AT LOAD TIME regardless, whether the bytes come from the
  bundle or are generated on the fly.
- Moreover the module's encodings (markers) are PER PROCESS (pairs interned
  at runtime), so baked bytes are not portable without imported globals
  (D6) that the loader computes FROM the `CompiledPredicate` — which the
  bundle ALREADY carries. That is: baked bytes would be redundant with the
  stored `CompiledPredicate`.

Conclusion: for WebShumway the JIT path (phases 1-2) ALREADY delivers what
AOT would (predicates on Tier-1 from the first call), because wasm codegen
is cheap enough that the promotion threshold's warmup is negligible. The
useful form of "AOT" would be eager priming at load (promote the bundle's
predicates at threshold 1 on load), which reuses the whole JIT path with no
new bundle section — and even that is marginal.

**AOT is deferred: it adds nothing over the measured JIT.** If it is picked
up again, the right shape is priming at load, NOT baking bytes.

## Phase T — Tests (parallel to 1-3)

- NEW `tests/Shumway.Tests.Wasm/` — desktop xUnit with no browser: modules
  with non-shared memory executed by the library's wasm-to-IL engine against
  a mailbox/memory harness, + differential runs vs Tier-0 over the T corpus.
- Browser: extend `wwwroot/selftest.js` with a wasm section (promote, re-run
  the selftest corpus, compare answers).
- Regression: the full `Shumway.Tests.Embedding` green with the switch false
  (the default) everywhere.

### The performance round's DECISION — options weighed

With the diagnostic in hand (the cost was ~150 µs of MONO-INTERPRETED C# on
every module entry, not the ~0.3 µs boundaries nor the ~3 µs of wasm), three
paths were weighed:

- **(A) The hop inside wasm** (`call_indirect` through an imported function
  table + a per-thread functor→index map in linear memory): zero C# per
  hop, the theoretical ceiling. AGAINST: only testable in a browser, a
  foreign-realm index traps the worker SILENTLY (the phase-0 lesson), and
  it needs new wasm mechanics (table import, per-thread map).
- **(B) A C#-level CHAIN over a shared mailbox**: pin + fill ONCE per
  delegate invocation; between chained modules the mailbox already holds the
  scalars the wasm itself synced on return, so a hop is a marker decode + a
  dictionary probe + a raw call (~4-15 µs interpreted vs ~150 µs). FOR: no
  new wasm mechanics, fully testable on the desktop (the copy world), and it
  captures ~90% of the win.
- **(C) Cheapening the per-entry marshalling** (cache pins, partial fill):
  discarded — the 24-slot fill IS the cost under the interpreter; there is
  no cheap version of "C# per entry".

**TAKEN: (B), with (A) noted as the residual lever.** The criterion: maximum
measurable win at minimum risk with desktop tests; (A) is only justified if
a real corpus shows the residual interpreted switch dominating (today it
bounds tak at 3.4x — already above the 2x gate). As a bonus, implementing
(B) uncovered two correctness bugs (over-cut from a stale B0; an untrailed
bind surviving backtracking) that (A) would have buried under a more opaque
layer.

### POST-measurement performance round: CHAINS + inline =/2 + trail-first

The fine-grained measurement (wall/inWasm/stage split) revealed the real
enemy: MONO-INTERPRETED C# per entry (~150 µs of staging vs ~3 µs of wasm —
Mono interprets the whole runner in the browser). Three designs in cascade,
each dictated by the verdict diagnostic (never by hypothesis — two earlier
hypotheses, the watermark and tak's builtins, DIED against the diag):

1. **The CHAIN model** (replaces per-entry): `IWasmExecutionWorld` +
   `IWasmChainContext` in Core; a delegate opens ONE chain (pin + fill once)
   and hops module-to-module over the mailbox the wasm itself keeps synced.
   A switch = marker decode + dict + raw call. Per-switch guards: watermark,
   cancellation, wakeups (only builtins queue them mid-chain). A builtin =
   SyncEngine → impl → RefreshFromEngine (the arrays may have been REPLACED
   by growth). Worlds: `DesktopWasmWorld` (one image, copy-in/out PER CHAIN)
   and `BrowserWasmWorld` (GCHandle pins per chain, a pinned mailbox per
   context — nesting through sub-engines/reentrant-solve works because the
   builtin path re-syncs around it). nrev: 1.3x → ~35x.
2. **=/2 open-coded** (`IsInlineUnify` in the env): the `A = Z` in tak's
   leaves was ONE host exit per leaf (~16k). It is now the same two-cell
   unify get_value uses, at all 4 call-site shapes. tak's builtins: 16k→0.
3. **A SOUNDNESS BUG caught by the diag: trail-first at the binds.** The
   bind emitted the STORE before the trail-space check; with a full trail
   the deopt left an UNTRAILED bind behind (survives backtracking =
   unsound) and the interpreter's re-run saw the var already bound → never
   trailed → the trail never grew → a deopt STORM (14,912, one per leaf, TR
   stuck at the limit). The general unifier already did trail-first WITH
   the comment; the inline binds did not. All funnelled through ONE
   trail-first `EmitBindDa`. Deopts: 14,912→36.

Also: the earlier over-cut fix (SetB0 parity — the CutBarrier slot is
refreshed at EVERY dispatch, self-tail included; regression `w/2` with
per-level `d/1` CPs: 4 solutions, not 1).

Final browser numbers: counter ~90-250x, nrev ~31-39x, tak ~3.4x (the 2x
gate cleared on all three). What remains in tak/nrev: the interpreted switch
(~4-15 µs); the next lever is the tail hop IN wasm (call_indirect + an
imported table), an arc of its own.

## Phase 3' — The direct wasm→wasm call (the measured lever, its own arc)

The measurement points here, not at AOT nor at builtins. The analysis of
what is tractable and what is not:

- **The NON-TAIL call (tak) is NOT cheaply removable.** A non-tail `call`
  fixes CP and the callee returns through CP; in a predicate-JIT the fail of
  a deep callee can unwind CPs many frames up, which a recursive C stack
  does not model. Keeping non-tail calls in wasm = moving the whole dispatch
  LOOP (with backtracking over the CP stack) into wasm = "compiling the
  engine to wasm", not a predicate JIT. A separate large arc.
- **The TAIL call to another functor (nrev→app) IS tractable.** A tail call
  has no continuation to preserve (it IS the last goal, it inherits CP): the
  module could `call_indirect` the callee's `run(mailbox, 0)` and return its
  verdict directly (tail semantics: the callee's result IS the caller's).
  Requires: a per-thread `functorId → callee table index` map mirrored into
  linear memory (the module reads the index and call_indirects; 0 = not
  registered on this thread yet, fall back to verdict 2). It attacks the
  nrev→app handoff (app's internal recursion is already a wasm self-tail).
  RISK: a wrong index = silent corruption/trap; it needs the fallback and
  careful tests. This is the arc's correct entry point.

**Status**: superseded by the GROUP-MODULE design below before any code was
written -- the table import never happened.

### Phase 3'' — GROUP MODULES supersede the table import

Re-examining the alternatives turned up a design strictly better than the
`call_indirect` hop on every axis: **compile the whole set of promoted
predicates into ONE wasm module**, with the LINKED addresses as the unified
pc space (every predicate's bias is its linked base, so pcs never collide
and a deopt pc needs no translation). Consequences:

- **A cross-functor call is an internal `br_table` jump** -- the same
  mechanism the self-tail already uses, generalised: "self" becomes "in
  group". No table import, no per-thread functor→index map, no silent-trap
  risk, and fully desktop-testable (the whole reason (A) lost the last
  round evaporates).
- **It covers NON-TAIL calls too**, which the table design could not: a
  call site bakes `Cp = marker(self, resume-cursor)` as a constant and
  jumps to the callee's entry; the callee's PROCEED compares Cp against
  the group's known marker constants (collected in the cursor pass) and
  jumps straight to the caller's resume -- the interpreter's marker path,
  done inside wasm. tak's three non-tail calls per invocation become
  internal jumps. A foreign Cp still returns the Success verdict.
- **Backtracking across group members stays native**: the shared fail case
  compares a popped BP against ALL the group's BP markers; only foreign
  CPs return Fail to the host.
- **Cursors go global** (one space for the whole module) and the markers
  carry (fid, global cursor), so the interpreter's foreign re-entry path
  needs no per-delegate translation and `addrByCursor` is the identity on
  the biased pcs.
- **Cost**: promotion rebuilds the group module (codegen is measured-cheap;
  instantiation is one per promotion, amortised); the boundary guards
  (watermark at proceed-jump, flags at calls) keep GC and interrupts
  honest, exactly as the chain's guards do today.

The chain driver stays as the OUTER loop (entry, builtins, deopt, foreign
callees); what the group removes is the interpreted per-switch cost for
in-group hops -- the ~4-15 us that bounds tak and nrev.

**SHIPPED and MEASURED.** The pieces: `WasmPredicateCompiler.CompileGroup`
(sections with biased pcs; `Sec/Bias/SelfFid` per instruction; the proceed
jump table collected in the cursor pass; the shared fail case over every
member's BP markers; the in-group branches in call/execute); markers encode
(fid, ADDRESS) everywhere -- BPs, return markers, builtin resumes -- so
choice points and `BuiltinReturnPc` survive group rebuilds (cursor ordinals
renumber; addresses never move). The worlds install BUILDS (module + maps);
an open chain keeps the build it captured, so a nested promotion cannot
pull the module out from under it; the delegate resolves (fid, address) to
the captured build's cursor at entry. The single-predicate `Compile` is now
`CompileGroup` of one, which kept the whole existing suite as the guard --
93/93 stayed green through the refactor with no semantic edits.

Browser numbers (headless Chrome, best of 5): **counter ~208x, nrev ~75x,
tak ~77x**. The diagnostics pin the contract: nrev(200) = 2 chain entries,
ZERO switches; tak(14,10,4) = 37 entries (all trail-growth deopts), zero
switches, zero builtin exits. tak gained a further ~27x over the chain
model; nrev roughly doubled. A desktop test
(`InGroupCallsNeverLeaveTheModule`) pins switches == 0 for the warmed
group.

## Phase B — Benchmarks + close (~1 week) — DONE, gate cleared ~50x over

The `#wasmbench[=rounds]` page runs the five programs (counter, tak, nrev,
crypt, zebra), each in its own engine pair, best-of-rounds, against plain
Tier-0. Result (headless Chrome, best of 5): counter 240x, nrev 74x, tak
75x, crypt 117x, zebra 56x — **geomean ~97x** against the 2x gate. Report
with the full attribution story in `docs/benchmarks/browser.md`.

The round's two findings, both caught by the per-program diagnostics rather
than by guesswork: crypt's `\==` chains cost 183k builtin exits (fix:
==/2 and \==/2 open-coded for atomic cells — one 64-bit compare; crypt
went from 31x SLOWER to 117x faster), and crypt/5 / zebra/3 never promoted
at all because a wasm caller's forward call entered the callee's bytecode
without being counted as a dispatch (fix: the forward-marker fallback routes
through OnDispatch; 283k chain re-entries became 5). The type-test tally
question the plan left open is answered: NO — the whole Van Roy corpus
produced two builtin requests total, nothing to inline.

ADR-050 records D1–D7 (satisfies the decision policy: new backend + new
dependency ⇒ ADR).

## Group partitioning — one module, K functions under the JIT cliff

`jit_compile(all)`'s 529-member group exposed a limit no validator
enforces: a single `run()` body of ~640k instructions crosses the JIT's
compilation cliff (RyuJIT on the desktop world, Liftoff bailing to
TurboFan in the browser) and takes minutes to enter — while 634k takes
seconds. The module is therefore emitted as: function 0, the exported
dispatcher (routes a cursor to its partition by range, loops on
continue-cursors — a partition returns `cursor + 0x100` for "not mine,
continue there"); functions 1..K, partitions cut at member boundaries
under a budget of ~2,500 WAM instructions (~100k emitted each); function
K+1, the fail/proceed resolver holding the only full BP→retry-cursor and
Cp-marker→resume-cursor chains (partitions chain just their local
subsets — self-backtracking and recursive returns — and hand a miss over
via the FAIL/PROCEED pseudo-cursors); function K+2, the general unifier.
In-partition jumps, the overwhelming majority, remain internal branches;
a cross-partition transfer spills the mailbox scalars and re-enters
through the dispatcher, tens of native instructions. Moving the
group-wide chains into the resolver also removed the quadratic term
every Proceed site paid (the 529-member module shrank 5.5 MB → 2.9 MB).
Nothing outside the compiler changed: same export, same mailbox
contract, same global cursors and markers.

The helpers came to six, functions K+2 to K+7: the general unifier, term
identity, arithmetic evaluation, the walks of `ground/1` and
`acyclic_term/1`, and the standard order. A module carries a helper's body
only when its code calls it, and a stub that traps in the slot otherwise,
so a one-predicate module's fixed cost is what it uses: 3.4 KB on average
over clpfd's thousand predicates, against 7.2 KB with every helper in every
module.

## A large predicate: several functions, and its keys by halving

The budget cut a module between its members, so a member was one function
however large. A generated table of facts is such a member, and three things
went wrong with it, measured in a browser on tables of 2,000 and 8,000
facts and predicates of 300 rules (`#wasmprobe`, Tier-0 against the tier):

- **The function was never optimized, and compiling it took the machine.**
  A table of 2,000 facts was one function of some megabytes. The browser
  compiled such functions in its background pool for minutes: six
  processors in seven pool threads beside the one the engine ran on, so on
  an eight-thread machine everything in the page ran three to five times
  slower, the interpreter's own loops included, and stayed so with the tier
  turned off again. The same loops over small tables kept the page on one
  processor and their times steady.
- **A member past 20,000 instructions was refused.** It stayed on Tier-0,
  and every call of it from compiled code left the module: the tier ran a
  loop over a table of 8,000 facts ten times slower than the interpreter.
- **The keys of an index were compared in turn.** A call of the last of
  2,000 keys, or of a key no clause has, paid for all of them.

So:

- A member of more than `MemberCutInstructions` (2,000) is cut into
  functions of about the partition budget each. The cut falls only at the
  entry of a clause or of an instruction of the index (a switch's targets,
  a `try`/`retry`/`trust` and its clause, the clauses of a `try_me_else`
  chain from the entry), never inside a clause: a clause's body stays one
  function. Nothing else changed to allow it. A partition is a range of
  cursors, and a jump to a cursor of another partition was already a
  transfer through `run`. A smaller member stays whole, so a jump from its
  index to a clause is a branch as before.
- The refusal by instructions is gone (`MaxMemberInstructions` has no limit
  by default). A function that comes out larger than a browser takes is
  still found when it is written, and its member left out.
- `run` finds the partition of a cursor by halving the partitions, where it
  tested them one after the other: a large member is tens of partitions.
- A switch of more than `KeyScanLimit` (8) keys is searched by halving
  them, ordered by their cells, down to eight compared in turn. Integer
  keys are the same in every process, and so are the cells of atoms and
  functors in a module compiled for the process that runs it
  (`IWasmCompileEnv.CellsAreFinal`): there the order is baked.
- A module baked for another process carries sentinels for the cells of
  atoms and functors, resolved when it is installed, and their order is
  not known before. It carries each such table by name
  (`WasmOrderedKeys`: every key with the cursor its clauses start at) and
  names a key and its cursor by rank, two relocations of their own
  (`OrderedKey`, `OrderedCursor`). The install resolves the cells of a
  table, orders its keys by them, and writes each rank's cell and cursor at
  its sites. The cursor has to be written too: which clause a rank leads to
  follows from the order. With continuation functions a jump names the
  function of its cursor as well, which a rank does not say, and such a
  module keeps the comparisons in turn.

Milliseconds for a million calls (or solutions), the best of two rounds,
with the page on one processor through the timed passes:

| Loop | Tier-0 | the tier |
|---|---:|---:|
| a key of 2,000 facts | 2,080 | 220 |
| the last key | 2,065 | 213 |
| a key no fact has | 2,581 | 200 |
| an integer key of 2,000 | 2,092 | 224 |
| a key of 8,000 facts | 2,063 | 224 |
| the last key of 8,000 | 1,996 | 221 |
| a member of a group, 20 groups of 100 | 2,273 | 256 |
| a member no fact has | 2,786 | 287 |
| each of a group's 100 | 675 | 210 |
| each of the 2,000 | 686 | 383 |
| the 150th of 300 rules behind a guard | 2,569 | 508 |
| the 150th of 300 rules with no index | 2,546 | 451 |

Before, at a tenth of the calls and with the pool compiling, the tier took
368 to 432 ms for the key of 2,000 against the interpreter's 126 to 213,
930 to 1,103 for the last key, 2,242 to 2,475 for the key of 8,000, and
174 to 216 for each of the 2,000 against 47 to 84.

What it costs: the code of a table is still code per fact, about 1,700
bytes of module a fact (a table of 7,000 facts is 94 functions and
11.7 MB), and for some ten seconds after a module that size is installed
the browser compiles it on every thread. A measurement taken in that
window is of the compiling: a probe over large predicates needs loops long
enough to outlast it.

## The prebaked prelude — a relocatable module in the bundle

`shumway-link --wasm` compiles the linked bundle's static predicates
into one RELOCATABLE module (`WasmRelocatableModule`) and stores it in
the bundle's own trailer; a host with a wasm world installs it when the
bundle is loaded. The web build links the stdlib bundle with `--wasm`,
so the boot installs the whole prelude in a few hundred milliseconds —
the ~7 s browser-side compile of `jit_compile(all)` paid once per
build instead of per session, and `all` itself drops to milliseconds
(nothing left to compile but user code).

Nothing process-local is baked. Every immediate the code names outside
itself — an interned atom or functor id, a resume marker, a linked
address, a builtin id, the module's own id — is compiled as a SENTINEL
of fixed LEB width and recorded by NAME (`RelocatingCompileEnv`); the
install resolves each name against the loading process and patches the
sites. What the code depends on beyond names is recorded as evidence
and re-checked: the builtin-form decisions (inline unify, inline
compare, direct call) and a shape fingerprint of each member's bytecode
(the cursor offsets were taken against it). A mismatch names the
divergence and the module is not installed; the tier compiles lazily,
as it would without the bake.

The module installs into the ordinary world, with the ordinary module
id the world hands out, so a later promotion is a sibling module and a
call between the two is the same in-wasm hop as between any two
modules. The install happens at the first link after the load (the
query setup drains `PendingWasmModules` right after building the static
link), or at the host's boot, which installs eagerly so the first goal
does not pay for it.

One intern-order hazard was found on the way, before the relocation
made it moot: the clpfd builtin classes interned atoms in static field
initializers, and beforefieldinit cctor timing differs between Mono and
CoreCLR. Interning now happens inside Register().

## The boards.pl round: relink, attvars, and what is still not understood

`use_module(library(clpfd))` plus `jit_compile(all)` plus a queens goal
reported "Encountered reserved_invalid opcode ... bytecode corruption".
Pulling that thread produced three findings and two honest gaps. The gaps
are written down here because a tidy story that does not fit the evidence
is worse than an open question.

### A consult relinks everything, and that contradicts an older claim

Measured with a probe over the static link: consulting two plain facts
moves the linked address of every one of the ~530 prelude predicates.
Library loading moves them further.

**RESOLVED, and not where this looked.** The group-module design rests
on markers and BP encodings carrying (functor, ADDRESS) rather than
cursor ordinals, so that "a promotion renumbers cursors, but addresses
never move". That premise was right and the ENGINE was breaking it: the
static region was laid out with consulted code before the precompiled
prelude, so every consult moved everything. The engine now lays the
region out append-only, and a reconsult leaves the superseded version in
place as a dead region, so an address survives both (PR #116, ADR-015).

This tier keeps a translation layer anyway — the boundary tick refreshes
a (functor -> live address) map on every world, and each place a BUILD
address crosses into the live code space passes through
`WasmBuildAddressIndex` — as a belt against a future layout change, and
because eviction on a genuine REDEFINITION is still wanted. With the
engine holding addresses still, it is a no-op in the ordinary case.

**Known hole in that layer.** One field can hold addresses from either
space: a resume marker's payload is BUILD-space when a module baked it
and LIVE-space when the interpreter made it. Resolution looks the payload
up in the build's `CursorByAddress`, so an interpreter-made marker misses
after a relink and the chain exits instead of continuing. That is a
performance leak, not a correctness one, and it is unmeasured. The clean
fix is to tag the space or to keep a live->build reverse map at entry.

### An attributed variable's cell must not be copied — but the observed
### bytes do not match the tidy explanation

An AttVar cell exists only at its home: `Deref` does not follow it, so a
copy elsewhere is an orphan the attr table knows nothing about, and
`get_attr` then failed with a missing-key exception. `EmitUnifyTwo`
(get_value_x / get_value_y) lacked the normalisation that
`unify_value` and `unify_variable` already applied, and adding it
(bind Ref(home) instead of the raw cell) makes the corruption go away —
red-proofed: reverting the emitter change fails the new test.

The gap, still open: the write caught by an image diff was
`heap[29]: Ref(29) -> (AttVar, payload 0)`. A COPIED attvar would carry
its home in the payload, not zero. So either the source cell was already
(AttVar, 0) — itself a corruption one step earlier — or something applied
the AttVar tag to a zero payload. The normalisation is right on its own
terms (an attvar cell must not be copied) and is red-proofed by a test,
but the byte pattern is unexplained.

What the corruption ITSELF turned out to be is the moving addresses
above: with the engine's layout stable, `X in 1..3, X #> 1, X = 2` with
the whole clpfd library promoted answers correctly, five of five on the
desktop world and in the browser, where every earlier run ended in
"reserved_invalid opcode ... bytecode corruption". Attributed variables
were not the defect; they were the shortest path to observing it.

### Attvar-hooked libraries were excluded, and are not any more

A library that registers an attribute-unification hook was briefly kept
off this tier. That was containment for the corruption above, and it went
away with the cause: clpfd is promoted again, and the shapes that used to
crash pass.

The performance claim that also argued for it — promoted clpfd labeling
timing ~8.5 s against ~0.5 s on Tier-0 — was never soundly measured: the
two numbers came from different harnesses over different goals, and
repeats of one configuration varied 8.5-59 s. It is not a result, and
nothing rests on it now. If the question comes back, it needs a
back-to-back A/B in one harness.

### The guard that cost 100x, and the method that caught it

The same round added an extra-trail guard to the fail case. The phase-B
bench then read geomean 1.5x where it reads ~100x, with entry counts up
four orders of magnitude (zebra 5 -> 173,011 chain entries). The cause
was a type error, not a design one: the guard compared the RAW ctl cell
(a `RawInt`, tag bits included) against the plain mailbox top, so the
comparison was always unequal and every failure exited to the host. The
guard was also redundant — the retry or trust case a fail jumps to opens
with `EmitRestoreCommon`, which already steps aside when the CP's
extra-trail top differs — so it was removed rather than repaired.

Two lessons worth keeping. Comparing a cell against a scalar is a class
of bug the emitter invites (cells carry tags; mailbox slots do not), and
the bench is what found it: no test failed, and no reasoning found it
either — an A/B with the guard in and out named it in one run. Bench
after removal: geomean 106.6x (counter 292x, nrev 69x, tak 73x, crypt
128x, zebra 73x).

### The restore path had never actually run

The guard above was removed as redundant because `EmitRestoreCommon`
"already steps aside when the CP's extra-trail top differs". It did step
aside — on every single retry and trust, for a reason that had nothing to
do with the extra trail.

`EmitRestoreCommon` reaches the choice point's control block by adding the
arity to the frame base, and it scaled that arity by four. A cell is eight
bytes. With arity 3 the pointer landed twelve bytes short, so every load
off it read the second half of one cell and the first half of the next.
The extra-trail slot came back as `0x24C0000000` where the frame actually
holds `RawInt(0)` (`0xC000000000000000`, which wraps to the 0 the guard
wanted). Unequal, always. The register-restore loop above it indexed both
the register bank and the stack the same wrong way.

What makes this worth a section is the failure mode, not the typo. A
backend that may hand work back to the interpreter can be **wrong in a way
that looks exactly like being right, only slower**: the deopt discarded
the bad restore, the interpreter re-ran the whole instruction, and every
answer came out correct. A differential against Tier-0 cannot see this,
and neither can a conformance suite; both were green throughout.

What it cost: `once(queens(10,_))` entered the tier 379,669 times and
stepped aside 379,661 of them — one full image staging per backtrack.
Fixed, the same goal enters 8 times and steps aside never, because the
backtracking now stays inside the module (5,888 ms to 4,794 ms on the
desktop world, where Tier-0 already runs under a JIT; the browser's
interpreted Tier-0 should show more).

What caught it: counting the step-asides **per pc** and naming each site
by its instruction. The total alone said nothing actionable, and both the
standing hypotheses — clpfd, attributed variables — were wrong. The
ranking put `Trust` in `select/3` and `permutation/2` at the top and the
question answered itself. `WasmTierDelegate.DeoptRanking()` keeps that
ranking and `jit_compile(status)` prints it.

The regression test is `tests/Shumway.Tests.Wasm/RestorePathTests.cs`: deep
backtracking on the tier with `deopts == 0` asserted. Nothing in it binds
an attributed variable, so there is no legitimate step-aside to allow —
which is what makes zero the right bound rather than a small number.

## Many small modules — the hop inside wasm (phases 0-5 DONE)

The group was one module because one module per predicate meant a "switch"
per cross-module call costing 4-15 us. That cost was never wasm: it was the
marker decode, the dictionary probe and the chain close/reopen, all in C# the
browser runs interpreted. Inside wasm the same crossing is a
`return_call_indirect`. Adding a member to the one module renumbered every
cursor and re-emitted the whole thing, so promoting n predicates one at a
time cost n(n+1)/2 compilations: 136 builds for `boards.pl` against 3 in
batch, and a batch of 854 predicates took 4 to 13 seconds in the browser.
That is not a JIT.

Two separable claims drove the order of work: **A (dispatch)** — resolving a
marker should be an indexed read, not a chain of baked comparisons, which is
true of the monolith on its own; and **B (splitting)** — once resolution is a
table, the "not mine" case can be a tail call into the owning module instead
of a verdict to the host, and then predicates can compile one at a time. The
spike for B came first because it was the cheap way to kill the arc; A next
because it pays on its own and builds the table B needs.

### Phase 0 — the spike (GO)

Hand-built modules with the production signature `(mailbox, cursor) -> i32`,
importing `env.memory` and the thread's function table, ping-ponging through
`return_call_indirect`. Measured in Edge headless
(`docs/benchmarks/wasm-split-spike.md`): **6.1 ns per hop**, and 50 million
hops across five rounds without the stack growing. That second part is the
one that could have ended the arc — a Prolog program makes millions of calls
and in the WAM a call IS a jump, so a tail call compiled as an ordinary call
has no fallback. It also confirmed that a table import is live rather than a
snapshot: a module reaches slots `addFunction` adds after it was
instantiated, which is what lets modules appear one at a time. The emitter
library's wasm-to-IL engine runs `return_call_indirect` through an imported
table, so xUnit exercises the hop with no browser (the `#wasmsplit` hook
keeps the browser number).

### Phase 1 — the instrument

The blind spot of this arc is that a wrong translation still answers
correctly: a deopt or a host round trip makes the interpreter redo the work,
and no answer-comparing test can tell. The counters in `WasmTierDelegate`
are the only defence: `DiagEntries`, `DiagSwitches` (host round trips),
`DiagInWasmHops` (crossings that stayed inside wasm, counted through the
`WasmAbi.HopCount` slot), `DiagForeignExits`, `DiagBoundaryExits`,
`DiagDeopts`, `DiagBuiltins`, and the per-(functor, address) rankings beside
them. The two-worlds fixture (`TwoWorldsCrossingTests`) pins the exact tuple:
two worlds cost the same as one (equal entries, hops > 0, switches, foreign
exits and deopts all 0). Every bug of phases 4 and 5 was caught by a counter,
never by an answer.

### Phase 2 — the resume table

A resume marker is ALREADY a dense id: `EncodeResumeMarker` interns the
(functor, address) pair in a process-wide pool and returns `Base + denseId`,
so resolving one is a subscript, not a search. The table is a dense `i64`
array in linear memory, indexed by `marker - ResumeMarkerBase`, one row per
marker: `((moduleId + 1) << 40) | (function << 20) | cursor`, zero meaning
"not resolvable in this engine". The function field is 0 for a module entered
through its run, and names the function holding the cursor in a module of
continuation functions (ADR-061, The wasm tier). Its base and length sit in the mailbox
(`WasmAbi.ResumeTableBase`, `ResumeTableLength`), like the functor mirror.

The table is PER ENGINE, and that is not negotiable: functor ids and the
marker pool are process-wide, but bytecode addresses belong to an engine's
code space, so two engines running the same program mint the SAME markers
for DIFFERENT code. A global table would resolve one engine's marker into
the other's module; the desktop tests, which create dozens of engines per
process, are the first to bite.

The host side of `IWasmChainContext.TryResolve` reads the same rows, so the
host's answer and the module's answer are one derivation of one fact. A
relink rewrites no row: a marker names a build address and the table is
keyed by baked markers; live-address translation stays on the host path.

Call, proceed and fail became one code shape — a probe (`EmitResumeProbe`):
subscript the row; if the owner is this module, branch to the cursor
locally; otherwise the foreign case. `EncodeCallTarget(callee)` is
`marker(callee, 0)`, so a call is the same probe. Turning the baked chains
into that read paid before splitting anything: the prelude and clpfd went
from 5,594,098 to 4,095,932 bytes (-26.8%), because a million and a half
bytes of that module were comparisons, and failure went from O(sites) to
O(1).

### Phase 3 — the pinned engine thread

A module is registered in the CALLING thread's function table: with threads
on, every worker has its own table and only the memory is shared, so a pool
that hands out a different thread each time makes every module pay
registration again there (37 ms for one big group; with many modules it is
per module per thread). `WebShumwayApp` runs all engine work on one
dedicated thread through a queue (`OnEngine`), which also subsumes the
semaphore it used to hold. The `#wasmthread` probe asserts the pinning by
reporting the managed thread id of a series of engine calls.

### Phase 4 — the hop

The foreign case of a probe, inside wasm:

```
idx = i32.load(ModuleIndexBase + moduleId * 4)
idx < 0  ->  verdict to the host (not registered on this thread)
spill the scalars; mailbox[Cursor] = cursor
return_call_indirect (i32, i32) -> i32 at idx
```

The two-level indirection `moduleId -> table index` is deliberate:
re-registering on another thread rewrites an array of N module entries, not
M marker rows. The module id is BAKED into the module at compile time
(`CompileGroup(..., moduleId)`) and the install refuses a module compiled
for another id: the mailbox belongs to the chain, and after a hop the callee
would otherwise compare row owners against the caller's id and dispatch
foreign cursors as its own. That was one of three correct-but-slow bugs the
counters caught; the other two were one linear memory per world (a hop
tail-called the sibling with a mailbox address that only existed in the
caller's memory — the desktop now shares a `DesktopWasmSpace` between the
worlds of one engine, as emscripten's memory already is) and a pre-table
shortcut in the proceed path that returned Success to the host before
probing.

After hops the host cannot know which module it is hearing from, and a
deopt pc or a builtin's return address is in THAT module's build space:
every verdict writes `WasmAbi.CurrentModuleId`; a hop writes nothing there.

### Phase 5 — N modules

`WasmModuleRegistry` (per engine, over the resume table) replaces the
single-slot "current build": a functor belongs to at most one module;
installing a module whose functor is already covered is a TAKEOVER (the old
rows are cleared, the old module stays but is unreachable through the
table); `Evict` removes the functor and zeroes its rows; modules are never
removed. `Contains` is a dictionary probe, `TryResolve` a row read,
`RegisterDemand` the maximum over the live modules. Relink reconciliation is
per functor (`CodeHash`, `ReconcileWithLink`): a changed hash evicts the
functor and it is re-promoted into a fresh module against live addresses.

The takeover raised one question about the hot path. A member reaches a
sibling of its own module by a baked jump to the sibling's entry cursor,
and a jump does not consult the table: a redefinition of `leaf/1` that
evicted only `leaf/1` left `caller/1` answering from the dead region while
`leaf(X)` itself answered the new clauses (`WasmRelinkEvictionTests`).
Routing sibling calls through a probe fixed that at a measured cost that
was noise on the desktop and an estimated 1-2% on call-heavy code in the
browser, paid by every call forever; the chosen fix pays at eviction time
instead. **The registry records each module's baked call graph** (the
member-to-member pairs of `WasmGroupEntry.CallSites`, or of the
predicates' own `CallSites` for the baked prelude) and, when a functor
leaves a module -- `Evict`, or a takeover in `Install` -- **evicts the
module's baked callers of it, transitively** (a worklist over
`BakedCallersOf`, restricted to members the module still owns). Both
report the full set; `WasmPromotionStore.Displaced` drops those delegates
so they run on bytecode and re-promote against the live code, and the
relink test now checks that `caller/1` comes back in a fresh module while a
bystander stays in its old one. The invariant, stated at the jump site: a
baked jump never reaches code the table has left behind, because the
jumper leaves first. A probe that resolves to the same module is a local
branch and is not counted as a hop.

The bytecode side has the mirror trap. The linker bakes the tier's state
into the persistent program: a callee that can never promote gets
`CallBytecode` sites (no dispatch hook, so no counting), one that already
has a delegate gets `CallIl` sites (no bytecode), and the program stays
linked until the next consult. Two events break that between queries.
Attaching or enabling the tier on a live engine (`jit_compile.` after a
query ran) left every static site bytecode-only: nothing below the top
level was ever counted or promoted. `IlPromotionStore.PromotabilityChanged`
now fires when the verdict can flip (its threshold or the wasm store's
crossing zero, a store attached, a delegate bound by hand under no tier)
and the engine invalidates the persistent program, so the next query
relinks. And an eviction that comes AFTER the sites were rewritten -- the
lazy mode's tick evicts a redefined delegate right after the throwaway
query rewrote its sites, and nothing recompiles it -- left `CallIl` sites
with no delegate: a hard "invariant violated" throw at the first call. The
interpreter now resolves the delegate before any side effect and, on a
miss, heals the site back into the plain `Call`/`Execute` (the address
comes from `ITier1Dispatcher.AddressOfFunctor`) and dispatches it again;
the healed site counts and promotes like any other.
`CallSiteTierChangeTests` pins both, with the tier turning off as the
counter-proof.

The browser attaches the tier in BATCH mode by default (one module for the
whole linked program at each consult boundary, the baked prelude being
module 0, installed first) and in lazy mode — one module per predicate as it
crosses the threshold — when asked for a numeric threshold. Either way a
module is compiled once: a call or a backtrack into a sibling module is a
tail call inside wasm, so the grain costs nothing at run time. The desktop
test engine (`TieredEngine`) promotes one module per predicate, so every
call and every retry between two predicates crosses a module boundary.

### The stack, again, against generated code

Phase 0 proved the browser's `return_call_indirect` does not grow the stack;
the generated module still did. `run` was a loop that CALLED the partition
owning the cursor and looped on a continue code, so a partition's
`return_call_indirect` replaced only the partition frame and one `run` frame
survived per hop: a deep choice-point chain overflowed at ~10^5 hops. `run`
is now a router that enters partitions and the resolver with `return_call`,
and their `$out` case (a cursor outside the partition) is a `return_call` to
`run` with the cursor, so the module holds one frame at any depth. On the
desktop the library's exported wrapper is a plain call into the internal
function followed by `ret`, which the JIT turns into a tail call only
opportunistically; the table entry is a stub with an explicit `tail.` call
into the internal function instead. `ModuleRegistryTests` backtracks
2,000,000 times across two modules (4 million hops, one entry) as the
standing proof.

### Phase 6 — cleanups, decided by measurement (OPEN)

- Partitions (`PartitionBudgetWamInstrs = 2500`) exist only for the
  browser's JIT cliff at ~640k instructions per function. With one module
  per predicate they are almost never exercised, but a generated fact table
  can still pass the budget, so they stay as a safety valve.
- The shared resolver holds no full chain any more (a probe is the same
  handful of instructions everywhere); it stays because the router sends the
  pseudo-cursors there. Removing it is a separate cleanup.
- `WasmBuildAddressIndex` exists because a build has many members; with one
  per module the owner is known statically. It stays while the batch path
  lives.
- The batch promotion machinery is vestigial if incremental promotion is
  cheap enough; the G2 number (one-at-a-time total against the batch,
  `#wasmsplit`) decides.

### Verification of the arc

`ModuleRegistryTests`: one module per predicate answers like Tier-0 and only
hops (counter-proof: the batch module hops 0); a reinstall takes the functor
over, its baked callers with it, and the other members stay; an evicted
functor degrades to bytecode (foreign exits > 0, never a trap or a wrong
cursor); two engines in one process
resolve through their own tables (the test that catches a global table); an
install refuses a module compiled for another id; deep backtracking across
modules does not stack. `ResumeTableAgreesTests`: every (functor, address)
of an installed module round-trips through the table and the host agrees.
`WasmRelinkEvictionTests`: a redefinition evicts the functor and its baked
callers, both come back in a fresh module, the bystander stays, and the
call site reaches the new definition. `ModuleRegistryTests` also pins the
cascade itself: a takeover of `lo/1` displaces exactly its transitive
callers and leaves the member that never calls it, and the displaced reach
the new module from their bytecode call sites; evicting a member nobody
calls evicts that member alone.

Gate per phase: `dotnet test tests/Shumway.Tests.Wasm/` (Debug and Release),
`tests/Shumway.Tests.Core/`, `powershell -File
tests/test-embedding-parallel.ps1`, `dotnet build -p:ShumwayNetFx=true`, and
`dotnet build src/Shumway.Web/`, which is not in the solution and is covered
by no other command.

## What leaves the module (the 2026-11 arc)

At the start of this arc (main `c1cbb343`) the tier was ahead of Tier-0 on
almost every probe, and the time went where a promoted predicate still went
back to the host: a builtin request, a deopt, a chain closed and opened
again. One crossing costs some 3 to 5 us in the browser. The arc took the
crossings in the order the diagnostic counters ranked them; the figures,
before and after, are in
[`wasm-tier-baseline.md`](../benchmarks/wasm-tier-baseline.md).

### Wakeups

Binding an attributed variable stepped aside, and the interpreter ran the
wakeup and the rest of the clause. The module now binds it and parks the
wakeup (ADR-049, point 12, and ADR-050's amendment). A call, an execute, a
proceed, and a cut or builtin given a resume point of its own ask the host
for the interrupt; the driver runs from the chain, and its return follows a
marker back into the module. A case that ends jumping to the next one falls
into it, so a resume point that splits a case costs no trip through the
dispatcher. The
driver's questions are answered in the module: the cut barrier, the goal of
a `verify_attributes/4` hook, a proxy with nothing to settle, and the unwind
of extra-trail entries that only put a cell back. A `/3` hook, which clp(Z)
has, still asks the host.

### Meta-calls

A meta-call the module could not finish deopted, and a deopt closes the
chain. In the order of what each removed from a clp(Z) sudoku solve:
`Module:Goal` reads the meta-call cache under the goal; a `'$call'/2` with an
integer barrier runs in the module (the read of its barrier sent every one
to the host); the host publishes a resolved meta-predicate's meta-argument
mask and the module qualifies those arguments itself; and `'$call'/2` and
call/1 of a control construct enter the prelude's helper. call/1 converts
its goal as a body first (ISO 7.6.2 and 7.8.3), so the module takes a
construct only when that conversion would leave it as it is, and hands the
host one with a variable, a reference, an inner qualifier, a construct on
the left or a goal that is not callable. Deopts per solve went from 26,561
to none.

### Builtins

compare/3 over the module's standard-order comparator, which
library(assoc) asks once per tree level. arg/3, compare/3 and the six
arithmetic comparisons when a meta-call resolves to them. A findall over a
generator in the module, its solutions parked in a ring. b_setval/2 and
bb_b_put/2 written into the global-variable image and parked. Attribute
writes given room on the extra trail and an insertion budget up to the
image's rebuild line. Each form answers the shapes it can decide and
requests the builtin for the rest, so the errors stay the host's.

### The crossing

The browser's staging of a crossing took locks on the functor tables and
asked the runtime for every pinned address. The tables are now published
as one snapshot read without a lock, and an address is taken when its array
is pinned. An engine keeps its chain, pins included, between entries; a
finalizer releases them when the engine dies, since a pinned handle is a
root of its own. A chain frees every pin it takes.

### The code a module carries

The wakeup work put one or two returns to the host at every goal boundary,
and each return spilled the ten machine registers and the module id into
the mailbox where it stood: some 47 instructions, a third of all the code.
Over the arc the modules of the clp(Z) chain had grown 29% over main. A
return now tail-calls one epilogue per module (function K+9, where a CPS
module has its router) with the mailbox, the registers and the verdict,
which cuts the baked chain from 30.9 to 24.9 MB.

Two shapes that look simpler measured slower in V8's optimising tier, on
hot paths that never take an exit. A block around the dispatch loop that
every exit branches to, which is smaller still (21.9 MB), cost tak 8% and a
dynamic call 21%. A tail call from every exit, the flags check included,
cost tak 6%. The flags check, the exit at every goal boundary, spills in
place. The effect does not follow the share of exits left in place (a
variant with the wake points in place as well lost more), so a change to
how a return is emitted needs the transfer probes measured again.

### catch/3

A caught throw plants its ball from an ADR-063 image, on every tier (that
ADR's amendment), instead of a term built once per catcher tried. The catch
frames stay the host's. Moving them into the module was sized against what
it would buy, 2 to 5% of a sudoku solve, and not done: a predicate dominated
by catch/3 stays on Tier-0 by the crossing census.

### Loading a library

The first visit to a page that loads clp(Z) compiles it and its imports to
bundles. A group a member poisons sorts its refusals out before emitting
anything, the libraries of one on-demand compile bake in one engine, and a
relocatable module finds the member at an address by binary search. A
query's setup no longer pays for the whole program: the persisted dispatch
graphs are decoded once and handed to the activation, and the per-query
state lives on the activation instead of weak tables.

### What still leaves

One sudoku solve on the tier after the arc, counted in the diagnostic
desktop build: 874 entries, no deopts, 783 builtin requests, 227 foreign
exits, and 1.43 million hops inside wasm. The requests are
`'$put_to_attr_list'/3` (295, making a plain variable attributed, which
needs the host's attribute record), `'$copy_term_without_attr_vars'/2`
(227) and the 227 foreign exits (clp(Z)'s `with_local_attributes/3`,
refused for its catch/3), and four per wakeup of clp(Z)'s `/3` hooks (64
wakeups). At 3 to 5 us each that is 1 to 2% of the solve: the rest of its
time is spent inside the module.

## Risk register

| Risk | Exposure | Mitigation / kill switch |
|---|---|---|
| `calli` to an addFunction index not viable under the Mono interpreter | Kills D1 and the design | Spike measurement 1; a documented No-Go; the JS thunk rejected as a product |
| SGen pinning semantics (fixed/POH) under browser-wasm with threads | Corruption | Spike measurement 2, with GC stress |
| The heap's `Cell[]` replaced by growth/GC | Stale bases | Structural: managed only runs with the wasm bailed; base refresh on every wrapper iteration; watermark bail before allocating |
| The library does not emit the shared flag | Blocks instantiation | Post-patch of the limits byte (D5) |
| Instantiation cost per JIT promotion | Latency | Async install; Tier-0 keeps running; the threshold amortises |
| Payload (the package + Compiler.Wasm in the web bundle) | Load time | Trim-friendly writer; AOT-only deploys can exclude the emitter |
| Verdict frequency in builtin-heavy predicates | Eats the win | Tier R rejects them until the benchmark justifies more open-coding; per-shape bail counters in the wrapper |
| Wakeups/interrupts lost in long wasm loops (ADR-049) | Correctness | A flags word in the mailbox checked on every back edge → verdict 5 |

## End-to-end verification

1. **Spike**: `#wasmspike` in Chrome and Firefox prints the table; the
   numeric Go/No-Go criterion; the non-shared variant's xUnit green.
2. **Post-phase 1**: the T corpus differential vs Tier-0 in xUnit; the
   counter ≥2x with the real compiler.
3. **Post-phase 2/3**: the extended `#selftest` green with the JIT active;
   a `--with-wasm` bundle boots WebShumway and promotes from AOT; the full
   Embedding suite green with the switch off.
4. **Close**: `#bench` published in `docs/benchmarks/browser.md`; geomean
   ≥2x decides the default; ADR-050 written.
