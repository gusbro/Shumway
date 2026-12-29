# ADR-038: Library loading (`use_module(library(X))`) + scoped module qualification

## Status

Shipped ([Phase 36](../../history/phase-36-closure.md)).

Amended 2026-11-06 (accepted; built 2026-11-07): a dynamic predicate of an
export-qualified module belongs to that module (the amendment at the end).

Amended 2026-11-08 (accepted; built with it): the engine's own libraries are
export-qualified modules (the second amendment at the end).

Amended 2026-11-23: a library's bundle beside its source is the library when
it is current (the fourth amendment at the end).

Amended 2026-12-04: text without `:- module/2` calls what `user` imports, as
it already asked about it (the fifth amendment at the end).

Amended 2026-12-04: an `assertz` the consult sees is keyed as it runs, and
the consult's mark is not a definition (the sixth amendment at the end).

Amended 2026-12-28: a file is loaded or not by its path, and two modules may
import each other (the seventh amendment at the end).

## Implementation status

All four components are implemented and tested:

- **Component 1 — library search path + resolver.** `AddLibraryDirectory` /
  `AddDefaultLibraryDirectories`, `SHUMWAY_LIBRARY_PATH`, and the
  `file_search_path(library, Dir)` / `library_directory(Dir)` dynamic facts feed a
  per-engine search path; `use_module(library(X))` resolves `X.pl` / `X.shum`
  (order: engine's own baked bundle → search-path file → CompatLibraries → error).
  `absolute_file_name(library(X), Abs)` resolves the same alias.
- **Component 2 — export-qualified modules + import tables.** `:- module(Name,
  [Exports])` mangles every predicate `Name$x`, records the export surface, and
  builds a per-module import table; resolution is local → imports → bare-global at
  compile time (`ModuleRewrite`) and at runtime (`$mqual`, interpreter + IL, via
  `Activation.CurrentImportMap`). Same-name exports coexist. Import of a non-export
  is an error.
- **Component 3 — separate compilation + linking.** `shumway-compile` recognises
  `:- module/2` (export-qualified) and both `use_module(library(X))` forms — but
  **never reads a library**: the two-arg filtered import is resolved from the
  *source* (the filter is the imported set), and the one-arg import-all is recorded
  as a dependency and left for the linker. The `.shmo`/`.shum` carry
  export-qualification + the (two-arg) resolved import table (shared serializer
  across both `.shum` writers). `shumway-link` — which has the library's export
  surface — **resolves the one-arg import-all** (recompiling the importer so its
  bare calls mangle to `Source$pred`), reaches an imported module through the
  import table (also a reachability root, so a meta-called import is not
  dead-code-eliminated), and **pulls** a `use_module(library(X))` dependency from
  the `--library-dir` search path when it is not already among the passed objects /
  `.shum` libraries (C-linker order). An unresolved library is reported by name
  (`unresolved_library`), not as a per-predicate error. `LoadBundle` reconstructs
  the runtime manifests so a loaded bundle resolves imports cross-process.
- **Component 4 — repo `lib/` + REPL.** A shipped `lib/` (starter
  `library(lists_ext)`) is on the default search path; the goal-form
  `use_module/1` builtin loads from it and imports into the `user` module so an
  interactive query resolves the imports.

**Deferred (narrow):** only the **file-at-a-time** compile of a program using a
engine library (`clpfd`/`clpr`/`coroutining`). On that path the library is
recorded as a `ShmoLibraryDep{Baked}` but nothing consumes it: an
operator-carrying library (clpfd/clpr) fails at parse (its operators are not
registered), and even an operator-free one (coroutining) compiles but **fails
at link** with `missing_predicate` — the baked dep is neither counted as
providing its predicates nor replayed at load. **The consult-mode path covers
the case end to end** (verified: clpfd and coroutining programs through
`--consult` → link → `--exe` run correctly): `shumway-compile --consult` loads
the file in an ephemeral engine (directives run, operators register), emits
one `.shmo` per module the load brought in — the library's Prolog side
included — and the libraries' C# propagators are engine builtins present in
any engine. The CLI hints `--consult` when it detects the pattern. The
`M:goal` qualified-call syntax remains deferred as before.

## Context

ADR-008 gave Shumway a **flat global namespace**: `:- public foo/N` (and the exports
of `:- module(Name, [...])`) make `foo/N` a single, globally-unique bare name;
module-local predicates are mangled `module$name`; there are no qualified `M:goal`
calls. That was deliberate initially and works for a self-contained program plus the
baked libraries (prelude, clpfd, clpr, coroutining — all `:- module(Name)` 1-arg +
`:- public`, provided as C# source strings).

It does **not** support bringing in third-party Prolog libraries the way
SICStus/Scryer/SWI do:

- `use_module(library(X))` resolves only through a hard-coded C# name switch
  (`clpfd`/`clpr`/`coroutining`) plus a compiled-in `CompatLibraries` table — there is
  no `file_search_path/2`, no `library_directory/1`, no `library(X)`→file mapping, no
  place to drop `.pl` sources.
- The `use_module/2` import list is dropped.
- Because every export is one flat-global name, **two libraries exporting the same
  predicate collide** — there is no per-module isolation.

Third-party sources routinely use `:- module(Name, [Exports])` + `use_module(library(dep))`
and assume per-module import isolation. We want them to load unchanged.

## Decision

### 1. Scoped module qualification — triggered ONLY by `:- module(Name, [Exports])`

A **2-argument** module directive is the sole trigger for the new model. Everything
that exists today is untouched:

- **Legacy (unchanged, bare-global).** `:- module(Name)` (1-arg) + `:- public` and
  the prelude keep their bare-global names (`member/2`, …). The engine's own
  libraries kept theirs (`#=/2`, …) until the second amendment made them
  export-qualified modules. Those libraries ship as bundles baked at build time
  (`src/Shumway.Libraries`), never as source consulted at load.
- **Export-qualified module** = a source with `:- module(Name, [Exports])`. ALL its
  predicates are mangled `Name$x` — it contributes **nothing** to the bare-global
  namespace. `Exports` is its *importable surface*. Two export-qualified modules can
  both export `foo/1` — they are `A$foo` and `B$foo`, so they coexist without a
  uniqueness collision.
- **Per-module import table.** `:- use_module(library(A))` in module B imports ALL of
  A's exports; `:- use_module(library(A), [pepe/1])` imports only `pepe/1`. B records
  `pepe/1 → A$pepe/1`. Importing a name A does not export is an **error**. Repeated
  imports union.
- **Resolution of a call to `p/N` inside module M** — identical at compile time
  (`ModuleRewrite`) and at runtime (the `$mqual` variable-meta-call path):
  1. `M$p` — M's own local (including M's own exports),
  2. **M's import table** (`p → Source$p`) — the new step,
  3. bare-global — the prelude, `:- public`, builtins (where `member/2` etc. resolve),
  4. error / unresolved.
- An export-qualified module may call bare-global predicates (prelude `member/2`) via
  step 3 without importing them — the prelude is always visible. This is more
  permissive than SWI (which requires `use_module(library(lists))`), by design.
- **No explicit `M:goal` qualified-call syntax** — still deferred (a later ADR if a
  real need appears). The import table gives the isolation without the syntax.

### 2. Library resolution — both conventions, file-based

`library(X)` resolves to a file through a per-engine ordered **library search path**,
fed from all of:
- `file_search_path(library, Dir)` facts (SWI/Scryer) and `library_directory(Dir)`
  facts (SICStus), declared `:- dynamic` so user directives populate them;
- a C# API `PrologEngine.AddLibraryDirectory`;
- env `SHUMWAY_LIBRARY_PATH`;
- the shipped `lib/` directory (added by the REPL/CLI).

`use_module(library(X))` resolves in order: (1) baked C# switch (unchanged) →
(2) file resolver (`Dir/X.pl` or `Dir/X.shum`; with both, the fourth amendment) → (3) `CompatLibraries` (unchanged) →
(4) error.

A host may set `PrologEngine.LibrarySourceResolver`. When step (2) lands on a
`.pl`, the resolver is asked first and may return another file to load in its
place, or null for the source. WebShumway uses it to compile an imported library
into its bundle the first time a program imports it, so a library never loads
from source over others already compiled. A native override (ADR-040) is decided
before it, on the source, and never reaches it.

### 3. Linker — resolve a `use_module` dependency like a C linker resolves a symbol

`:- use_module(library(X))` in a separately-compiled program adds a link dependency
resolved in order — already-provided inputs first, source compilation last:
1. module X among the explicit `.shmo` objects passed to `shumway-link` → use it;
2. X provided by a passed `.shum` library archive → pull that member (the existing
   on-demand FIFO library-pull);
3. otherwise resolve `X.pl` via the library search path (`--library-dir` + env),
   compile it, include it.
A dependency on one of the **engine's own libraries** (clpfd, clpr, coroutining: bundles baked at build time, loaded by name) is not a file — record it so `LoadBundle`
**replays** the `use_module(library(clpfd))` directive (`UseClpfd()`). Each
export-qualified module's `ExportFunctors` + `Imports` table travel in the `.shmo` /
`.shum` so a fresh process reconstructs the resolution.

### 4. A library's archive holds its own modules; its dependencies resolve when it loads

A library compiled into a librarian archive (WebShumway builds one per library
of a collection) holds that library's modules only: its own module, and the
modules it loaded that are not libraries with an archive of their own. A
dependency that has one, such as `library(clpz)` for Scryer's `crypto`, is left
out, so a collection stores each library's code once instead of once per
library that imports it.

Loading an archive resolves what it left out. Before the archive's code, each
`use_module(library(D))` dependency of a member is loaded through
`use_module(library(D))` when the archive does not hold `D`, `D` is not one of
the engine's own libraries, and `D` is not loaded yet: the order of section 2,
the host's resolver included. The archive holds `D` when a member module is
named `D`, the convention the linker (section 3) and `use_module` of a module
a bundle already brought in both use.

Compiling a library loads its dependencies the way a program does: from their
archives when they have them. A dependency with no archive yet is compiled
first, into its own, and the library's compile goes on with it loaded from
there. A cycle (A imports B, B imports A) is broken by loading A from source
while B compiles; A stays out of B's archive and resolves from its own when B
loads.

The archive's baked wasm module (ADR-050) holds the predicates of its own
members only. A call into a dependency is a relocation by name, resolved when
the module is installed against the dependency's code, which the load order
installs first.

## Consequences

- Third-party `:- module(Name, [Exports])` libraries load via `use_module(library(X))`
  from a configurable directory, with selective import and same-name coexistence —
  no source changes.
- Two export mechanisms coexist: bare-global (`:- public` / 1-arg module — legacy,
  prelude, baked) and mangled + import-table (`:- module/2` — new). The 2-arg
  directive is the ONLY trigger; the rule must stay crisp.
- The runtime import map rides the existing `$mqual` machinery and the mangled-address
  setup — no new dispatch mechanism.
- `ValidatePublicUniqueness` is unchanged (it only sees bare-global publics), so
  export-qualified same-name exports coexist by construction.
- The linker gains a library search path at link time and a directive-replay record
  for baked-C# deps.
- A library archive is not self-contained: loading it needs its dependencies loaded
  or on the library search path. An archive that leaves one out, such as a
  `shumway-lib` archive built without it, used to load without it and fail at the
  first call; it now resolves it, or warns of an unknown library as a program's
  `use_module` does.

## Alternatives considered

- **Flat bare-global with an import filter** (exports stay bare-global; `use_module/2`
  filters which become global). Rejected: the "import" is a global filter, not
  per-importer, and it cannot resolve two libraries exporting the same name — which is
  exactly the third-party-compat case.
- **Full qualified modules with `M:goal` syntax** (the ADR-008-deferred design applied
  to everything, prelude included). Rejected for now: a much larger rework touching
  the prelude and every public; the scoped model gets per-module isolation for the
  libraries that need it while leaving the working bare-global core alone.

## Amendment (2026-11-06): a dynamic predicate belongs to its module

Accepted 2026-11-06, built 2026-11-07 (`invariants.md` and the user guide
describe the built model).

### Context

Section 1 left dynamic predicates in the bare-global namespace: `assertz(a(1))`
from any module lands in one shared `a/1`, and a module's `:- dynamic counter/1`
is the same predicate as every other module's. Issue #214 found the visible end
of it: `assertz(nd:a(1))` drops `nd`, and `current_predicate(nd:F/A)` finds
nothing. Measured against the systems whose module model this ADR follows
(SICStus and Scryer; SWI agrees on every point below, except that its modules
also see `user`'s predicates bare):

- Two export-qualified modules that each keep a private `counter/1` share its
  clauses, with no warning. The others keep two predicates.
- A plain file's dynamic `f/1` takes over a module's static `f(mine)` of that
  name: both sides then see `[mine, global]`. The others see `[mine]` in the
  module and `[global]` in `user`.
- A rule asserted inside `n` that calls `n`'s private `helper/1` raises an
  existence error, because an asserted clause compiles in `user`'s context.
  The others run it in `n`.
- `abolish(nd:a/1)` also removes `ot`'s `a/1`.

Shumway has two worlds. The legacy one, an Arity program in files with
`:- public`, compiled under `arity_compat`, has no static clauses in the Arity
sense: every fact a program asserts is global, and programs rely on it. The
modern one, `:- module(Name, [Exports])`, is where a program is written to run
on the other systems too, and there a global dynamic is wrong.

### Decision

1. **The world of a clause is fixed where it is compiled.** A clause of an
   export-qualified module compiled with the `arity_compat` flag off is modern.
   Everything else is legacy: a file without a module directive, a
   `:- module(Name)` module, and any clause compiled with `arity_compat` on,
   `:- module/2` or not. The legacy world is unchanged: its dynamics are the
   global ones, `assertz` from anywhere reaches them, and `:- public` is what
   makes one visible to the modern world.
2. **In the modern world a dynamic predicate is the module's own**, named
   `M$p` as its statics are. `:- dynamic p/N`, `:- multifile p/N` (a dynamic
   here, ADR-055) and an `assertz` of an undeclared `p` (`implicit_dynamic`)
   in `M` define `M$p`. `assert/1`, `asserta/1`, `assertz/1`, `retract/1`,
   `retractall/1`, `abolish/1`, `clause/2`, `dynamic/1`, `current_predicate/1`
   and `predicate_property/2` act on `M`'s own predicate when called from
   `M`'s clauses, and the clauses of `M$p` compile in `M`'s context: a rule
   asserted in `n` calls `n`'s `helper/1`.
3. **The predicate argument of a database builtin is a meta-argument**
   (ADR-056 point 5): it carries the module of the clause it was written in.
   A term handed to a module's predicate that asserts it is asserted in that
   module; one handed through a declared `:- meta_predicate p(:)` is asserted
   in the caller's; `G = assertz(t(1)), call(G)` in `M` asserts `M`'s `t/1`.
   `M:Term` names the module outright and `user:Term` the global one.
   `assertz(z:q(1))` with no module `z` creates it, as a qualified clause head
   does (ADR-055 point 1), and `current_module(z)` then holds.
4. **A qualified head keeps its module.** `M:Head :- Body` for a dynamic or
   multifile predicate of an export-qualified `M` is a clause of `M$Head`;
   ADR-055 point 4 no longer strips the qualifier, and the body still runs in
   the source module (ADR-055 point 2). Another source contributes to a
   module's multifile predicate by naming it, `solver:step(...) --> ...`, as
   it does today.
5. **An exported dynamic is one predicate.** `:- dynamic e/1` exported by `a`
   and imported by `c` is `a$e` in both: `c`'s `assertz(e(2))` adds to it
   (SICStus; Scryer keeps them apart).
6. **What the modern world sees of the global namespace is section 1, step 3**:
   the prelude, `:- public` predicates, dynamic or not, and builtins. A plain
   file's dynamic that is not public is reached as `user:p(X)`, a legacy
   module's as `user:p(X)` or `L:p(X)`. A bare call to one from a module is an
   existence error, as in SICStus and Scryer; today's read of it is withdrawn.
   Under `unknown=fail`, which an Arity bundle sets, that call fails instead.
7. **A call `M`'s compile cannot resolve** (no local, no import, no global yet)
   resolves when it runs, in `M`'s context, as a `$mqual` goal does today:
   `M`'s own, a dynamic asserted later included, then its imports, then step 3.
   The cost of that resolution is measured before the shape is chosen. If
   resolving on every call is expensive, the site links lazily: the first
   call that finds the predicate binds the site to it, and the site stays
   bound, as a link-time resolution would have left it.
8. **A consult qualified with a module loads into it**: `nd:reconsult(File)`,
   `nd:consult(File)` and `consult(nd:File)` define `nd`'s predicates, a
   module created of the modern world when nothing defined it; and so does
   `consult(File)` called from `nd`'s own code, since `consult/1`,
   `reconsult/1` and `ensure_loaded/1` take their file as a `:` argument
   (SICStus and SWI; Scryer loads into `user`). A file with its own
   `:- module` directive loads as that module wherever it is called from.
   They used to load into `user`.
9. **Hooks.** The expansion hooks keep the path of ADR-055 point 7. The dynamic
   facts the engine reads, `file_search_path/2`, `library_directory/1`,
   `portray/1` and the attribute hooks, are predicates of `user`: a module adds
   to them as `user:file_search_path(...)`, the spelling the three systems
   take; its bare `assertz(file_search_path(...))` defines its own.
10. **Separate compilation and the tiers.** A module's object names its
    dynamic predicates bare, as it names its locals, in its definitions and
    its dynamic seeds; its bytecode calls them `M$p`, and the load keys the
    seeds `M$p` again for an export-qualified entry compiled with
    `arity_compat` off. The linker keeps such a predicate out of the global
    dynamic namespace: it is the module's own definition. A file compiled
    alone, with no engine to ask what the global namespace holds, resolves
    its declared dynamics as its own and leaves every other unknown name
    bare, for the linker. The link knows what is global, and so does an
    engine that loads an archive as it is: either compiles such a module
    again when it calls a name that is neither its own, imported nor
    visible, and the name is then `M$p`, as point 7 has it. The same pass
    names the file behind a goal written `user:p(X)`, whose private
    predicates have the file's module in a link. A name some clause asserts
    is not reported missing. A name that is a predicate the host registers
    in the process that loads the bundle is that builtin. A module that only
    re-exports stays in the bundle when another imports from it: `M:p` finds
    `p` through its imports. An error that names a module's predicate, an
    undefined one or a static one a program tries to change, names the module
    in its second argument, `user` included, and is as ISO has it in the
    first: `error(existence_error(procedure, p/1), m:p/1)`,
    `error(permission_error(modify, static_procedure, p/1), m:assertz/1)`.
    Only a module that is not loaded goes in the first, since it is what is
    missing: `existence_error(procedure, none:p/1)`. The Tier-1 and wasm forms of a dynamic (ADR-023,
    ADR-054) are untouched: a name changes, not a mechanism.

### What this amends

- ADR-008, "Dynamic predicates respect visibility": true for the modern world
  from here. It was never built for the legacy one, where a dynamic is global
  and `:- public` only declares it.
- ADR-055 point 4 holds for the legacy world only.
- ADR-056 point 2 ("dynamic predicates stay global") and point 6 hold for the
  legacy world only. Point 3 is withdrawn: with `M`'s `priv/1` named `M$priv`,
  a global `priv/1` cannot take it over, so `assertz(priv(1))` from `user`
  defines `user`'s own, as in SICStus and Scryer, instead of raising
  `permission_error`.

### Consequences

- A modern program that reads a plain file's dynamic bare gets an existence
  error and writes `user:`, the spelling that works on the three systems. A
  census with a temporary probe (every call and database operation of an
  export-qualified module, checked against what is dynamic in the engine)
  over the engine's own libraries, the Scryer, Trealla and SWI library trees,
  four Logtalk test sets and the Embedding tests found no library that reads
  one; every hit was the module's own multifile or local predicate. Six tests
  pin the global model (a module asserts, `user` reads bare) and change to
  `m:`. The census loads the libraries without running them, and cannot
  attribute an `assertz(T)` whose `T` is a variable.
- Logtalk's `named_databases` example and the four tests of #214 work with
  no change to the example.
- `current_predicate(M:PI)`, `clause(M:H, B)` and `predicate_property(M:H, P)`
  keep their meaning, `M`'s own definitions, and gain the dynamics. Asked
  about a module nothing defined, they fail without creating it; the
  database builtins create it.
- A goal a module meta-calls at run time (`G = p(X), call(G)`) still falls
  through to the global namespace when the module has no `p/1`, `user`'s
  predicates and the global dynamics included, as ADR-056 point 5 has it
  for `user`'s closures; the module's compiled calls do not. The asymmetry
  predates this amendment for statics and stays: `user` passes no module
  with its closures, so a library's `call(G)` must reach `user`'s predicates
  bare.
- The goals a `verify_attributes` hook returns run in the attribute's
  module only when the hook is that module's own; the shared
  `verify_attributes/4` hook's goals run in `user`, as the attribute's name
  alone does not make a module.
- A `:` argument of a predicate the program declares is qualified by every
  caller, `user` included (SICStus): `keep(T) :- assertz(T)` under
  `:- meta_predicate keep(:)` receives `user:t(1)` from the top level. On a
  builtin or a prelude predicate the global module and a legacy module
  leave it bare, since bare already names the global store there.

### Measured while building

- `assertz(M:(H :- B))` from a source `S`: `B` runs in `M` on the three
  systems. `assertz((M:H :- B))`, the head alone qualified, runs `B` in `S`
  on SICStus and SWI (Scryer rejects the form). Built so: the body of a
  head-qualified clause is stored qualified with `S`, as ADR-055 stores a
  consulted one.
- Multifile, the base case on the three systems: `m` and `n` each
  declaring `p/1` `:- multifile` and `:- dynamic` with a fact of their own
  hold two predicates, and the global module holds none (`p(X)` there is an
  existence error). Built so; the declaration is recorded under the
  module's own predicate, where it used to leave an empty global `p/1`
  behind, as a `:- discontiguous` one did. Fed from four sources, measured
  on the same systems: `m`'s own `assertz(p(..))`, `assertz(m:p(..))` from
  another module and a bare `assertz(p(..))` from a module that imports
  `p/1` from `m` all add to `m`'s predicate on SICStus and SWI, and so does
  a clause `m:p(..)` under `:- multifile(m:p/1)` in a plain file; the plain
  file's own `p/1` is the global one. Scryer refuses the qualified clause
  head and fails the importer's bare assert. On the engine before this
  amendment every source fed one global `p/1`. What the declaration
  changes, measured on SICStus and SWI: with it, a second file's `m:p(..)`
  clauses join `m`'s predicate and a reload of that file replaces only what
  it gave; without it, the second file redefines `m:p/1`, with a warning,
  static or dynamic. Built so for a static predicate (ADR-055 point 6); for
  a dynamic one the second file's clauses join it, as an assert would, and
  a reload still withdraws that file's own clauses, which it did not before
  this amendment was built.
- A qualified `retract/1` gave its first solution only, on the old engine
  too: the enumeration re-reads its pattern from the register on every
  resume, qualifiers and all, and the unpeeled pattern unified with no
  clause. It peels on every resume now.
- The cost of point 7, instrumented: two diagnostic counters on the
  activation count the dispatches of a site the link left unresolved, by
  what answered them (the address map, or the module's imports and the
  global view), and `ModuleDynamicsCostTests` pins them. A literal
  `assertz(p(..))` in the module's text makes `p` a dynamic at consult (the
  `implicit_dynamic` scan), so its sites link at setup and resolve nothing
  at run time, as a declared dynamic's do. Only a predicate the module
  neither declares nor names, asserted into it from outside in the query
  that calls it, is resolved per dispatch: every interpreter dispatch of
  that query goes through the address map, and the next query's setup links
  the site directly, with no resolution left. A name a later load makes
  public is answered by the global view until the module is transformed
  again, which the next setup does. Timed with the processor capped, three
  million calls per arm, three runs, the loop calling that predicate against
  the same loop over a declared dynamic asserted in the same query: on
  Tier-0 the two arms are equal within the spread in the asserting query and
  in the next, with identical inferences and heap cells. On Tier-1 the arm
  over the asserted predicate runs slower in both queries, and the global
  module shows the same numbers for the same shape: a loop promoted in the
  query whose assert created its callee keeps one interpreter dispatch per
  call for the rest of the process, while a loop promoted over a declared
  dynamic, or in a later query, runs entirely in IL. That is the tier's
  behaviour for a predicate created mid-query, not the amendment's cost:
  the tier promotes a dynamic mutated in the running query at the next
  setup only, on the engine before this amendment as on the one after it,
  and the test pins the equality between the module's case and the global
  module's. The lazy link is not needed.

### Tests

`ModuleDynamicsTests`, the measured table on both tiers: `a` asserts `b(1)`
and `c` calls `b(X)` (existence error), `a:b(X)` from `c` and `user`, `c`
asserts `b(2)` (two predicates), `retract`, `retractall` and `abolish` in
`a` leave `c`'s alone, a term passed plain and through a
`:- meta_predicate p(:)`, `call/1` on an assert and `maplist(assertz, L)`,
a meta-call of the module's own dynamic, a call before the first assert
(and under `unknown=fail`), a rule asserted in a module calling its
private, the three spellings of an asserted rule, `assertz(z:q(1))` with
`current_module(z)` and the reflection of `z`, an exported dynamic shared
with its importer, a static `f/1` beside `user`'s dynamic `f/1`, `user:`
from a module, the engine's hook facts, the withdrawn ADR-056 point 3,
`nd:reconsult(File)` and `consult(File)` from a module, a multifile dynamic
fed from four sources, and the legacy world
unchanged: a plain file, a `:- module(Name)` module and a `:- module/2` file
under `arity_compat`. `QualifiedDatabaseTests` and `QualifiedReflectionTests`
pin the qualified spellings; the tests that pinned the global model now
write `m:` or `user:`. Red counter-proofs: the global store for a modern
module's dynamic fails the two-predicates test; compiling an asserted clause
in `user`'s context fails the private-helper test.

## Second amendment (2026-11-08): the engine's libraries are export-qualified modules

Accepted 2026-11-08, built with it.

### Context

Section 1 left the engine's own libraries (`clpfd`, `clpr`, `coroutining`,
`reif`) as `:- module(Name)` modules with `:- public` predicates: bare-global
names, one namespace with the program's. That is the legacy world, kept for a
program written as one application in many files; a library is not that. The
cost showed in issue #198: `clpr:{...}` reached the program's own `{}/1`,
because a bare-global public is what any definition of the name is. On the
reference systems a library is a module with an export list, a program's
`{}/1` and `clpr:{}/1` are two predicates, and `Name:Goal` names the
library's by construction. The first amendment gave the modern world its
dynamics; the libraries that ship with the engine are the last thing in it
written for the other world.

### Decision

1. **Each engine library is `:- module(Name, Exports)`**, the export list
   its former `:- public` predicates and, for `clpfd`, its operators
   (ADR-046 point 3). Its internals, the `$`-named helpers among them, are
   the module's own and reach no namespace. `use_module(library(Name))`
   imports the exports where the directive stands, the goal form and the
   host's `UseName()` into `user`, as for any module; `Name:Goal` is the
   library's own predicate. `ensure_loaded(library(Name))` is the same load,
   as on the reference systems, in the directive, the goal and separate
   compilation; `ensure_loaded` of a file name is unchanged.
2. **The attribute hooks are the module's own.** `verify_attributes/4` is
   already (ADR-040), and `attribute_goals/4` joins it: the projection reads
   `M:attribute_goals(M, Attr, Var, Goals)`, the module's own clause first and
   `user`'s dynamic predicate, the legacy form, when the module has none. A
   library's bare `attribute_goals(M, ...)` clause is then its own, as its
   `verify_attributes/4` is, and nothing of it reaches `user`. The engine's
   other hook facts stay `user`'s (first amendment, point 9).
3. **A baked library is loaded as the module it is.** The bundle carries the
   export list, the exported operators and the import table as any
   export-qualified bundle does (section 4 and the first amendment, point
   10); the loader imports the exports into the module that asked. The
   linker counts a baked library's exports, spelled `Name$pred`, as what an
   importer's compiled calls reach, and an import of one resolves there.
4. **A control construct with arguments appended is a predicate.**
   `call((A ; B), T)` is the goal `;(A, B, T)`, `reif`'s `;/3`; the module a
   meta-argument carries stays on it, where before the module was distributed
   over `A` and `B` as if the goal were the construct. Only `call/1` sees a
   construct.
5. **`predicate_property/2` on a bare head answers from `user`'s viewpoint**:
   a top-level import is found, with `imported_from(Name)`, as it is on the
   reference systems. The other way round, `user`'s qualified view is the
   global namespace: `current_predicate(user:PI)`, `clause(user:H, B)` and
   `listing(user:Spec)` see a bare-global module's publics (a bundle's
   program lives in a module named after its file) as the goal `user:H`
   reaches them already. The qualified `clause/2` filters the heads that
   cannot match as the bare form does, so it is as deterministic.
6. **A goal from `user` carries `user`.** A goal meta-called with a module
   context passes that module to its meta-arguments (ADR-056); `user`'s
   goals passed bare, since `user`'s predicates were global. A bare name in
   `user` now means a top-level import first, which the callee's module
   cannot see, so `user`'s goals are qualified like any module's, with the
   rule the compiler applies to `user`'s text: a `:` argument of a builtin
   stays bare there, where bare already names the global store. A control
   construct is checked before its arguments take a module, so the culprit
   of `call(',', fail, 3)` stays what the program wrote; handed to `call/N`
   as an atom with its goals appended (`call(;, P, Q)`), its goals take the
   module each, as the compound form's do. A goal that reaches
   the dispatcher with no module at all (a closure's argument, a goal built
   as data) is `user`'s, and resolves a top-level import before the
   bare-global namespace, as `user`'s text does; so does a goal the prelude
   meta-calls and does not define, such as the goals a blackboard entry
   re-runs, which `copy_term/3` handed back as the program's.
7. **The legacy world is untouched.** `:- module(Name)` and `:- public` stay
   for the programs written that way; nothing about them changes because the
   engine's libraries stopped using them.

### Consequences

- A program that defined a predicate under a library's name beside the
  library, which the bare-global world refused as a public collision or let
  shadow, now has its own and reaches the library's as `Name:Goal`.
- A program that called a library's internal `$`-helper bare has to stop:
  nothing outside the library did, in the repository or its tests.
- The `--consult` compile of a program using a library keeps working: the
  import table it records is what the linker and the loader resolve. The
  file-at-a-time compile stays the narrow deferred case of the implementation
  status above.
- The error contexts, the predicate reference and the generated
  documentation name the predicates as before: the export list is the same
  surface the `:- public` directives named.

### Tests

The library test classes run as before on the modern form, library by
library: `reif` first, whose `;/3` and `','/3` are what point 4 is for
(`ReifTests`, `MetaPredicatePropertyTests`, `MidQueryLibraryLoadTests`,
`EngineLibraryLinkTests`); `coroutining`, whose projection is point 2 and
whose `maplist(call, Goals)` over `copy_term/3`'s goals is point 6's
untagged goal (`CoroutiningTests`, `FrozenVariableGoalTests`,
`DifResidualProjectionTests`); `clpr` (`Clpr*Tests`, `ClpCoexistenceTests`);
and `clpfd`, whose reified comparisons handed to `reif` as data are point
6's qualified goal (`ReifTests.ClpfdReifiedComparisons`, the `Clpfd*` and
`Fd*` classes, the operator tests). `ControlConstructAppendedGoalsTests`
pins `call(;, P, Q)` in a module on both tiers;
`BundleClauseTermsTests.ReleaseBundle_UserQualifiedView_MatchesTheConsult`,
`ClauseLookupIndexTests.AQualifiedLookupFiltersHeadsLikeTheBareOne` and
`EnumerationDeterminismConformance.ClauseFiltersHeadsThatCannotMatch`
pin `user`'s qualified view and the qualified `clause/2`'s determinism.

## Third amendment (2026-11-16): the global namespace holds nothing of an export-qualified module

### Context

`user`'s view was built from the clause heads of every module, by their
bare names. A `:- module/2` file's predicates were therefore `user`'s as
well:

- `current_predicate(user:PI)` and the unqualified form listed another
  module's private predicates, which a call from `user` cannot reach
  (ADR-056), and its exports, which `user` imports and does not define;
- `predicate_property(user:Head, P)` answered `static, defined` for both,
  so an import never reached the branch that reports `imported_from/1`.

Inside a module, an unqualified `current_predicate/1` answered for the
module's own predicates, the builtins and that same view.

Measured on the reference systems, with a module `mm` that exports
`mm_pub/1` and keeps `mm_priv/1`, imported by `user`:

| Query | SICStus 4.8 | Scryer | SWI-Prolog 10 |
|---|---|---|---|
| `current_predicate(user:mm_priv/1)` | no | no | no |
| `current_predicate(user:mm_pub/1)` | no | yes | yes |
| `predicate_property(user:mm_priv(_), _)` | fails | | fails |
| `predicate_property(user:mm_pub(_), P)` | `imported_from(mm)` | | `imported_from(mm)` |
| `predicate_property(mm:mm_pub(_), exported)` | yes | | yes |

And asked with no module from a clause of a module `m2` that imports `mm`:

| Asked about | SICStus 4.8 | Scryer | SWI-Prolog 10 |
|---|---|---|---|
| its own private, exported or dynamic predicate | yes | exported only | yes |
| an import | no | no | yes |
| another module's private | no | no | no |
| a predicate of `user` | no | yes | yes |
| a builtin | no | no | yes |

Scryer answers for `user` whichever module asks. SICStus asks the module
the call is written in. SWI-Prolog answers for everything the module can
call.

### Decision

1. **The global namespace is what the modules that are not export-qualified
   define**, with the global dynamic store. An export-qualified module adds
   nothing to it, private or exported (section 4 already says so of the
   names a call resolves). `current_predicate(user:PI)`,
   `predicate_property/2` and every view built on `user`'s read it.
2. **`current_predicate/1` is about definitions**, as the qualified form
   already was. Asked with no module from `user`, `user` is asked. An import
   is not a definition: `predicate_property/2` reports it, with
   `imported_from(Module)`.
3. **Asked with no module from an export-qualified module, that module is
   asked**: `current_predicate(PI)` written in `m` is
   `current_predicate(m:PI)`. This is SICStus's rule and the one that agrees
   with point 2.
4. **A module loaded as SWI-Prolog code keeps SWI-Prolog's answer**: its own
   predicates, its imports, the builtins and the global namespace. Its
   libraries ask `current_predicate(Name/Arity)` to learn whether they can
   call a predicate, and the module's dialect is on its manifest (ADR-040).
   No module sees another's private.
5. **`predicate_property(M:Head, exported)`** holds for a predicate `M`
   exports.

A module that is not export-qualified is unchanged: its predicates are
global, and it sees the global namespace. It also sees what `user` imports.
Its text is `user`'s when consulted, and keeps that view when it is given a
module, by `:- module/1` or by a link that names it after its file:
`predicate_property/2` and `clause/2` with no module answer through `user`'s
imports too.

### Consequences

- A program that asked `current_predicate(Name/Arity)` from `user` to learn
  whether an imported predicate exists gets no. `predicate_property(Head,
  defined)` answers that question, imports included.
- Code that enumerated `user`'s predicates no longer gets the predicates of
  the modules it loaded. `current_module/1` and `current_predicate(M:PI)`
  enumerate those.

### Tests

`ModuleReflectionTests`: what `user` defines, the properties of an import,
an export and a private, the unqualified form inside a module, the same
module loaded as SWI-Prolog code, and a program's own `$`-named predicate,
which the unqualified form still lists. Text without `:- module/2`, loaded
each way it can be (consulted, under `:- module/1`, compiled and linked,
linked through a consult), sees what `user` imports; under `:- module/2` it
does not.

## Fourth amendment (2026-11-23): a library's source and its bundle in one directory

### Context

The resolver took `Dir/X.pl` before `Dir/X.shum`. A bundle written beside
its source, as a tool that builds both into one output directory leaves it,
was never loaded: the library compiled from its source on every load.

### Decision

In one directory with both, `library(X)` is the bundle when it is of this
format of compiled code (its stamp, ADR-009) and was written no earlier than
the source; otherwise it is the source. Across directories nothing changes:
the first directory of the search path with either file answers.

### Consequences

- Editing the source makes it newer, so it loads until the bundle is built
  again.
- A bundle of another format beside its source is passed over without a
  warning. One found alone still falls back to the source on the search
  path, with the warning.
- A collection of the web page keeps its bundle at the root and its source
  under `src/`, so its resolution is unchanged.

### Tests

`BundleLibraryImportTests`: beside its source, a newer bundle and one of the
same time are the library, an older one and one of another format are not,
the last without a warning. Red counter-proof: with the source first, the
newer bundle is not loaded.

## Fifth amendment (2026-12-04): text without a module directive calls what `user` imports

### Context

The third amendment gave text without `:- module/2` the view of `user`'s
imports when it asks: `predicate_property/2` and `clause/2` with no module
answer through them, as they do for the same text consulted into `user`. Its
calls did not get that view. A module made from such text (a `:- module/1`
name, a link that names it after its file, a bundle entry, `M:consult/1`)
compiled a call to a name it neither defines nor imports to the bare name.
The call raised the existence error for a name `user` imports, while
`predicate_property(m:lp(_), imported_from(lib))` held for it.

A goal that ran the import did reach it: the load gave the goal's code the
bare name of each name `user` imports (ADR-015, amendment of 2026-12-03). So
the goal answered with the import and the next query raised the error.

### Decision

1. **A call in such a module resolves through what `user` imports** when the
   module neither defines nor imports the name itself. It comes after the
   module's own imports and before the builtins and the global namespace, as
   the same call does in `user`. This holds for a body goal, for `M:Goal`
   written in the text or called at run time, for the rules of the dynamic
   predicates the module compiles, and for the key of a database operation
   on such a name.
2. **Code compiled without `user`'s imports** calls such a name by its bare
   name: separately compiled code (a `.shmo`, a bundle's code), and code
   compiled before `user` imported the name. A bare call with nothing linked
   behind it resolves through `user`'s imports when it runs, as a call of a
   module that owns its dynamics resolves through its imports (first
   amendment, point 7). A bare call that found a callee when it was linked
   keeps it.
3. **A change to `user`'s imports reaches the code that looked them up.** The
   setup compiles a module again when a name it looked up in `user`'s
   imports is imported from elsewhere now, or imported where it was not. In
   a goal that imports into `user`, a call with nothing linked behind it
   reaches the import by its bare name, and the module's code that called
   another predicate by such a name (one `user` imported before, a library
   predicate, another module's public one) is linked again (ADR-015,
   amendment of 2026-12-03).
4. **What `user` defines is not imported.** A module's compiled code reaches
   `user`'s own predicates only by a meta-call (ADR-056, point 4), in the
   next query and in the goal that loads them.
5. Text under `:- module/2` is unchanged: it calls what it imports and the
   global namespace.

### Consequences

- `predicate_property/2` and a call agree in such a module.
- `use_module/1` run by a goal anywhere changes what such modules call, in
  that goal and in the next query.
- With nothing imported into `user` the compile does what it did. Otherwise
  each name a module's compile leaves unresolved after its own imports is
  looked up in `user`'s table once per compile, and a module compiled before
  is checked against the names it looked up when the program changes. At run
  time only a call with nothing linked behind it looks.
- Pending: Tier-1 code of such a module calls a name it does not define by
  the bare name, through the address map, which leads a predicate of `user`'s
  to it. Tier-0 raises the existence error for the same call. Point 4 holds
  on Tier-0 and for the persisted IL of a bundle.

### Tests

`BundleCodeAfterALoadTests`: a bundle entry without `:- module/2`, loaded from
its text, its bytecode and its bytecode with IL, calls what `user` imports
after a `use_module/1` in a file the top level consults and in a goal of the
entry itself, over a global predicate of the same name too, and answers the
same in that goal and in the next query; a predicate `user` defines stays out
of its calls, and `user`'s own code calls it. `ModuleReflectionTests`: such
text calls what `user` imports however it is loaded (consulted, under
`:- module/1`, compiled and linked, linked through a consult), is called into
with `M:Goal` written and built at run time, takes the import over a global
once `user` imports it, and keys a database operation through it; text under
`:- module/2` neither sees nor calls it. `LoadInAGoalTests`
(`a_predicate_of_user_is_not_another_modules`,
`a_predicate_of_user_is_not_a_module_the_goal_loads`, on Tier-0). Each
mechanism has a red counter-proof among these: the compile's lookup, the
fallback at run time, the import map of `M:Goal`, the static `M:Goal`, the
revalidation of a cached compile, the relink in a goal, and the database
key.

## Sixth amendment (2026-12-04): what a literal `assertz` names is keyed as it runs

### Context

With `implicit_dynamic` on, the consult marks the head of each literal
`assertz/1`, `asserta/1` or `assert/1` in a clause body as a dynamic, so the
link gives its calls a trampoline before anything is asserted. The mark keys
the head as the clause's module would without imports: the bare name in the
legacy world, `M$p` in a module that owns its dynamics. The assert keys it
through the module's imports when it runs (first amendment, fifth amendment
point 1). In the legacy world a global dynamic takes a name over an import,
and the mark counts as one, so it took the name from the import too:

- `user` imports the dynamic `dp/1` of `dep`, and a file of `user` or a
  `:- module/1` module asserts `dp(X)`. The assert adds to `dep`'s `dp/1`,
  and `user`'s call of `dp/1` raised the existence error, before any
  assert and after it.
- The same with a static import: the assert raises the permission error
  on `dep`'s predicate, as it should, and the call of the import raised
  the existence error.
- The file read before the `use_module/1`: the same, since the mark was
  there when the import came. A call qualified with the module, `M:dp(X)`,
  also reached the mark.
- A `:- module/2` module that imports `dp/1` and asserts it: the mark took
  the module's own name, `M$dp`, and a call `M:dp(X)` reaches the module's
  own dynamics before its imports, so it raised the existence error.

### Decision

1. **The mark keys an unqualified head as the assert will**: through the
   imports the clause's module sees (its own, then `user`'s for text
   without `:- module/2`), and failing those the module's own name or the
   global one. A head the imports lead to a static predicate, or to a
   dynamic one, gets no mark.
2. **A mark is not a definition.** Until something declares the predicate
   or asserts a clause into it, a mark does not take a name over an import
   in the legacy world, in the text's calls and in calls qualified with its
   module. A global dynamic that was declared or asserted into still does.

### Consequences

- A call and an assert of the same name in the same text reach the same
  predicate.
- The order of the loads no longer matters for a mark: an import that comes
  after the file that asserts the name wins over the mark.
- Nothing changes for a name no import provides.

### Tests

`ImplicitDynamicImportTests`: a file of `user`, a `:- module/1` module and
a `:- module/2` one that assert an imported dynamic, read after the import
and before it, with the call before the assert and after it, on Tier-0 and
on Tier-1. The calls are the text's own, the top level's, and calls
qualified with the text's module, written and built at run time. A static
import keeps its calls and refuses the assert; a name nothing imports is
still marked. Each point has a red counter-proof: without point 1 the
`:- module/2` cases fail, without point 2 the cases read before the import.

## Seventh amendment (2026-12-28): what is loaded is a file, and modules may import each other

### Context

`use_module(File)` asked whether a module of the file's name existed, before
it looked for the file. A module exists as soon as something names it, a
clause `M:Head` of another file (ADR-055) or an `assertz(M:Clause)`, and a
file may declare a module of another name. In each case the file was skipped
without a message.

Of two modules that import each other, the one loaded second imported nothing:
the other had declared its exports and had no clause yet, and an export
without a clause was taken for one that is not the module's.

### Decision

1. `use_module(File)` finds the file first. One that is loaded, by whatever
   route, is imported and not loaded again, unless it changed on disk. The
   module of the name is taken without looking for a file only when it came in
   a bundle or was consulted from a string. A module that exists because
   something named it is not loaded.
2. A file whose module is loaded from another file of the same name, in
   another directory, is not loaded, and a warning says which one is in use:
   it would replace the module its importers have.
3. A module that is loading offers what its `module/2` line lists. Each
   import taken from it is recorded, and settled when the last clause of the
   file is in: the predicate is the module's, or comes from the module it
   imports it from, or is one every module sees and is not imported.
4. A link follows a re-export as a consult does: the predicate is imported
   from the module that defines it. The members of an archive that nothing
   linked are resolved when the archive is loaded.

### Tests

`ModuleFilesTests`: a module named before its file is loaded, a file whose
module has another name, a file consulted and then imported, two files of one
name; cycles of two and three modules in both orders, on both tiers, loaded by
a goal and loaded again; re-exports linked from objects, from an archive and
against a library.
