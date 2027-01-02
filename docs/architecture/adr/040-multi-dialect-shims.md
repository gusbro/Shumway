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

## Amendment (2026-12-30): compiled code and the caller's dialect

A builtin that takes a dialect's reading of its arguments asks for the module
of its caller, found from the code that runs and the continuations behind it.
Compiled code leaves the program counter where the interpreter entered it,
and names its continuations by markers, so a compiled predicate of a module
loaded as a dialect lost the dialect.

- The predicate that runs is the one the instruction at the program counter
  calls, or the one its marker names, and a marker on the continuation chain
  names its predicate.
- A method is one predicate's as far as these builtins see, so a predicate of
  a dialect's module that calls a builtin that asks for its caller, or makes
  a meta-call, is not compiled into another predicate's method: it is no leaf
  inlined in a caller, and no member of a region whose root is of another
  module. `BuiltinEntry.AsksCallerDialect` is found as `MayRunGoal` is, and
  the modules loaded as a dialect are noted by name (`DialectedModules`). An
  engine with no such module compiles as before.
- A wasm module that asks the host for a builtin says which predicate asks:
  the return address of the call, or, for a builtin in tail position, the
  address of the instruction.

Tests: `CompiledClauseTests.ABuiltinFindsItsCaller`, and
`CompiledClauseOnTheTierTests` on the wasm tier.

## Alternatives rejected

- **Sticky engine-wide dialect mode with a conflict guard.** Rejected: it forbids
  genuinely-compatible combinations (`clpz` + `http`) for no reason. Dialect is a
  per-subtree resolution context, not global state (see the key insight above).
- **One flat shim that tries to cover all dialects' names at once.** Rejected:
  name collisions (`lists`, `apply`, `pairs`, `assoc` differ between Scryer and
  SWI) and semantic divergence (atts API, `double_quotes`, `format`) have nowhere
  to go without per-dialect namespacing.

## Amendment (2026-12): Arity compatibility, the `arity_compat` mode

How a program written for Arity/Prolog32 runs under the `arity_compat` flag.

### The predicates of the dialect are a library the mode imports

`library(arity_compat)` is one of the engine's libraries. What it exports
hides a builtin of the same name for its importers alone: an import is
resolved before a builtin, in a call and in a meta-call (ADR-038), and the
engine and the other libraries keep the builtin. So a predicate that means
something else to the dialect goes here, not behind a flag the builtin
reads. The Arity predicates that already are builtins stay builtins.

A program under the flag imports the library without asking:
`shumway-compile --arity` records the import in each object, and a consult
under the flag loads it into `user`. Any other program asks for it with
`use_module/1`. The module is named after the flag, not the dialect: a
program is likely to have a file called `arity` of its own.

What it holds:

- Text. A `$text$` is read as an atom, so `string/1` is true of an atom
  alone and `atom_string/2` relates an atom to itself. `[]` is an atom like
  any other, so `string_length/2` gives it two characters. Also `concat/2,3`,
  `int_text/2`, `float_text/3`, `list_text/2`, `substring/4`, `nth_char/3`,
  `string_upper/2`, `string_lower/2`.
- The counters (`ctr_set/2`, `ctr_inc/2`, `ctr_dec/2`, `ctr_is/2`), which
  belong to the engine and keep a change on backtracking; `inc/2`, `dec/2`,
  `date/1`, `chmod/2`, `read_line/2`, `create/2`, the hash tables
  (`recordh/3`, `retrieveh/3`, `replaceh/4`, `removeallh/1`), and `gc/0` and
  `expunge/0`, which do nothing.
- The database, where the clauses of a predicate are a chain under its name
  and arity. `assert/2` adds a clause at a position (`'$assert_at'/2`,
  ADR-015, amendment of 2026-12-07). `recorded/3` and `recorded_tro/3` walk
  the recorded terms and then the clauses of the dynamic predicate of that
  name; a clause's reference goes to `replace/2` and `erase/1`.
  `hard_erase/1` is `erase/1`. `restore/0` with no `save/0` before it goes
  back to the database a bundle compiled under the flag loaded with.
- The predicates the engine has with another meaning. `time/1` gives the
  time of day and does not set the clock; the engine's `time/1`, which times
  a goal, is `time_goal/1`. The prelude's `meta_predicate(time(0))` belongs
  to the name (ADR-056), so the library's `time/1` takes its argument as
  `Module:Time`. `statistics/2` takes Arity's keys and passes any other to
  the engine's. `shell/1` succeeds whatever the exit code of the command.
- The error settings. `fileerrors/2` and `syntaxerrors/2` turn file and
  syntax errors into failures, and `errcode/2` reads and sets Arity's code:
  1 for a syntax error, 1001 file not found, 1002 path not found, 1004
  access denied.
- Code worlds (`create_world/1`, `code_world/2`, `delete_world/1`,
  `what_worlds/1`): snapshots of the dynamic database, as `save/0` takes
  one. Static predicates, the recorded database and the library's own
  dynamic predicates are the same in every world. Data worlds are not there.

What the library needs of the engine are builtins named `'$arity_...'` that
it alone calls. The library owns its dynamic predicates: a bundle's module
owns them or not by how it was compiled, not by the flag the engine has
when it loads.

### A name the program defines is the program's

A name the library exports that the program defines public or dynamic is the
program's (ADR-059, Arity amendment), in every module, in a meta-call and at
the top level. The module that defines it does not import it; the linker
takes the import out of the other modules and compiles them again, with a
note of which definition runs (`program_keeps_library_name`); `user` stops
importing the name. Text consulted before the program's definition keeps
calling the library's: a consult binds a call when it reads it.

### The mode and its defaults

Every way of turning the mode on goes through
`PrologFlags.TurnOnArityCompat`: the flag, the directive in a file,
`shumway-compile --arity` and the load of a bundle compiled under it. It
sets `double_quotes` to `codes`, `unknown` to `fail` and `arithmetic_errors`
to `err`, and an engine under the mode opens its files with
`eof_action(eof_code)`, which the standard's reads follow. A host that goes on to
consult standard files sets the flag off after loading the bundle.

Under the flag:

- `:- extrn p/N:interp` declares `p/N` dynamic: its clauses exist only at run
  time. A dynamic predicate under the flag is global.
- `string_term/2` and `string_termq/2` read with the operators and the flags
  of the moment, as `read/1` does.
- A term written quoted is written for Arity's reader, which takes no
  escape in a quoted atom: a quote is doubled, a backslash stands for itself,
  and an atom with a dollar sign is quoted. The writers ask the engine
  through `IQuotedAtomHost`.
- A control character outside a quoted token is layout, and one after a dot
  ends the clause: DOS sources end in 0x1A.
- A file error raises nothing: `open/3,4`, `see/1`, `tell/1`, `delete/1`,
  `rename/2`, `mkdir/1` and `rmdir/1` write it on `user_error` and fail, and `consult/1` and
  `reconsult/1` fail without a word. A load looks for a name without an
  extension as that name, then with `.ari`, then with `.pl`.
- The integers 0, 1 and 2 are handles wherever a stream is taken: 0 the
  current input and 1 the current output, as `see/1` and `tell/1` have them
  at that moment, and 2 `user_error`.
- A file is one byte a character: until the `encoding` flag is set, the
  default of a source and of a stream the program opens is ISO-8859-1
  (`PrologFlags.DefaultTextEncoding`, `StreamRegistry.DefaultEncodingName`),
  and UTF-8 again with the mode off. For a source a BOM, `:- encoding/1`,
  `shumway-compile --encoding` and the flag come first. A file the program
  opens with `see/1` or with Arity's `open/3` is read as its bytes: a byte
  order mark at its start is part of what it holds.
- `open/3` also takes Arity's order, `open(-Handle, +File, +Access)` with
  the access `r`, `w`, `a`, `rw` or `ra`. The file must exist. `w` writes
  over it from its start, `a` at its end, and `rw` and `ra` read and write
  it through one pointer (`SharedPointerWriter`), `ra` writing at its end.
  Any other call of `open/3` is ISO's.
- `current_predicate/1` takes a name alone, true when a predicate of that
  name is defined, whatever its arity. The predicate is ISO and no module can
  define it, so the prelude answers for the mode.
- `directory/6` takes a name or a pattern (`*`, `?`), gives the matching
  entries with `time/4` and `date/3` terms, and fails when nothing matches.
- A backslash is a character of a double-quoted string too, and `read/1`
  and the top level end a term where the lexer ends its tokens: no escape
  inside a quoted token, `$...$` a quoted token, a backquote and the
  character after it a code (`SentenceScanner`).
- `get0/1,2`, `get/1,2` and `skip/1,2` fail at the end of the input. The
  standard's `get_code/2` and `get_char/2` follow the stream's `eof_action`.
  `get/1,2` gives the next printing character in either mode: a code up to
  32 and the code 127 are passed over.
- A cut written in a snip, in the condition of `ifthenelse/3` or `ifthen/2`,
  in `not/1` or in `\+` cuts the clause; in `call/1`, `findall/3` and
  `bagof/3`, and in a variable goal, it is local. The program's clauses are
  compiled so (`MetaTransform.CutsReachTheClause`, which replaces such a cut
  by a cut to the clause's barrier before the construct is expanded); a goal
  built as the program runs is converted the same way where it is called
  (`MetaBodyConvert.CutsToTheCall`, under `Activation.ArityArithmetic`), and
  a wasm module leaves those constructs to the engine under the mode. The
  prelude and a module with `module/2` keep the standard's local cut.
- Arithmetic has the dialect's functions (`ArityFunctions`): `round/2` (a
  half to the even digit, from the exact value: `FloatDecimals`), `min` and
  `max` of any number of arguments, `ifthenelse/3`, which evaluates the one
  branch it gives, a logical `not/1`, `and`, `or`, `\+/`, a list of one
  element, `^` with a negative exponent, the integer operators on the whole
  part of a float, shifts of 32 bits, a comparison as a function with its
  sides exchanged, and `random/0`. The integer lanes of the two tiers and of
  wasm compute the same for integers (`ArithmeticEvaluator.OnIntegers`).
- A float is written in 11 significant digits, a half to the even one, plain
  from 1.0e-12 up to 1.0e12 and with an exponent outside
  (`Number.FormatArityFloat`), by the writers and by the predicates that
  give a number's text.
- `write/1,2`, `writeq/1,2`, `print/1,2`, `display/1,2`, `string_term/2` and
  `string_termq/2` lay a term out as the dialect does
  (`TermRenderOptions.ArityLayout`): a space on each side of an infix
  operator and after a prefix one, none after the comma of an argument, a
  space inside the brackets of a quoted list, only a prefix operator atom on
  the left of an infix one in parentheses, `display/1` quoted, and
  `'$VAR'(N)` as any other term. `write_term/2` and `write_canonical/1` keep
  the standard's layout. `listing/1` and `portray_clause/1` write each term
  so (`AstTermRenderer`, with the dialect's operators), and `listing/1`
  writes no `:- dynamic` line and no message for a predicate that is not
  there.
- `int_text/2`, `float_text/3` and `name/2` relate a number and its text as
  the dialect does (`ArityTextBuiltins`): an integer only for the first and
  the last, the formats `general`, `fixed(N)` and `scientific(N)` for the
  second, a text that is given read and compared by value, and failure for
  anything else.
- Not followed: in the dialect a compiled predicate and the clauses asserted
  under its name are two predicates, and `call/1` reaches a compiled one
  only when it is `:- visible`. Here `:- visible` declares one dynamic
  predicate that starts with the clauses of the text (ADR-023), and a
  meta-call reaches every predicate of its file. The guide says so.
- The library defines the dialect's predicates on terms (`arg0/3`,
  `argrep/4`, `term_concat/3`, `eq/2`, `compare/4`, `varnames/1`), on the
  bits of a 32-bit integer, on the recorded database by position and by
  reference, on hash tables (`defineh/2`, `removeh/3`), on files by position
  and by bytes (`seek/4`, the `read_` and `write_` family, `read_string/2,3`,
  `stdin/2`, `stdout/2`, `stdinout/3`, `see_h/1`, `tell_h/1`, `p_open/3`)
  and on the system (`date_day/2`, `pfname/5`, `getEnvVar/2`,
  `command_string/1`, `disk/1`, `reset_op/0`, `system/1`), in Prolog over a
  few builtins (`ArityMoreBuiltins`, `StreamBuiltins.AritySeek`). The ones
  for windows, dialogs, the keyboard, B-trees and DLLs stay undefined.
- A goal directive of a file that `consult/1` or `reconsult/1` loads as the
  program runs is run where it stands, as the dialect's interpreter does;
  the program's own text is its compiler's, which takes none, and keeps the
  warning.
- The compiler's forms: `:- extrn (p/1, q/2):interp`, `:- visible all` and
  `:- visible arity_builtins` (nothing to declare here), `#prolog` as the end
  of a `:- c.` section, with a warning for a section that has no end, a C
  block variable of no type as a `long` and `(X, Y): type` for several. `:-
  arith(long)` and `:- arith(short)` are an error: they make `/` of two
  integers an integer, which is not done here.
- `:- define`, in either mode (`ClauseReader`): a macro with arguments is
  matched by unification, which may bind variables of the clause;
  `define(A is E)` evaluates E where A is used and gives `err` for what it
  cannot; `define(N/A =.. T)` names T's name, arity and argument positions;
  `define(Name)` stands for 1. What a macro gave is looked at again, and one
  that gives itself back is an error of its clause.
- `mod` is the remainder of the truncating division, `log/1` the base 10
  logarithm and `ln/1` the natural one. The program's clauses are compiled
  with those operations (`ClauseCompiler.ArityArithmetic`), so a call pays
  nothing; the prelude and a module with `module/2` keep the standard's. An
  expression evaluated as a term reads the engine's flag
  (`Activation.ArityArithmetic`), and a wasm module leaves those three names
  to the engine.
- A result of `is/2` that is a float, a whole number and within 32 bits is
  that integer, whatever computed it (`12 / 2` is `6`, `sqrt(16)` is `4`), as
  the dialect keeps its numbers. It is decided where a result that is no
  small integer becomes a cell (`ArithmeticEvaluator.IsResult`), never on the
  integer lane, and a constant expression folds the same way. A wasm module
  leaves a float result to the engine (`WasmAbi.WholeFloats`). A float written
  in the text stays a float, and `1` does not unify with `1.0` (ADR-015).
- The standard order compares two numbers by value, whatever their type; a
  float and an integer of the same value keep the float first, so that
  `compare/3` and `==/2` agree.
- A key of the recorded database is its name and arity: the arguments of the
  key are not looked at, bound or not. A retry of `recorded/3` reads the
  chain as it is then (ADR-015).
- A text is read with the operators of the dialect, as its `current_op/3`
  lists them (`OperatorTable.UseArityOperators`): the bit operators (655 to
  675) and the comparisons (600 and 650) bind looser than `+`, `->` (800)
  tighter than a comma, a prefix minus (500, `fx`) looser than `*`, `=` is
  `xfy`, and `case`, `and`, `or`, `spy`, `nospy`, `module` and `..` are
  operators. So `X is A /\ B + 1` is `A /\ (B + 1)`, and `p, q -> r` is
  `p, (q -> r)`. The reader of a file, the engine's table for `read/1`,
  `op/3` and the writers, and the load of a bundle compiled under the mode
  all take it; turning the flag off puts the standard table back. The
  operators the standard has and the dialect has not stay.
- `case([C1 -> A1, ..., Cn -> An | Default])` written as a goal is the chain
  `( C1 -> A1 ; ... ; Cn -> An ; Default )`, with `true` for a list that ends
  in `[]`, and `fail` from an element that is no `->`. The reader writes the
  chain (`ArityCase`), as it writes `once/1` for a snip. A list built as the
  program runs goes to `case/1` of the library.
- At the link of a program compiled under the mode, a goal written inside
  `ifthenelse/3`, `ifthen/2`, `not/1`, `\+`, a snip or `case/1` is a call of
  its clause, as one written beside it: its predicate has to be defined,
  declared (`:- extrn p/N:interp.`) or asserted somewhere in the program, or
  the link fails with `missing_predicate`, naming the program's predicate
  and never a helper of its clause. The compiler reports nothing: it marks
  each reference as a call or as a goal given to a predicate
  (`ShmoCallEdge.IsMeta`), and the linker decides. A predicate given only as
  a goal (to `findall/3`, `bagof/3`, `setof/3`, `call/N`) and defined
  nowhere links as one with no clauses, with a warning; one the program
  asserts gets a note.
- A condition of `:- if` on what a `define` stands for is answered from the
  text: two ground terms, two expressions of numbers, `defined/1`. This
  holds without the flag too. Under the flag a condition that is none of the
  known forms is false and says nothing, consulted or compiled, as in the
  dialect's compiler, and its negation holds; without the flag a load runs
  it as a goal and the compiler warns.

### Arity has no exceptions

An argument a predicate cannot take makes the call fail. Under the flag an
error raised for an argument is the failure of the call, when the predicate
is one of Arity's (`ArityPredicates`, the listing of its help file) or one
of the library's own builtins. The errors are `instantiation_error`,
`uninstantiation_error`, `type_error`, `domain_error`,
`representation_error`, and a `permission_error` that is not about a file or
a stream.

What still raises: a file or stream error the settings do not cover, a
resource error, and a ball the program throws. A term that `read/1,2` cannot
read raises nothing: with `syntaxerrors` on the read reports it on
`user_error` and reads the next term, and with it off the read of that term
fails. `string_term/2` and `string_termq/2` fail in either case, and give
`end_of_file` for a text with no term.

Arithmetic answers `err`, as Arity's does. An evaluation that raises gives
the atom instead: `is/2` binds it, arithmetic on it gives it again, and a
comparison with it fails, so `A < B` and `A >= B` both fail when `B` is
`err`. A system error and what is the machine's, an area or a number that
cannot grow (`ErrorOrigin.Engine`), still raise; a result the evaluator
finds too large is an overflow and answers `err`. The flag
`arithmetic_errors`, which exists under the mode only, set to `error` keeps
the standard's errors. It holds for all code that runs under the flag, the
prelude and the engine's libraries too, so a loop there that stops on a
comparison checks that its count is a number (`tab/1` does). The decision is
taken where the error is raised, in the slow halves of `ArithEvalStack` and
in the builtins `is/2` and the comparisons, from the activation's
`ArithmeticAnswersErr`, which is read only once an evaluation has raised.
The wasm tier hands such an evaluation to Tier-0.

The flag decides, not the module the call is in. The call fails where it
stands, on every tier:

- the loop that runs the engine turns the error into a failure before any
  catcher sees it (`RunStepsCatching`, and the resolver of a nested goal).
  That covers the interpreter, the goal of a meta-call and the wasm tier,
  where the failure goes back to a choice point on the stack;
- Tier-1 code takes a builtin's failure as a branch inside its method, so
  code compiled for the mode calls such a builtin through
  `IlBuiltinGuard`, which answers false for the error. A guarded call costs
  what a direct one does. Code not compiled for the mode calls its builtins
  directly.

The prelude and the engine's libraries are not compiled for the mode. A new
call there of one of the mode's predicates, where a failure has somewhere to
go inside the predicate, must check its arguments first.

### What `consult/1` and `reconsult/1` load is the database

Under the flag, what `consult/1` and `reconsult/1` load into the global
module goes into the database, as in Arity's interpreter: each predicate the
text defines that the global module does not know yet is dynamic, so the
program asserts to it, retracts from it and abolishes it, and a reconsult
defines it again. A name the engine or the program already defines keeps
what it is. The expansion hooks and tabled predicates stay as they are.

The program the host loads (`ConsultFile`, `ConsultString`, a bundle) is the
compiled program and stays static. A module's file, and a load the text's
own goals start, do not go into the database.

Tests: `ArityLibraryTests`, `ArityLibraryPredicatesTests`,
`ArityLibraryProgramNamesTests`, `ArityDatabaseTests`,
`ArityErrorSettingsTests`, `ArityCodeWorldTests`, `ArityInterpExtrnTests`,
`ArityRuntimeModeTests`, `ArityBundleSemanticsTests`,
`ArityControlCharacterTests`, `FileSystemOpsTests`, `ArityNeverRaisesTests`,
`ArityNeverRaisesWasmTests`, `ArityFailureInCompiledCodeTests`,
`ArityFailureInTheModuleTests`, `ArityConsultedDatabaseTests`,
`ArityOwnMeaningsTests`, `ArityCutReachTests`, `ArityCutReachWasmTests`,
`ArityArithmeticFunctionsTests`, `ArityArithmeticFunctionsWasmTests`,
`ArityWriterLayoutTests`, `ArityNumberTextTests`, `ArityReadAndFilesTests`,
`ArityDefineTests`, `ArityCompilerFormsTests`, `ArityMorePredicatesTests`.
