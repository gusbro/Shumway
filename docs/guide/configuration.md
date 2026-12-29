# Configuration

Shumway exposes two separate kinds of `SHUMWAY_*` switch, through two different
mechanisms: don't confuse them:

- **Runtime environment variables**: read by the engine, the REPL, or the
  debugger while running. Set them in the environment before launching; no
  rebuild needed. Most of the list below is this kind.
- **Build-time constants**: MSBuild properties that define a compile constant
  gating `[Conditional]` diagnostic code. A normal build strips those call
  sites entirely, so the corresponding switch does nothing unless you built
  with the property set. These live in `Directory.Build.props` and are listed
  in [Build-time constants](#build-time-constants) at the end.

Everything a Prolog *program* can set at runtime is a `prolog_flag`
(`set_prolog_flag/2`), not an environment variable: see the
[predicate reference](predicates.md). This page is about the host-level knobs.

## Runtime environment variables

### Operator knobs

Useful on a stock build, for someone running or embedding Shumway.

| Variable | Effect |
|---|---|
| `SHUMWAY_IL_PROMOTE` | Tier-1 IL promotion threshold: a predicate is compiled to IL after this many calls. Default `32`. `0` or negative disables IL promotion (Tier-0 only). |
| `SHUMWAY_IL_BUNDLE_PROMOTE` | When a predicate of a bundle linked with `--with-compiled-il` switches to its compiled code: `threshold[,freeBytes[,callsPerByte[,clausesPerCall]]]`, default `32,64000,4,4`. A predicate is considered after `threshold` calls. The first `freeBytes` bytes of IL are taken at once; past them a predicate needs `callsPerByte` calls per byte of its IL. A call of a predicate with no index to pick its clause, which tries more than `clausesPerCall` clauses, counts as that many times more calls; `0` counts every call as one. `32,0,0` takes every predicate after 32 calls; a threshold of `0` binds all the code at load, to compile at its first call. |
| `SHUMWAY_IL_WORKERS` | The most threads that compile promotions, for the whole process. Each one emits a predicate's IL and has .NET compile it to native code. Default: half the logical processors the process may use, between 1 and 4. A second thread starts only when compiles wait and every started one is busy. |
| `SHUMWAY_LIBRARY_PATH` | Extra directories (OS path-separated) searched to resolve `:- use_module(library(X))`, in addition to the configured `file_search_path(library, _)` and the shipped `lib/`. An entry may name the dialect of the library it holds, as `-L` does: `scryer:C:/Scryer/lib` loads that tree with its compatibility layer (its operators, among others). |
| `SHUMWAY_TIMING` | `=1` makes the REPL print a per-phase wall-clock breakdown (parse / consult / link / run) to stderr. |
| `SHUMWAY_LOAD_PROF` | `=1` enables load-profiling counters (time spent per consult phase), printed on exit. |
| `SHUMWAY_HISTORY` | Path to the REPL history file. Defaults to `~/.shumway_history`; redirect or disable by pointing it elsewhere. |

### Heap-GC tuning

The heap garbage collector is self-tuning: after each collection it places
the next one from how much the last ones recovered, within the heap's
ceiling (`ActivationConfig.MaxHeapSize`, or half the memory available to the
process). From a 16 MB heap on, it collects before the heap's array grows.
These override it, mainly for reproducing or bisecting a
GC-interaction bug, and only a diagnostic build (`-p:ShumwayDiag=true`)
reads them.

| Variable | Effect |
|---|---|
| `SHUMWAY_GC_THRESHOLD` | Heap size (in cells) that triggers the first collection; `0` disables automatic collection. |
| `SHUMWAY_GC_STRESS` | `=1` collects at every safe point: slow, for flushing out GC-safety bugs. |
| `SHUMWAY_ATOM_GC` | `=0` keeps every atom for the life of the process. By default the atoms made while a program runs are collected when nothing uses them (ADR-003). |
| `SHUMWAY_ATOM_GC_THRESHOLD` | Bytes of new atoms, their names included, that make a collection of atoms due. Default 32 MB. |
| `SHUMWAY_ATOM_GC_POISON` | `=1` keeps the ids of dead atoms out of use, so that a use of one fails with its name: for finding a holder the collection does not see. |
| `SHUMWAY_GC_AT`, `SHUMWAY_GC_UPTO` | Fuzz/bisect bounds: collect only within a range of GC opportunities, to bracket the one that corrupts state. |

### Debugger

| Variable | Effect |
|---|---|
| `SHUMWAY_DAP_PORT` | Default DAP port for a `--debug` executable (loopback `127.0.0.1:N`). Overridden by an explicit `--dap-port`. |
| `SHUMWAY_DEBUG_LCO` | `on` / `off`: force last-call optimization under the debugger (off makes tail frames visible on the stack at the cost of constant-stack tail recursion). |
| `SHUMWAY_DEBUG_ACTIVATION` | `attach`: LAZY full debug: under `--debug` the runtime machinery (ports, trail-everything, LCO off) stays off, at near-release Tier-0 speed, until a debugger actually attaches; a detach turns it back off. Unset: the machinery is on from startup, so the whole run's history is available to a debugger whenever it attaches. |
| `SHUMWAY_EXE`, `SHUMWAY_ARGS` | Used by the Visual Studio debugger extension to locate the `shumway` executable and its launch arguments when not set in the options page or on `PATH`. |

### Advanced performance toggles

These gate optimizations that are **on and tuned by default**. Flip one only to
A/B-measure its effect or to work around a suspected codegen bug: the default
is what ships. Any build honors them.

| Variable | Default | Effect when changed |
|---|---|---|
| `SHUMWAY_REGION` | on | `=0` disables region compilation (each local predicate emitted inline in the caller's IL method). |
| `SHUMWAY_REGION_BUDGET`, `SHUMWAY_REGION_ROOT_MINSAVE` | tuned | Size/benefit thresholds bounding which predicates become regions. |
| `SHUMWAY_REGION_LVREFS`, `SHUMWAY_REGION_LOCALS` | 7200, 1000 | The local references and the JIT locals a region is planned to stay under; `=0` plans by size alone. |
| `SHUMWAY_REGION_REINLINE` | 150 | A callee that has compiled code already is copied into a new region only when its block costs under this many local references, or when every caller of it is in the region; otherwise the region calls the code there is. `=0` copies only the owned; a very large value copies every callee. |
| `SHUMWAY_FACT_TABLES` | on | `=0` answers no call of a dynamic predicate from a table of its facts: every call runs the predicate's clauses. |
| `SHUMWAY_IMAGE_HOLES`, `SHUMWAY_IMAGE_HEADS`, `SHUMWAY_IMAGE_PARTS` | on | `=0` keeps images to ground terms, keeps head arguments to their matching streams, or keeps the deferred parts of a head argument to theirs; the measurement's switches. |
| `SHUMWAY_IMAGE_HEAD_THRESHOLD` | the image threshold | The cells a head argument needs to get an image before its matching stream; 0 keeps every head to its stream. |
| `SHUMWAY_IMAGE_PART_THRESHOLD` | 16 | The cells a deferred part of a head argument needs to carry an image of its own. |
| `SHUMWAY_IMAGE_MATCH_LOCALS` | 32 | The locals a head part's matching stream must cost for a region past the JIT's cap to match the part by the engine instead of by the stream. |
| `SHUMWAY_IMAGE_MATCH_ALL` | off | `=1` matches every such part by the engine, whatever the region; a measurement's switch. |
| `SHUMWAY_IL_READ_STREAM` | on | `=0` keeps the engine's helpers for the head streams under an image on the IL tier, instead of the read-only form; a measurement's switch. |
| `SHUMWAY_IL_JIT_LIMITS` | on | `=0` compiles a predicate as one method even when that method is past the sizes at which the JIT stops optimizing. On, an indexed predicate past them is compiled in several methods, and another one with rules stays on the interpreter, which runs it faster than unoptimized code (`docs/design/region-jit-limits.md`). |
| `SHUMWAY_IL_PARTS` | on | `=0` never compiles a predicate in several methods: one past what a method holds stays on the interpreter, or keeps its one method if it is a table of facts inside the cursor budget. |
| `DOTNET_JitMaxLocalsToTrack` | the runtime's `0x400` | The runtime's own cap on the locals the JIT tracks in one method, past which it inlines nothing more into it. A hexadecimal number, read by the runtime once from the environment the process starts with: set it in the shell or launcher, not from the program or `runtimeconfig.json`. The engine reads the same value and plans its regions to it. Raising it to `0xC00` measured no gain on the corpus; if you try it, `0xC00` to `0x1600` is the sensible range. |
| `DOTNET_TieredPGO` | off in Shumway's executables | `=1` turns .NET's dynamic PGO back on in `shumway`, the other command-line tools and the executables `shumway-link --exe` and `shumway --save-toplevel` build. It runs newly compiled code instrumented before optimizing it: a run as short as a tool's spends much of itself in that code, and a long one gained nothing measurable from it. A program that embeds Shumway keeps the runtime's own default. |
| `SHUMWAY_CPFREE_IDXBUCKET` | on | `=0` disables the lazy choice-point in indexed-bucket dispatch (ADR-031). |
| `SHUMWAY_CPFREE_GUARD` | on | `=0` disables CP-free guard-commit (ADR-031). |
| `SHUMWAY_CPFREE_HEADFACT` | on | `=0` disables the CP-free head of a clause that is its head alone, member/2's helper among them (ADR-031). |
| `SHUMWAY_IL_GUARD_QUICKREJECT` | on | `=0` disables the look at a guard's two cells before it opens, which sends a head that cannot match to the next clause (ADR-031). |
| `SHUMWAY_CPFREE_CONT` | off | `=1` enables the opt-in guard-continuation-stack prototype (ADR-033). |
| `SHUMWAY_INLINE_FACTS` | on | `=0` disables the local-predicate fact inliner. |
| `SHUMWAY_INLINE_RULES`, `SHUMWAY_INLINE_RULES2` | off | `=1` enables the opt-in local-predicate rule inliners. |
| `SHUMWAY_IL_STATS`, `SHUMWAY_IL_SHAPE` | off | Emit Tier-1 promotion statistics / per-predicate IL shape summaries to stderr. |
| `SHUMWAY_CPFREE_STATS`, `SHUMWAY_CPFREE_DETAIL`, `SHUMWAY_CPFREE_IDXCENSUS` | off | Emit CP-free-commit census/statistics. |

### Developer diagnostics

Internal instrumentation for working on the engine, **not a stable interface**;
individual names come and go with the code they instrument. Most only do
anything in a build made with `-p:ShumwayDiag=true` (their read sites sit inside
`[Conditional("SHUMWAY_DIAG")]` methods); the rest print developer traces. Set
one to `1`, or to a functor name where noted, to enable it. Grep the source for
the exact contract before relying on any of them.

| Group | Variables | Purpose |
|---|---|---|
| Subsystem trace/diagnostics | `SHUMWAY_ATTR_VERIFY`, `SHUMWAY_CATCH_DIAG`, `SHUMWAY_CUTFIX_DIAG`, `SHUMWAY_DYNSEL_DIAG`, `SHUMWAY_JUMP_DIAG`, `SHUMWAY_PRUNE_DIAG`, `SHUMWAY_TE_DIAG`, `SHUMWAY_UNFOLD_DIAG`, `SHUMWAY_UNDEF_DIAG`, `SHUMWAY_STACK_DIAG`, `SHUMWAY_IL_DIAG` | Per-subsystem dumps. `SHUMWAY_UNDEF_DIAG`/`SHUMWAY_STACK_DIAG` take a functor name to narrow the trace. |
| IL / execution trace | `SHUMWAY_IL_DUMP`, `SHUMWAY_IL_DEBUG`, `SHUMWAY_NATIVE_TRACE`, `SHUMWAY_PC_RING`, `SHUMWAY_TRAP_PC`, `SHUMWAY_Y_SURVEY` | Dump emitted IL, ring-buffer the recent program counters, trap on a PC, survey Y-slot usage. |
| Persisted-IL dumps | `SHUMWAY_PERSIST_DUMP_FIDS`, `SHUMWAY_PERSIST_DUMP_ORDINALS`, `SHUMWAY_PERSIST_RANGE`, `SHUMWAY_PERSIST_SKIP_DUMP` | Inspect the persisted-IL patch tables of a bundle. |
| Debug-core diagnostics | `SHUMWAY_DEBUG_DIAG`, `SHUMWAY_DEBUG_TRACE`, `SHUMWAY_DEBUG_EVAL_QUIET` | Trace the debug service / DAP plumbing. |

The REPL / executable-bootstrap goal variables `SHUMWAY_GOAL`, `SHUMWAY_EXE`,
`SHUMWAY_ARGS` are consumed by generated executables and the launcher glue;
`SHUMWAY_GOAL` separates a warm-up run from the real goal for benchmarking.

## Build-time constants

Set as an MSBuild property (`dotnet build -p:ShumwayX=true`) or the equivalent
environment variable before the build. Each defines a compile constant that
turns on a family of `[Conditional]` diagnostic hooks; a normal build strips
every call site, so production pays nothing and exposes no diagnostic surface.
Declared in `Directory.Build.props`.

| Property | Constant | Enables |
|---|---|---|
| `ShumwayDiag` | `SHUMWAY_DIAG` | The whole developer-diagnostics family above (the `SHUMWAY_*_DIAG` / dump / survey env-vars become live), and the WebAssembly tier's counters: chains, hops, host switches, deopts and the rankings of deopt sites and builtin exits that `jit_compile(status)` reports. Without it the tier runs and counts nothing, and the status says so rather than printing zeros. |
| `ShumwayProfile` | `SHUMWAY_PROFILE` | The `Profiler` hooks: opcode histogram, per-predicate/builtin counts and inclusive time, backtrack/unify/choice-point counters. |
| `ShumwayRetractTrace` | `SHUMWAY_RETRACT_TRACE` | Trace of dynamic-store retract/assert bookkeeping. |
| `ShumwayCpTrace` | `SHUMWAY_CP_TRACE` | Choice-point stack dumps (`ChoicePointTrace`). |

## Test-suite variables

The test projects read a few environment variables of their own, unrelated to
the engine runtime: `SHUMWAY_REGEN_DOCS` (rewrite `predicates.md` from source
instead of asserting it is current), and `SHUMWAY_SCRYER_LIB` / `SHUMWAY_SWI_LIB`
/ `SHUMWAY_NATIVE_CC` (point the dialect-interop and native-interop tests at a
Scryer library tree, an SWI library tree, and a C compiler respectively).
