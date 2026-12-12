# ADR-040: Multi-dialect library shims + per-module attribute hook (uniting Prolog worlds)

## Status

Shipped ([Phase 36](../../history/phase-36-closure.md); D5.3 content sniff deferred).

Components 1–4 + D5.2, including the
CLI / REPL `-L dir:dialect` surface. D5.3 content sniff and a fuller SWI shim
are deferred (see below).

**Supersedes/extends:** [ADR-038](038-library-loading.md) (library loading +
export-qualified modules) and the flat, Scryer-only `CompatLibraries` shim.

## Implementation status

- **Component 3 — per-module attribute hook (done).** `Activation.Verify4FunctorId`
  mirrors the existing `Verify3FunctorId`: a module's `Module$verify_attributes/4`
  (module-local) is resolved and dispatched per attribute module, with the
  bare-global `verify_attributes/4` as a fallback. `HasAnyAttributeHook` (replacing
  the /3-only scan) gates the wakeup flush over both arities, mangled or bare.
  `ModuleHasHook` is per-module. Result: two libraries with module-local `/4` hooks
  coexist (no `:- public` collision), and a variable carrying attributes from two
  modules runs both hooks. The baked clpfd/clpr/coroutining keep their bare-global
  multifile `/4` and are unchanged (they already coexisted via multifile — so the
  old repository-root CLAUDE.md "CLP(R)/CLP(FD) cannot share an engine" note was already stale and
  is corrected). Tested: `PerModuleAttributeHookTests`.
- **Component 1 — DialectRegistry (done).** `DialectRegistry` replaces the flat
  `CompatLibraries` switch: dialect packs (`scryer` = the former data, `double_quotes
  = chars`; `swi` = a starter no-op set, `double_quotes = codes`), extensible by
  adding a pack. Resolution prefers the active dialect, then falls back to every
  pack — coexistence is the default.
- **Component 2 — dialect selection, explicit layer (done).** `engine.SetLibraryDialect`
  + the writable `library_dialect` prolog flag (distinct from the read-only ISO
  `dialect`, which still reports `shumway`). The active dialect only disambiguates a
  name two packs define; a name unique to one dialect always resolves.
- **Component 4 — per-load `double_quotes` scoping (done).** `UseCompatLibrary`
  parses each pack's shim source with that pack's `double_quotes`, restoring after,
  so a Scryer (chars) and an SWI (codes) library parse correctly in one engine.
- **D5.2 — per-search-path dialect threading (done).** `AddLibraryDirectory(path,
  dialect)` tags a search dir; a `use_module(library(X))` resolved from it loads X
  (and its pack-resolved dependency subtree) with that dialect active — name
  resolution preferred and `double_quotes` in force — via `WithDialect`. Two dirs
  tagged `scryer` / `swi` load each system's libraries correctly in one engine.
- **Deferred:** D5.3 content sniff and a real (non-stub) SWI shim beyond the
  prelude-covered no-ops. (The CLI/REPL `-L dir:dialect` surface shipped:
  `AddLibraryDirectorySpec` parses a `dialect:path` prefix, e.g.
  `-L scryer:C:/Scryer/lib`.)

**Verified end-to-end (manual smoke, machine-path dependent so not committed):**
real Scryer `library(clpz)` and real SWI `library(pairs)` / `library(assoc)`
loaded together in one REPL — `X in 1..3, indomain(X)` (clpz attribute
constraints) and `list_to_assoc/get_assoc` (SWI AVL trees) both work
simultaneously. Committed tests use self-authored representative libraries
(no third-party sources in the repo).

Tests: `PerModuleAttributeHookTests`, `DialectRegistryTests`.

## Motivation

A distinguishing strength we want for Shumway is that it can **unite worlds** —
load libraries written for *different* Prolog systems (Scryer, SWI, SICStus, …)
**side by side in one engine**, unmodified. A user should be able to import
Scryer's `library(clpz)` and SWI's `library(http)` in the same program and have
both just work.

Today that is not possible, for two reasons:

1. **The shim is single-dialect and flat.** `CompatLibraries.cs` is a C# `switch`
   mapping *Scryer* library names (`iso_ext`, `charsio`, `si`, `pio`,
   `$project_atts`, …) to Shumway equivalents, and it implicitly assumes Scryer
   semantics (`double_quotes = chars`, the SICStus `put_atts`/`get_atts`
   attribute API bridged onto our native `put_attr`/`get_attr`). There is no
   notion of "which system is *this* library from", so a second dialect's names
   and semantics have nowhere to live.
2. **The bare-global public model collides across dialects.** Two libraries that
   each declare the same `:- public` predicate trip `ValidatePublicUniqueness` —
   e.g. Scryer `clpz` and our baked `clpfd` both want `verify_attributes/4`.

We already have most of the machinery this needs; ADR-040 composes it into a
coherent multi-dialect design and removes the two blockers.

## What already exists (grounding)

- **Per-module attribute hook, partially.** The baked constraint libraries do
  **not** dispatch a bare `verify_attributes/4`; they use a `:- multifile` hook
  whose FIRST argument is the attribute module:
  `verify_attributes(clpfd, fd(Dom,Props), Value, Goals)`,
  `verify_attributes(clpr, …)`, `verify_attributes(coroutining, frozen(G), …)`.
  So CLP(FD)/CLP(R)/coroutining **already coexist** on one engine (as long as no
  single variable carries two libraries' attributes). The per-module idea is
  real; it is just not yet the *formalised, only* mechanism, and the Scryer-shim
  path does not route through it cleanly.
- **Export-qualified modules + per-module import tables** (ADR-038): `:- module(Name,
  [Exports])` mangles every predicate `Name$x`, and each importer resolves a call
  local → imports → bare-global, at compile time (`ModuleRewrite`) and runtime
  (`$mqual` / `Activation.CurrentImportMap`). Same-name exports of two modules
  already coexist as `A$foo` / `B$foo`.
- **`double_quotes` is a per-parse flag** (`Flags.DoubleQuotes`, set before a
  consult and honoured by the next parse) — so it can be scoped to a single
  library's load rather than being a hard engine-global.
- A `dialect` prolog flag exists but is **cosmetic** (reports `shumway`); it
  selects nothing.

## Key insight: dialect is a per-subtree resolution context, not an engine mode

The design mistake to avoid is treating "dialect" as a **sticky, engine-wide
mode** ("once you're in Scryer, loading anything from SWI is an error"). That is
wrong: Scryer `clpz` (attributed-variable constraints) and SWI `http` (I/O) share
*nothing* — there is no reason they cannot coexist. A blanket "two dialects =
conflict" rule rejects a compatibility that genuinely exists.

Instead, **the dialect travels with each top-level `use_module`'s dependency
subtree**, and is a *resolution context*, not global state:

- `use_module(library(clpz))` resolved from a Scryer source tree →
  `clpz` **and all its dependencies** (`iso_ext`, `charsio`, `si`,
  `$project_atts`, …) resolve **Scryer-flavoured**: parsed with
  `double_quotes = chars`, their `library(X)` deps resolved against the Scryer
  name map, seeing the SICStus `put_atts` API.
- `use_module(library(http))` resolved from an SWI tree → `http` and its
  deps resolve **SWI-flavoured**: `double_quotes = codes`/`string`, the SWI name
  map, `put_attr`.

The two subtrees **coexist without touching each other**. "Dialect" answers only
"with which name map and which parse flags do I load *this* tree", never "what
global mode is the engine in".

## Decision

### D1 — Shims are dialect-scoped, namespaced modules (coexistence by default)

Replace the flat `CompatLibraries` switch with a **`DialectRegistry`**. Each
dialect (`scryer`, `swi`, …) is a *pack*: a set of shim libraries plus the
semantic defaults it assumes. Shim libraries are ordinary **export-qualified
modules** (ADR-038), namespaced by dialect, so `scryer$format` and `swi$format`
are distinct predicates and each importer resolves `format` against its own
dialect's import table. Even a "global-looking" predicate like `format/2` exists
in both variants at once, without a fight. **Coexistence is the default**, not the
exception — this is the "unite worlds" property, made structural.

The resolver order for a `use_module(library(X))` becomes: the **active subtree's
dialect pack** → dialect-neutral libraries (ISO / prelude-covered) → the
search-path file → error. (The current baked C# clpfd/clpr/coroutining become the
`swi`/native dialect's pack; the Scryer names become the `scryer` pack.)

### D2 — Per-module attribute hook is THE mechanism

Formalise `verify_attributes(Module, AttrValue, Value, Goals)` (first argument =
the attribute module) as the *only* attribute-unification hook, and **dispatch it
per attribute module**: when a variable carrying an attribute in module `M` is
unified, the engine runs only `M`'s hook. A dialect's constraint library declares
its hook for its **own** module (`clpz` for the Scryer pack, `clpfd` for the SWI
pack); two dialects' constraint libraries therefore **coexist** — the
long-standing "CLP(R) and CLP(FD) cannot share an engine" restriction is
**removed** (it was an artefact of a bare-global `:- public verify_attributes/4`,
not a real incompatibility). A single variable carrying attributes from two
modules runs both modules' hooks in turn, as SWI/SICStus do.

Another dialect's hook reaches the engine through its shim, as a mapping onto
this one; the engine knows no other name. The SWI shim maps `attr_unify_hook/2`
(2026-11-08): before the first clause of a module's `attr_unify_hook/2` in a
source, its term expansion gives the module
`verify_attributes(M, V, O, [M:attr_unify_hook(V, O)])`, whose goal runs after
the binding, when SWI calls its hook. It is the module's own hook, never the
bare-global fallback, which would answer for every hookless module and sit in
front of a program's own global clauses.

### D3 — `double_quotes` (and other parse-time flags) scoped per library load

Each dialect pack sets its parse flags (notably `double_quotes`) before consulting
one of its libraries and restores them after, so a Scryer library (chars) and an
SWI library (codes) both parse correctly in the same engine. Parse-time flags are
never left as a hard engine-global for the multi-dialect case.

### D4 — Conflicts are narrow and specific (no dialect-level guard)

There is **no "two dialects" conflict guard**. The only real conflict is two
libraries fighting over a **genuinely shared, non-namespaceable engine resource**
— a single bare-global predicate name both want to own. That is exactly what
`ValidatePublicUniqueness` already catches, and D2 removes it for the attribute
hook (the common case). Everything else — `clpz` + `http`, `clpz` + `clpfd`
(now, via per-module hooks) — coexists.

### D5 — Dialect selection: layered, most-explicit wins

1. **Explicit** (the robust base, ship first): `:- set_prolog_flag(dialect,
   scryer).` in a source, CLI `--dialect scryer`, or `engine.UseDialect(...)`.
2. **Per-search-path association**: a library directory is tagged with a dialect
   (engine config, or a marker file in the dir). Pointing `-L` /
   `SHUMWAY_LIBRARY_PATH` at a Scryer checkout *is* the statement "these are
   Scryer libraries"; a `library(X)` resolved from there loads in that dialect,
   and its dependency subtree inherits it.
3. **Content sniff** (a convenience *on top of* the above, never the only path,
   and **never silent**): on first resolution to a file, scan for signature
   markers (`:- attribute` / `put_atts` → Scryer/SICStus; `put_attr` +
   `library(yall)` / `library(apply_macros)` → SWI) and auto-select, **announcing
   it** (`% detected scryer dialect from library(clpz)`).

Ship layers 1–2 first; layer 3 is deferred (nice but fragile — it belongs above a
working explicit mechanism, not as the sole one).

## Consequences

- **Breaking changes are acceptable** — the repo is private pre-release. But every
  such change **must be reflected in the docs the same commit**: this ADR, the
  ADR-038 cross-reference, the repository-root CLAUDE.md quick-reference and any stale note (e.g.
  the Phase-7 "CLP(R) and CLP(FD) cannot share an engine" line, which D2
  invalidates), the user guide's library section, and the generated predicate
  docs. The invariant is: **the documentation always describes the system as it
  now is**, never as it was.
- The flat `CompatLibraries.cs` is replaced by the `DialectRegistry`; its current
  Scryer entries become the `scryer` pack, the baked clpfd/clpr/coroutining become
  the native/`swi` pack.
- The attribute-hook change (D2) is an **engine-mechanism** change (per-module hook
  dispatch); it needs the attribute-variable unification path and the wakeup queue
  to key on the attribute's module. Existing single-dialect programs keep working
  (one module's hook is the degenerate case).
- New tests must use **original library shapes** (no third-party code copied into
  the repo; scratch copies for debugging only) — a Scryer library and an SWI
  library loaded together, each resolving its own names and hooks, with a variable
  carrying attributes from one dialect while the other dialect's library is also
  loaded.

## Implementation components (proposed)

1. **`DialectRegistry` + dialect packs.** Replace `CompatLibraries` with a registry
   keyed by dialect; move the Scryer names into a `scryer` pack and the baked
   constraint libs into the native pack. Namespaced (export-qualified) shim
   modules.
2. **Dialect selection.** `dialect` promoted from cosmetic to functional: the
   explicit flag/CLI/API (D5.1) and per-search-path association (D5.2); the
   resolver threads the active subtree's dialect through `ExecuteUseModuleDirective`
   and the dependency walk.
3. **Per-module attribute hook (D2).** Formalise `verify_attributes(Module, …)`
   dispatch per attribute module in the engine; route the Scryer `put_atts` shim
   and the native libs through it; remove the bare-global-public collision. Update
   CLP(FD)/CLP(R)/coroutining + the clpz shim to the formal form.
4. **Per-load parse flags (D3).** Scope `double_quotes` (and any other parse-time
   flag a pack needs) to each library consult.
5. **Docs sweep.** This ADR to Accepted; repository-root CLAUDE.md quick-reference row; fix the
   stale CLP coexistence note; user-guide library section; regenerate predicate
   docs.
6. **Content sniff (D5.3).** Deferred.

## Alternatives rejected

- **Sticky engine-wide dialect mode with a conflict guard.** Rejected: it forbids
  genuinely-compatible combinations (`clpz` + `http`) for no reason. Dialect is a
  per-subtree resolution context, not global state (see the key insight above).
- **One flat shim that tries to cover all dialects' names at once.** Rejected:
  name collisions (`lists`, `apply`, `pairs`, `assoc` differ between Scryer and
  SWI) and semantic divergence (atts API, `double_quotes`, `format`) have nowhere
  to go without per-dialect namespacing.

## Amendment (2026-12-07): the predicates of Arity are a library the mode imports

### Context

The predicates of Arity/Prolog32 the engine has so far are builtins, there
for every program. One could not be: `string/1` is a builtin already, true
of a list of characters or codes, and to a program under `arity_compat` a
string is what `$text$` reads as, an atom. A flag read by the builtin would
change it for the engine's own code too, and a program cannot define it for
itself (ADR-059: a public builtin stays the engine's).

### Decision

`library(arity_compat)` is one of the engine's libraries, a module baked like the
others, and the home of what the dialect needs and the rest of the world
does not. What it exports hides a builtin of the same name for its importers
alone: an import is resolved before a builtin, in a call and in a meta-call
(ADR-038), and the engine and the other libraries keep the builtin.

A program under `arity_compat` imports it without asking:

- `shumway-compile --arity` resolves the import in each object, the engine
  having the library, and records the dependency: the linker has nothing to
  compile again, and the bundle loads the library with its exports imported
  into `user`, so the top level of a loaded program means the same;
- a consult under the flag loads it into `user`, as if the text had
  `:- use_module(library(arity_compat))`.

A module's own predicate comes before what it imports, as everywhere. A
program without the flag gets the library by asking for it. Loading a
bundle still does not turn the flag on: the flag is how text is read.

It exports `string/1`, true of an atom and of nothing else; the counters
`ctr_set/2`, `ctr_inc/2`, `ctr_dec/2` and `ctr_is/2`, integers kept by number
that belong to the engine and keep a change on backtracking; `chmod/2`, which
reads and sets the attributes `directory/6` reports; and `read_line/2`, a
line of a stream as an atom, failing at its end. The counters, the
attributes and the line are builtins with names of the engine's own
(`'$arity_ctr'/3` and its like) that the library alone calls. The Arity
predicates that are builtins already stay where they are; a new one goes
here.

In Arity/Prolog32 the clauses of a predicate are a chain of the database
too, under the predicate's name and arity. The library has that database:

- `assert/2` adds a clause, a fact or a rule, as clause number N of its
  predicate, counted from 1; N of 1 or less puts it first, one past the last
  or more puts it last. Elsewhere `assert/2` returns a clause reference, so
  the positional one is the library's. The engine does the insertion
  (`'$assert_at'/2`, ADR-015, amendment of 2026-12-07).
- `recorded/3` and `recorded_tro/3` walk the terms recorded under the key,
  when it is ground, and then the clauses of the dynamic predicate with the
  key's name and arity, in the caller's module: a fact as itself, a rule as
  `Head :- Body`. A clause's reference goes to `replace/2` and `erase/1`,
  which take clause references for every program.
- `hard_erase/1` is `erase/1`.
- `restore/0` with no `save/0` before it goes back to the dynamic database a
  bundle compiled under `arity_compat` loaded with, before its
  initialization goals: the program's initial state. Without such a bundle it
  clears the database, as before.

The rest of the builtins of the dialect the engine lacked are the library's
too: `concat/2,3`, `int_text/2`, `float_text/3`, `list_text/2`,
`substring/4`, `nth_char/3`, `string_upper/2`, `string_lower/2`, `inc/2`,
`dec/2`, `date/1`, the hash tables (`recordh/3`, `retrieveh/3`, `replaceh/4`,
`removeallh/1`), `create/2`, and `gc/0` and `expunge/0`, which the engine
has nothing to do for. A program's own helpers keep living in the program.

`atom_string/2` is the library's as well (amendment of 2026-12-11). The
engine's relates an atom to a packed string, which a program of the dialect
never has: its `$text$` is an atom. For such a program the atom is its own
string, in both directions, and the call fails when neither argument is an
atom, so `atom_string(41, S)` leaves the next clause to be tried.

The error settings are the engine's, kept with its streams. `fileerrors/2`
and `syntaxerrors/2` turn file and syntax errors on, as everywhere, or off,
as Arity's manual says: off, a file that `open/3,4`, `see/1`, `tell/1`,
`consult/1`, `reconsult/1`, `delete/1` or `rename/2` cannot find, open or
change fails the call, and a term that does not parse fails its read and is
skipped by a consult without a report. Either way the error leaves Arity's
code, which `errcode/2` reads and sets: 1 for a syntax error, 1001 file not
found, 1002 path not found, 1004 access denied. The library sets them
through `'$arity_errors'/3` and `'$arity_errcode'/2`.

Under the `arity_compat` flag a file error raises nothing with
`fileerrors/2` on either: `open/3,4`, `see/1`, `tell/1`, `delete/1` and
`rename/2` write the error on `user_error` and fail, and `consult/1` and
`reconsult/1` fail without a word, as Arity's do. The registry of streams
reads the flag at the error, as a query, a directive or a bundle sets it.
A load under the flag also looks for a name without an extension as that
name, then with Arity's `.ari`, then with `.pl`.

Code worlds (`create_world/1`, `code_world/2`, `delete_world/1`,
`what_worlds/1`) are snapshots of the dynamic database, as `save/0` takes
one. The current world's clauses are the database; the engine keeps those
of every other world (`'$arity_world_keep'/1`, `'$arity_world_take'/1`,
`'$arity_world_drop'/1`), and a change of world puts back the clauses the
world had when it was left, or none in a world just created. Static
predicates, the recorded database and the library's own dynamic predicates
(the hash tables) are the same in every world. Arity's data worlds are not
there.

The library is a module that owns its dynamic predicates, as its code,
compiled without the flag, expects (the hash tables are one). A bundle's
module owns them or not by how the bundle was compiled, not by the flag the
engine has when it loads: an engine library loaded by text read under the
flag was taken for one that does not, and its code did not see what it
asserted.

The module is named after the flag and not after the dialect: the file a
program keeps its own compatibility predicates in is likely to be called
`arity`, and two modules cannot share a name.

### A name the program defines is the program's

A name the library exports that the program defines public or dynamic is the
program's (ADR-059, amendment of 2026-12-07), in the module that defines it,
in the others, in a meta-call and at the top level. An import comes before a
public, which is how the library hides a builtin, so its hold on a
program's name is let go:

- the module that defines the name does not import it;
- the linker, which sees every module, takes the import out of the others
  and compiles them again, with a note of which definition runs
  (`program_keeps_library_name`). An object without its clause terms cannot
  be compiled again and gets a warning;
- `user` stops importing the name when the bundle has loaded, and when text
  consulted under the flag declares it.

Text consulted before the program's definition was called the library's and
keeps calling it: a consult binds a call when it reads it.

Tests: `ArityLibraryTests`, `ArityLibraryPredicatesTests`,
`ArityLibraryProgramNamesTests`, `ArityErrorSettingsTests`,
`ArityCodeWorldTests`.

### A predicate that exists only at run time

Under `arity_compat`, `:- extrn p/N:interp` declares `p/N` dynamic. The
annotation says the predicate's clauses are asserted or consulted while the
program runs, and no source file has them: without a declaration a strict
link has nothing to resolve the calls to. A dynamic predicate under the flag
is global, so the modules that name it share one. Any other annotation
(`:far`) leaves the directive what it was, a note the linker has no use for.

Tests: `ArityInterpExtrnTests`.

### The mode while the program runs

Added 2026-12-08.

A bundle compiled under `arity_compat` turns the flag on in the engine that
loads it. A program reads, while it runs, text written as its sources are: a
term a C function hands it, a file of clauses it saved and consults. An
engine that loaded such a bundle with the flag off read that text as the
standard's, and a `$text$` was a syntax error. A host that goes on to consult
standard files sets the flag off after the load.

`string_term/2` and `string_termq/2` read a text as `read/1` does, with the
operators and the flags of the moment, and take a syntax error as
`syntaxerrors/2` says. They used to read with the default flags whatever the
mode.

A term written quoted is written for the reader that takes it back. Arity's
reader takes no escape in a quoted atom: a quote is written twice, and a
backslash or a control character stands for itself. Under the flag the
writers do that (`writeq/1`, `write_canonical/1`, `write_term/2` with
`quoted(true)`, `format/2` with `~q`, `term_to_atom/2`, `string_termq/2`,
`portray_clause/1,2`, `listing/1`, `file_list/1,2`), and quote an atom with a
dollar sign in it, where the reader opens a string. With the standard's
escapes a path `C:\dir` was written `'C:\\dir'` and read back with two
backslashes, one more each time a file was saved and consulted, and an atom
with a quote in it did not read back at all. The writer asks the engine
through `IQuotedAtomHost`. Without the flag nothing changes.

Tests: `ArityRuntimeModeTests`; `ArityBundleSemanticsTests` reads the flag.

### `directory/6`

Added 2026-12-08.

`directory/6` reads its first argument as Arity does: which files, a name or
a pattern (`*` for any run of characters, `?` for any one, letters in either
case), with or without a folder before it. It gives the entries that match,
by name, with the time and the date of the last change as `time/1` and
`date/1` give theirs, `time(Hours, Minutes, Seconds, Hundredths)` and
`date(Year, Month, Day)`. It fails when nothing matches, which is how a
program asks whether a file is there, and it raises no error: Arity has no
exceptions, and a path that is no atom or a folder that cannot be read is a
failure too. It took the argument for a folder to list, raised an error for
one that was not there, and gave the time and the date as atoms.

Tests: `FileSystemOpsTests`.

### Arity has no exceptions

Added 2026-12-08.

Arity knows three kinds of error: of syntax and of files, which
`syntaxerrors/2` and `fileerrors/2` turn into a failure or into a message, and
of the system (memory, the database), which stop the program. An argument a
predicate cannot take is none of them: the call fails. A program written for
Arity has no `catch/3`, so the standard's error for such an argument stopped
it.

Under `arity_compat` an error raised for an argument is the failure of the
call, when the predicate is one of Arity's (the listing of its help file,
`ArityPredicates`) or one of the library's own builtins. The errors are
`instantiation_error`, `uninstantiation_error`, `type_error`, `domain_error`,
`representation_error`, and a `permission_error` that is not about a file or a
stream. The predicate is the one the error's context names.

The engine does it where an error surfaces, before any catcher sees it
(`RunStepsCatching`, and the resolver of a nested goal), which the three
tiers share. The machine is there as the predicate left it, and goes back to
the last choice point as after any failure.

What still raises: arithmetic (`is/2` and the comparisons are not in the
listing; Arity gives the atom `err` for a wrong expression, which would have a
comparison fail both ways), a syntax error whose setting is on, a file or a
stream error of a predicate the settings above do not cover, a resource
error, and a ball the program throws itself.

The flag decides, and not the module the call is in: compiled code does not
say in every tier which module a call comes from. The engine's own libraries
run under the flag too, and none of them depends on catching one of these
errors.

The library's predicates written in Prolog fail the same way (`create_world/1`
of a world that exists, `delete_world/1` of the current one), and `clause/2`
names itself in its errors, as the builtins do, to be known for one of
Arity's.

Tests: `ArityNeverRaisesTests`, `ArityNeverRaisesWasmTests`; the library's
tests of a wrong argument expect a failure.

#### The call fails where it stands (amendment of 2026-12-09)

The error was turned into a failure in the loop that runs the engine, by
going back to the last choice point. That is where the call's failure leads
in the interpreter, which pushes a choice point for the clauses left. Code a
predicate is compiled to takes a builtin's failure as a branch inside its
method, to the next clause or to the else of a condition, with no choice
point on the stack. By the time the loop saw the error the method was gone
and its branch with it: the whole predicate failed, where the interpreter
tried the next clause. A predicate changed its answers once it was hot.

The error is turned where the call stands. Tier-1 IL calls a builtin
through `IlBuiltinGuard`, which answers false for such an error. Only code
compiled for the mode has those calls: what an engine compiles while the
flag is on, and the compiled code of a bundle linked from a program compiled
with it. Any other code calls its builtins directly, as before, and pays
nothing. The guard calls the builtin through the address of its method, so a
guarded call costs what the direct one does: measured on `arg/3` in a loop,
with the CPU capped and the two forms alternated, 154.6 ns a turn guarded
and 155.5 direct. A builtin that is no static method the code can reach is
called by its number.

Two places were checked and left as they were, because there the failure
does go back to a choice point on the stack: the goal of a meta-call that
compiled code runs, and the wasm tier's call of a builtin. Their tests pass
with the loop's handling alone.

The prelude and the libraries the engine ships are not compiled for the
mode. They were read for a call of one of the mode's predicates that stands
where a failure has somewhere to go inside the predicate and that an
argument of the program can reach unchecked: none was found. An error such a
call raises leaves the library's method, and the loop turns it into the
failure of the library's predicate, as before.

Tests: `ArityFailureInCompiledCodeTests`, `ArityFailureInTheModuleTests`.

### A control character between tokens is layout

Added 2026-12-09.

Arity's reader takes a control character outside a quoted token for layout.
Sources written for DOS carry them: a stray escape left by an editor, and the
end-of-file mark (0x1A) after the last clause. The standard's reader refuses one,
so such a file did not load.

Under `arity_compat` the lexer skips a control character where it skips white
space, and takes one after a dot for the end of the clause. The scanner that
cuts a stream into sentences for `read/1` agrees with it, so a file of data
that ends in the mark gives `end_of_file` after its last term. Inside a
quoted token a control character stands for itself, as before.

Tests: `ArityControlCharacterTests`, `ArityRuntimeModeTests`.

### What `consult/1` and `reconsult/1` load is the database

Added 2026-12-10.

Arity's interpreter keeps what it consults in its database: a program
asserts to a consulted predicate, retracts from it and abolishes it, and a
reconsult after an abolish defines it again. The engine compiled a consulted
predicate as static. Under the flag `abolish/1` and `retract/1` of it failed,
and a predicate the program had declared dynamic came back static from the
reconsult that followed its abolish: the next abolish failed and the old
clauses stayed.

Under `arity_compat`, what `consult/1` and `reconsult/1` load into the global
module goes into the database. Each predicate the text defines that the
global module does not know yet is dynamic before its clauses are stored, as
if the text had declared it `:- dynamic`. A list of files and
`consult(user)` load the same way. A name the engine or the program already
defines keeps what it is: a builtin or a predicate of the library, a static
predicate of the program or of a bundle, and a legacy module's own, which a
global dynamic of the name would take over. The expansion hooks stay on their
static pipeline, as with `:- dynamic`, and a tabled predicate stays tabled.

The program the host loads (`ConsultFile`, `ConsultString`, a bundle) is the
compiled program, as Arity's compiled code is, and stays static. A module's
file and a load that the text's own goals start do not go into the database.

Cost, measured on a file of 2000 facts reloaded from a goal: a reload takes
45 ms, where loading the facts static took 68 ms, and calls to the facts are
about 17% faster. Abolishing and reconsulting a small file 200 times beside a
program of 50,000 static facts went from 7.9 s to 1.9 s: a static load linked
the whole program again each time.

Tests: `ArityConsultedDatabaseTests`.
