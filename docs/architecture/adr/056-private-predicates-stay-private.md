# ADR-056: A Module's Private Predicates Stay Private

## Status

Accepted (2026-09-26). Amends [ADR-008](008-module-visibility.md) and
[ADR-038](038-library-loading.md). Withdraws the consult-direct fallback of
commit 39a0f863 (August 2026).

Amended 2026-11-06 (built 2026-11-07): points 2 and 6 hold for the legacy
world only, and point 3 is withdrawn. A dynamic predicate of an
export-qualified module is that module's own (ADR-038, amendment).

Amended 2026-11-23: a library without a module directive defines
predicates of `user` loaded from its bundle as it does loaded from its
source (the amendment at the end).

Amended 2026-11-26: an entry point names an export (the second amendment).

Amended 2026-12-05: compiled code does not take the alias of a predicate
of `user`'s (the third amendment).

Amended 2026-12-27: the recovery goal of a `catch/3` names its helper with
its module (point 4).

Amended 2026-12-29: a text loaded over a linked file without `module/2` is
apart from it (the last amendment).

## Context

A predicate that a `:- module` file does not export is private to that
module. The linker has always enforced it: a bare call to another module's
private is a `missing_predicate` error. The interactive engine did not.

In August 2026 the engine gained a fallback for the top level: when a bare
goal was about to raise `existence_error`, it was resolved to the one
directly consulted module that defined the name as a private, and to an
ambiguity error when two did. The intent was the top level, and every test
of it called from a query. The implementation sat in the dispatch sites,
where every unresolved bare call ends, so it answered for any caller: a
clause of another module, a clause of a file without a module directive, a
runtime-built goal. A private predicate became reachable from everywhere
as soon as its module was consulted directly, and the same program behaved
differently in the REPL and in a linked executable.

No reference system does this. Scryer raises `existence_error` for a bare
call to another module's private, from the top level and from another
module alike, and reaches it only through `M:Goal`; SICStus documents the
same rule.

## Decision

1. **The fallback is removed.** A private predicate is called by its bare
   name only from its own module's clauses. The top level, another module
   and a file without a module directive reach it only by qualifying:
   `m:p(X)`, `call(m:p(X))`, `G = m:p(X), call(G)`.
2. Nothing else changes. A file without a module directive consulted
   interactively defines predicates of `user`. Dynamic predicates stay
   global (ADR-008). A use_module import and the auto-import of a directly
   consulted module's exports into `user` work as before.
3. The name of a private cannot become a global dynamic: `assertz` on it
   from outside the module raises `permission_error(modify,
   static_procedure, _)`. A global dynamic of that name would take it over
   inside the module, since dynamic predicates are global.
4. **No bare alias for a private.** The address map runtime meta-calls
   use gave every module-local predicate an alias under its bare name, so
   `G = p(X), call(G)` reached a private from anywhere. Only two kinds of
   local keep one: those of `user`, which is the global module, and the
   helpers the compiler generates. Nothing compiled now names a helper
   bare: each file numbers its helpers from one, so two modules have
   helpers of the same name, and the prelude is one of the modules. The
   recovery goal of a `catch/3`, a term until something is thrown, was
   the last to do so, and ran the helper of whichever module gave the
   name first. The alias stays for the bundles linked before that.
5. **A meta-argument carries its module.** What the aliases really served
   was a closure a module hands to a library predicate: `maplist(ok, L)`
   calls `ok` from maplist's clauses, which cannot see the module's
   private `ok`. The module now goes with the closure, as in SICStus and
   Scryer:
   - At compile time, a meta-argument of a call in module `m` becomes
     `m:Arg`. The meta-arguments are those of the callee's
     `meta_predicate` declaration. The prelude declares its higher-order
     predicates too (`maplist`, `foldl`, `include`, `exclude`,
     `partition`, `predsort`, `time`, and `phrase` with its body as `//`),
     and `predicate_property/2` reports them. When the callee is the
     system's (a builtin or one of the prelude's), an argument
     that resolves the same from any module stays as written: one naming
     a global or builtin predicate that is neither a control construct
     nor a meta-predicate. In `user`, whose own predicates are global,
     that leaves variables and imports to qualify, and a control construct
     only through a sub-goal that needs it: wrapped anyway, the module
     showed in an ISO error's culprit (`call(',', fail, 3)` reported
     `(user:fail, user:3)`). When the callee is another module's, every
     goal is qualified, `user`'s and a builtin's too: that module may
     define the name for itself (ADR-059), and its own would run. An ISO
     builtin, which no module defines, stays as written, and so does what
     is not a goal, a number say. A call to the module's
     own predicate is not qualified: its clauses resolve in the same
     module, and whatever they pass on to another module is qualified
     there, at the crossing. Qualifying it would wrap a library's
     recursion (`maplist` calling itself) once per step.
   - At run time, a goal dispatched with a module (a variable goal a
     clause of `m` meta-calls, or `m:Goal`) passes the module to its
     meta-arguments the same way. `user` passes none: its predicates are
     global.
   - `M:Goal`, at compile time or at run time, makes `M` the context of
     Goal's meta-arguments, so `hof:apply_to(ok, X)` looks for `ok` in
     `hof`, as in Scryer.
   - The goals a `verify_attributes/3` hook returns run in the
     attribute's module, as in SICStus and Scryer.
   - A builtin that judges a meta-argument looks past its qualifier:
     `setup_call_cleanup/3` raises `instantiation_error` for `M:X` with
     `X` unbound, and `bagof/3` and `setof/3` find the `^` inside
     `M:(V^Goal)`.
   - `phrase(m:Body, L)` translates `Body` and runs it in `m`.
6. `:- dynamic` and `:- visible` predicates are global and unaffected.
7. **A link knows the declarations.** An object and a bundle carry the
   `meta_predicate` templates of their module. A file compiled apart does
   not see the declarations of the modules it calls, so the link compiles
   it again with them when one of its clauses names such a predicate, and
   so does the load of an archive, which nothing linked. The load of a
   bundle records the templates in the engine, for the goals made at run
   time and for what is consulted afterwards. A debuggable object's clauses
   keep the position of each of their terms, so compiled again they have the
   same stop sites.
8. **The linker agrees.** A written `M:Goal` in compiled code links when `M`
   defines the predicate, public or not, as it runs in the REPL; it used to
   require a public. The predicate it reaches is called by name from outside
   its module, so link-time optimization counts it among the externally
   reachable seeds: region pruning keeps its standalone form instead of
   treating it as reachable only from its module's own code.

## Consequences

- The REPL, the embedding API and a linked executable resolve a bare call
  the same way.
- A program or test that called a private from the top level has to
  qualify the call or export the predicate.
- A higher-order predicate a library defines without a `meta_predicate`
  declaration cannot call a module's private closure; it could only
  through the aliases. SICStus and Scryer have the same requirement: only
  a `meta_predicate` declaration carries the caller's module.
- A goal frozen in `user` is stored `user:G`, since it runs there, and the
  top level shows it without the module, as Scryer's does.
- A qualified closure is a small term built per call: on the clp(Z)
  benchmark heap cells grow 1 to 5 percent, inferences and time are
  unchanged within noise. The Van Roy set allocates exactly what it did.

## Tests

`ModulePrivatePredicateTests`: the top level, another module and a file
without a module directive all get `existence_error`, for a direct call
and for a goal built at run time; qualifying reaches the private; two
modules keep their own private of the same name; a use_module
dependency's private stays private; dynamics stay global; the private's
name cannot become a global dynamic. A module's private closures reach
`maplist`, `include`, `foldl`, `predsort` and a declared meta-predicate,
directly and through a goal built at run time; a frozen goal and a hook's
goals run in their module; `phrase` runs a qualified body there; `user`'s
predicates stay reachable from library meta-calls; `M:Goal` gives `M` the
context. `QualifiedPrivateCallLinkTests`: a written `M:Goal` to a private
links and runs, with and without WAM, and the private is among the
externally reachable seeds. Red counter-proofs: restoring every alias fails
the runtime-goal tests, dropping the meta-argument specs fails the closure
tests, and dropping the qualified targets from the seeds fails the seed
test.
`ClosureKeepsItsModuleTests`: closures handed to another module whose own
predicates have the same names, consulted on both tiers, linked from
objects compiled apart (release, stripped, IL only, debuggable), from an
archive and against a library; the stop sites of a debuggable object the
link compiled again.

## Amendment (2026-11-23): a library without a module directive, from its bundle

### Context

Point 2 says that a file without a module directive defines predicates of
`user`. A link gives such a file a module named after it, and its
predicates become that module's locals. Loaded from its source by
`use_module(library(X))`, the library defined predicates of `user`; loaded
from its bundle, the same library had none, because by point 4 its locals
kept no bare alias. Two such libraries compiled apart could not call each
other: an application compiled for a runtime library, loaded after the
runtime's bundle, raised `existence_error` for every runtime predicate it
called, and so did the top level, until each call was qualified.

### Decision

1. A library without a module directive that `use_module/1` or
   `ensure_loaded/1` loads from its bundle defines predicates of `user`, as
   its source does. Its locals keep a bare alias, like `user`'s.
2. The links of the program (the static region, the dynamic region, a
   query, a relink) resolve a bare call that nothing else defines to such a
   local, so the compiled code of another bundle, a clause asserted later
   and the top level reach it as they reach the source's predicates. The
   library loaded first answers for a name that two of them define.
3. `consult/1` of a bundle is unchanged: the bundle's modules keep their
   locals, and the REPL's promotion of a command-line bundle is unchanged.

### Consequences

- A bare library's bundle and its source are interchangeable.
- A library with `:- module/2` is unaffected: its exports are imported, its
  privates stay private.

### Tests

`BareLibraryBundleTests`: two such libraries from their bundles, each call
from the top level, from either library, from an unrelated module and
through `call/1`, in the query that loads them and in the next ones; a
clause asserted later; and `consult/1` of the bundle, which keeps them its
module's. Red counter-proof: without point 1, every call but the
`consult/1` case fails.

## Amendment (2026-11-26): an entry point names an export

### Decision

1. An entry point of a link (`--entry`) and a predicate the startup goal
   calls (`--goal`) name what a module with `:- module/2` exports. The
   linker refuses a private one.
2. A library link (`--library`) takes no entry point. Its `--goal` is the
   last initialization goal of the last input: the bundle runs it in that
   module when it loads.

### Tests

`PrivateEntryTests`, `LibraryLoadGoalTests`, `LibraryGoalCliTests`.

## Amendment (2026-12-05): compiled code does not take the alias of a predicate of `user`'s

### Context

```prolog
% m.pl
:- module(m).
t(X) :- foo(X).
```
```prolog
% user.pl
foo(new).
```

`m:t(X)` raises `existence_error(procedure, foo/1)` on Tier-0: `foo/1` is a
predicate of `user`'s, and the link does not resolve a module's call to it.
Once `t/1` was compiled, in IL or in wasm, the same query answered `X = new`.

By point 4 a predicate of `user`'s keeps an alias under its bare name in the
address map, for the meta-calls. Compiled code calls by functor id. When no
compiled code answers for the id, the host looks the id up in the address map
and runs the bytecode it finds there, so a call the link had left unresolved
found the alias.

On Tier-0 no call site takes that alias, whatever module the call is in. A
call of `user`'s to one of its own predicates is compiled under the
predicate's own name (`user$foo`), and one written before the predicate
existed is linked again when a load defines it (ADR-015, amendment of
2026-12-03).

### Decision

1. The bare name of a predicate of `user`'s is an alias, and the address map
   keeps the aliases apart from the definitions. A lookup finds a definition
   first and an alias after it, so the meta-calls resolve as before.
2. A call compiled into a clause reads the definitions only. There is one
   place for it: where the host forwards a call by functor id to bytecode.
   Both compiled tiers go through it.
3. The bare name of a helper the compiler generates, and that of a predicate
   of a library without a module directive loaded from its bundle (amendment
   of 2026-11-23), stay among the definitions: the link resolves a call by
   them.
4. No predicate is kept off a tier for the names it calls. A call to a name
   with no definition raises `existence_error` when it runs, or fails under
   the `unknown` flag, and reaches the predicate once a load defines it.
5. A wasm module that meta-calls a goal asks the host once and keeps the
   answer, and from then on calls the predicate by functor id. For a goal
   that names a predicate of `user`'s the host answers with the predicate's
   own name (`user$foo`), which is a definition.

### Not chosen

Keeping off the tiers a predicate that calls a name the program does not
hold. A name with no definition when its caller is compiled is ordinary: a
predicate a later file defines, a dynamic predicate the program creates as it
runs, a library module compiled apart from the one it calls. Each of those
callers would have stayed on Tier-0.

### Consequences

- Tier-0, IL and wasm answer the same for a module's call to a name that only
  `user` defines.
- The call costs what it did. The forward reads the definitions as it read
  the map before; the aliases are read after them, by a lookup that finds no
  definition.
- A meta-call of a predicate of `user`'s by its bare name reads the aliases
  after the definitions, when its route is not cached.

### Tests

`LinkedCallTargetTests` (IL, on Tier-0, in regions and as one method per
predicate) and `LinkedCallOnTierTests` (wasm), with Tier-0 as the oracle: the
call as a last call and as one that is not, the predicate of `user`'s
consulted before and after the module, a module with an export list, `user`'s
own call, a module's own local, a public of another module, the clause of a
dynamic predicate, a predicate a region takes in as a member. The caller is
on the tier in each case that says so, and one compiled before its callee
exists reaches it after a load defines it. `LayeredIntMapTests`: an alias is
found by a lookup and not as a definition, a definition hides an alias of its
key, each key is counted once. Red counter-proofs: with the forward reading
the aliases, the eight cases of IL and the four of wasm that call a predicate
of `user`'s answer `X = new`; with the host answering a module with the bare
name, the three cases of `InlineMetaCallFrameTests` raise `existence_error`
for a predicate of `user`'s that a module of a baked library meta-calls.

## Amendment (2026-12-29): a text loaded over a linked file

A file without `module/2` is the module model of Arity/Prolog32, where a
compiled predicate and one loaded later under the same name are two
predicates. A call written in compiled code goes to the compiled one for good.
A file linked here is a module named after it, so the same holds, except in
three places: a clause of the linked file running at the load was refused with
"cannot continue after the load", a text that declared public what the linked
file has public was refused, and `listing/1` printed both predicates as one.

### Decision

1. The code of a linked file without `module/2` calls its own predicates,
   whatever is loaded after it. It holds with `arity_compat` on and off, and
   for a clause that is running when the load happens. A load over a linked
   `module/2` file replaces the module, as over a consulted one.
2. A public predicate belongs to the module that declares it. The names a load
   changes in `user` are no names of that module's code (ADR-015).
3. What a text without a module directive declares public, and a linked file
   without `module/2` has public already, is the text's own, a private of
   `user`. The prelude is such a file. A predicate the text declares
   `multifile` adds to the linked one, as before. Two linked files, or two
   consulted modules, that declare one name public are refused as before.
4. `listing(P)` shows the predicate a goal of `user` calls by that name, and
   `listing(M:P)` the one of `M`. `listing/0` shows all of them.

### Consequence

A program without `module/2` answers one way linked and another consulted when
a file is loaded over it. The guide says so, and `module/2` is the way to
replace a part of a linked program.

Tests: `LoadOverLinkedProgramTests`.
