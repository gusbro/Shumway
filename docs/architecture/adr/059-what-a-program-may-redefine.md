# ADR-059: What a Program May Redefine

## Status

Accepted (2026-09-28). Amends [ADR-008](008-module-visibility.md) (a module may
no longer shadow an ISO builtin) and replaces the rule in
`ConsultPipeline.IsProtectedHead`.

Amended 2026-12-04: the predicates the engine generates for a program are
named `$shum_...`. Amended 2026-12-07: a program under `arity_compat` keeps
what it defines. Amended 2026-12-11: `ifthen/2` and `ifthenelse/3` are
control constructs, and a declaration is part of a definition (the
amendments at the end).

## Context

Whether a clause may define a predicate the system already provides was
decided by the language the system's predicate is written in. A predicate
registered in C# (`BuiltinsRegistry`) was protected in the global module: a
clause for it raised `permission_error(modify, static_procedure, PI)` and was
dropped. A predicate the prelude defines in Prolog was not: the user's clauses
replaced it, silently. So `append/3`, moved to C# for speed, could not be
redefined, while `length/2`, written in Prolog, could; and moving a predicate
between the two for performance changed what programs may do.

Inside a named module every head but a control construct was allowed, and
shadowed the system's predicate for that module (ADR-008).

A redefinition, when it happened, was invisible to the introspection: after a
file defined `member/2`, the program ran the file's clauses, while
`listing(member/2)` said it was not defined, `predicate_property` reported
`built_in` and `current_predicate(member/2)` failed. ISO's `current_predicate/1`
enumerates the user-defined procedures, so that last one is a conformance
error.

ISO 13211-1 knows two kinds of system procedures, control constructs and
built-in predicates, and makes them static: adding a clause to one, from
Prolog text or with `assert`, is `permission_error(modify, static_procedure,
PI)`. That part is not ours to decide. The standard has no notion of a
library: `member/2`, `append/3` or `maplist/N` are not in it, and neither are
the predicates an implementation adds of its own; whether a program may
redefine those is the implementation's choice, and the rest of this ADR is
that choice.

## Decision

1. **Every system predicate has a category**, declared, not inferred from its
   implementation:

   | category | what it is |
   |---|---|
   | control | the control constructs: `,/2`, `;/2`, `->/2`, `*->/2`, `!/0`, `call/1`, `true/0`, `fail/0`, `catch/3`, `throw/1` |
   | ISO | the built-in predicates of ISO 13211-1 and its corrigenda (Cor.1, Cor.2, Cor.3), and `phrase/2,3` from 13211-3 (DCGs) |
   | engine | every other predicate the engine provides as part of the language: `format/2,3`, `between/3`, `succ/2`, `length/2`, `msort/2`, global variables, attributed variables, the `$`-internal ones, and so on |
   | library | the list and higher-order library: `append/3`, `member/2`, `memberchk/2`, `nth0/3`, `nth1/3`, `last/2`, `reverse/2`, `select/3`, `subtract/3`, `sum_list/2`, `maplist/N`, `foldl/N`, and the like |

   The category is declared with the rest of the predicate's metadata, in the
   one place the predicate reference is generated from: a `kind` argument of
   `BuiltinsRegistry.Register` for a predicate written in C#, a field of the
   `%! Template | Section | Kind | Summary` comment for one written in Prolog.
   Where the field is left out, the source decides: a C# builtin or a prelude
   predicate is engine, a predicate of a loadable library (`library(clpfd)`,
   `library(clpr)`, ...) is library. Every ISO builtin, every control
   construct and every library predicate of the prelude or of C# says so
   explicitly. The compiler-lowered connectives (`,/2`, `;/2`, `->/2`,
   `*->/2`, `!/0`), which have no entry of their own, are control. There is
   no separate list to keep in step.

2. **What a clause may define:**

   | category | in the global module (a file without `:- module`) | in a named module |
   |---|---|---|
   | control, ISO | error | error |
   | engine | error | local definition, silent |
   | library | redefinition, with a warning | local definition, silent |

   The first row is conformance, not policy: ISO forbids it, in any module.
   The error is `permission_error(modify, static_procedure, PI)`, reported
   through the warnings channel; the clause is dropped and the rest of the file
   loads, as today. The warning names the predicate and says the file's
   definition overrides the library's.

   A named module shadows for itself only: its clauses call its own
   definition, every other module keeps the system's. The warning is for the
   global module because a redefinition there changes what every file without
   a module sees; inside a module it is ordinary, and libraries brought in
   from elsewhere do it without meaning anything by it.

   A library loaded from a dialect-tagged directory (`-L scryer:DIR`, ADR-040)
   that defines a control construct or an ISO builtin is another system's
   implementation of the standard: Scryer's `dcgs` defines `phrase/2,3`, its
   `builtins` defines most of 13211-1. Its clauses for those predicates are
   dropped without a report, and the library and its importers run the
   engine's. The error stays for text without a dialect.

3. **The library keeps its own.** A library predicate that calls another one
   (`nonmember/2` calls `member/2`) calls the library's, whatever a program
   redefined. That is already the case and stays a requirement.

4. **The introspection describes what runs.** For a redefined predicate:
   - `listing/1` lists the program's clauses;
   - `predicate_property/2` does not report `built_in`; it reports what a
     predicate of the program reports (`static` or `dynamic`, `defined`,
     `number_of_clauses(N)`, `file(F)`) and a new property, `redefined`;
   - `current_predicate/1` succeeds;
   - `clause/2` behaves as for any static predicate of the program.

5. **`assertz/1` and friends are unchanged**: they refuse a system predicate of
   any category. Loading a definition and mutating a loaded one at run time
   are different acts.

6. **Dynamic declarations follow the same table**: `:- dynamic` for a control,
   ISO or (in the global module) engine predicate is the same error.

## Consequences

### Positive

- The rule is the same whatever language a predicate is written in, and moving
  one between C# and Prolog changes nothing a program can observe.
- A file without modules cannot change the meaning of anything the engine
  provides, and hears about it when it overrides the library.
- Libraries loaded from elsewhere can define their own `format/2` or
  `between/3` without warnings, and cannot redefine ISO.
- `current_predicate/1` conforms, and the tools show what the program runs.

### Negative

- A test checks that the ISO category covers 13211-1, its corrigenda
  and 13211-3 exactly: an ISO builtin left unmarked, or one of ours marked ISO, fails it.
- A module that shadowed an ISO builtin loaded before and now reports an
  error for that clause, as the standard requires.

## Validation

- A table test: for one predicate of each category, a clause in the global
  module and in a named module gives the error, the warning, or nothing, as
  the table says.
- The introspection after a redefinition: `listing`, `predicate_property`,
  `current_predicate`, `clause/2`.
- The library keeps its own: `nonmember/2` with `member/2` redefined.
- The generated predicate reference shows each predicate's category, and its
  staleness test covers it.
- The library suites (SWI, Scryer, Logtalk, clp(Z)) load as before, save for
  a clause that shadowed an ISO builtin, which is reported.

## Amendment (2026-12-04): the predicates the engine generates are named `$shum_...`

### Context

The compiler makes predicates of its own for a program: a helper for a `;`,
a `\+`, an `->`, a `once/1`, a `catch/3` or a `findall/3` of a clause body,
two predicates for the clauses of a tabled one, a copy of a dynamic
predicate's snapshot. They were named `$disj_12`, `$tbase$p`, `$snapshot$p`:
a leading `$`, and nothing else that was the engine's. The code that has to
tell them from the program's predicates went by the leading `$`, or by the
shape of the rest of the name.

A program may name its predicates with a leading `$`, and libraries do: the
Logtalk runtime names all of its own `$lgt_...`. A load in a goal took those
for helpers, compiled the wrong clauses for them and raised an error, and the
runtime no longer started (as reported in #316).

### Decision

1. Every predicate the engine generates for a program has a name that starts
   with `$shum_`:

   | name | what it is |
   |---|---|
   | `$shum_disj_12` | a helper of a clause: its kind and a number |
   | `$shum_q_disj_3` | a helper of a query, a name the next query uses again |
   | `$shum_tbase$p`, `$shum_trec$p` | the base and the recursive clauses of the tabled `p` |
   | `$shum_snapshot$p` | the copy of the dynamic `p`'s snapshot that a module runs |

   In a module the name follows the module's: `m$$shum_disj_12`.
2. The engine tells a generated predicate by that prefix, and by nothing else.
   A name with a leading `$` and another prefix is the program's, compiled
   and loaded as any other.
3. The prefix is reserved by convention. Nothing refuses a program that
   defines a `$shum_...` predicate: it does so on purpose, and the engine may
   treat that predicate as one of its own.
4. The predicates the engine writes by hand keep their names: the primitives
   its helpers call (`'$findall_push'/0`, `'$bagof_next'/2`), the prelude's
   internal ones (`'$must_be'/3`). They are engine predicates of the table of
   point 1 of the decision above, not generated ones.

### Consequences

- A bundle built before this carries helpers under their old names, which the
  engine no longer takes for helpers: it is built again. The formats do not
  change.
- What hides internal predicates from the user (`listing/1`, the debugger,
  the error messages) goes on hiding every name with a leading `$`, the
  program's too.

### Tests

`GeneratedNamesTests`: the names the engine gives, alone and in a module, and
the names it does not take for its own (`$lgt_load_files`, `$disj_12`).
`LoadInAGoalRunningTests`, the cases `a_caller_named_with_a_dollar_...` and
`a_caller_named_as_a_helper_was_...`: a program's predicates with a leading
`$` run through a load in a goal. Red counter-proof: with the leading `$` as
the test, both raise the error of #316.

## Amendment (2026-12-07): a program under `arity_compat` keeps what it defines

### Context

A program written for Arity/Prolog32 was written for a system that has none
of the list library, none of the predicates ISO added later and none of the
prelude's helpers. It defines the ones it needs, some with the meaning the
engine gives the name and some with another. Its modules are files without
`:- module/2`: what a file declares `:- public` is one flat namespace for
the whole program, and the rest is the file's own.

Two rules stood in its way:

- Under `arity_compat` every clause whose head is a builtin written in C# was
  dropped, with a warning. The rule was made for the predicates of the C
  interface (point 2 below), whose sources are embedded C the engine does not
  compile, and it took every other builtin with them: a file's own
  predicate of such a name was dropped, and its calls ran the engine's.
- A public definition of a predicate the prelude defines loaded, linked, and
  stopped the first query: the functor was public in two modules.

### Decision

Under `arity_compat` the table of the decision's point 2 is not applied to
the program. What a module of the program defines is the program's:

1. **A predicate the module does not declare public is the module's own**,
   whatever the engine provides under that name: its clauses load, and the
   module's calls run them (ADR-008's order, local before builtin). Every
   other module, and the engine, keep the engine's. The exception is what
   the compiler lowers where it is written: the control constructs, and
   `call/N`, `\+/1`, `not/1`, `once/1`, `ignore/1`, `forall/2`, `findall/3,4`,
   `bagof/3`, `setof/3`, `aggregate_all/3` and `catch/3`. Clauses for one of
   those names would run for a meta-call alone, so they are dropped with
   the warning of point 4 and the module does not declare the name.

2. **The predicates of the C interface are the engine's**: `reftype_term/2,3`,
   `reftype_functor/4`, `fill_par/2`, `fill_reftype/3`, `fill_args/4`,
   `preftype/1`, `quote_str/2`, `make_c_string/4`, `make_prolog_string/2` and
   `make_prolog_string_c/2`. A program's clauses for them are dropped, as
   before.

3. **A public predicate the engine defines in Prolog is the program's**, for
   the whole program: every module's call of the name, and a meta-call of
   it, runs the program's definition, and `$prelude` no longer counts as a
   second module declaring it. A predicate declared `:- visible` as well,
   which is dynamic here, is the same.

   **The prelude goes on calling its own.** Its predicate of the name moves
   to the prelude's private name for it, as a module's local has one, and
   the prelude's predicates that call the bare name are linked to that one:
   a program with a `select/3` of its own still gets the permutations
   `permutation/2` always gave. What follows from the move:

   - the `meta_predicate` declaration the prelude made for the name
     describes the prelude's predicate: it no longer qualifies the
     arguments of a meta-call of the program's, and `predicate_property/2`
     does not report it for the program's predicate. A call a module
     compiles to a predicate the module itself defines, public or not,
     passes its closures as written: the clauses that receive them run in
     that module. A call from another module qualifies a closure local to
     its module, as before, which the program's predicate does not expect;
   - compiled code that comes with the prelude names its callees as they
     were when it was compiled. The replaced predicate's is not offered for
     the program's; and once a predicate the prelude itself calls has moved,
     none of the code that came with the prelude is used in that engine: the
     prelude promotes from its bytecode, as a program does;
   - an engine that had to consult its prelude from source, having no
     compiled one, has nothing to link again and is not covered.

4. **A public predicate that is a builtin written in C# stays the engine's**,
   and the program's clauses for it are dropped with the warning, as before.
   A call to a builtin is bound when its module is compiled, and a module is
   compiled without the others. What will decide it is the calling module's
   own declaration: a module that names the predicate in `:- extrn` says it
   is the program's, and its calls are then left for the link. Not built yet.

5. **The linker says which those are**, once per predicate: the predicate,
   and the module whose definition the program runs. A name the engine
   gains later, or a program gains later, shows there.

6. The introspection of point 4 holds: a replaced predicate reports as the
   program's, with the property `redefined`.

A program that defines a predicate exactly as the engine does is better off
without its definition, which its sources already exclude for the other
systems that provide it; this amendment is for the ones that differ.

The same holds for sources consulted under the flag. They load into one
module, `user`, so every definition is that module's own (point 1); a
`:- public` declaration there for a predicate of the prelude is point 3.

### Tests

- `ArityProgramDefinitionsTests`: a local definition of an engine builtin and
  of a library predicate runs in its module and nowhere else; a public
  definition of a prelude predicate runs for every module of the program, in
  a call and in a meta-call, in a bundle an engine loads and in one it starts
  from, with and without compiled code, and consulted; the prelude's
  predicate that calls the replaced one answers as before; the predicates of
  the C interface, a public builtin and what the compiler lowers keep the
  engine's; the linker's note.

## Amendment (2026-12-11): control constructs of the engine, and declarations

### Context

Arity/Prolog's `ifthen(C, T)` and `ifthenelse(C, T, E)` were predicates of
the prelude, `ifthen(P, Q) :- ( P -> Q ; true )` and `ifthenelse(P, Q, R)
:- ( P -> Q ; R )`. Called as predicates, a cut in Then or Else cut only
them: `t(X) :- m(X), ifthen(X >= 2, !)` gave every solution of `m/1`, where
Arity, as `( X >= 2 -> ! ; true )` does, stops at the first that reaches the
cut. In `findall/3` the goal of the call ran in the collect loop, and the
answer was wrong there too.

A clause for a predicate a source may not define was refused, and a
declaration of it was not. `:- dynamic atom_length/2.` or `:- multifile
call/1.` marked the predicate dynamic, and assert then added clauses to
it, in a consult, in a module and in a bundle, under `arity_compat` too.
`:- public length/2.` in a file without a module made the name public in
two modules, and every query after the load stopped on it. A goal the
compiler lowers that has no clauses of its own, as `not/1`, took an
`assertz/1` with no declaration at all, and `retract/1`, `retractall/1` and
`abolish/1` failed on it, and on `,/2` and `\+/1`, where a static
procedure raises the error.

### Decision

1. **`ifthen/2` and `ifthenelse/3` are control constructs**, as `( C -> T
   ; true )` and `( C -> T ; E )` are: a cut in Then or Else cuts the clause
   they are written in, and a cut in the condition stays in it. The
   compiler writes them as those where they are written, in every goal
   position (the goal of `findall/3`, `\+/1` and `once/1` among them). A
   goal built at run time goes with the call's cut barrier to
   `'$call_ifthen'/3` and `'$call_ifthenelse'/4`, as `;/2` goes to
   `'$call_disj'/3`, on Tier-0, in compiled code and in the wasm tier, which
   leaves such a goal to the host where it would jump to the prelude's
   predicate of the name. The prelude keeps its clauses for the names.
2. **No program or module defines them.** A clause for one is the error of
   point 2's first row, inside a module too; under `arity_compat`, where
   they are predicates of the dialect's base, it is dropped with the
   warning of point 4 of the amendment of 2026-12-07, as the other names
   the compiler lowers are. Their category stays engine:
   `predicate_property/2` does not report them `iso`.
3. **A declaration is part of a definition.** A `public`, `dynamic`,
   `visible` or `multifile` declaration is refused where a clause for the
   name is, by point 2's table, with the same report and the words
   "declaration ignored". Under `arity_compat` a declared name is never the
   module's own, so the rule of a public definition applies: a builtin
   written in C#, a predicate of the C interface and what the compiler
   lowers are refused with the warning of point 4 of that amendment, and a
   predicate of the prelude is the program's (its point 3). A refused
   declaration still marks the name declared: the module's clauses for it
   are not taken for its own. The rule holds in a consult, in a text
   `consult/1` loads into the database, and in `shumway-compile`, which
   knows the kinds without an engine: the connectives, the builtins written
   in C# and what the prelude documents. Of an object's clauses it drops
   only those of what no module defines; its other predicates are its
   module's own, as a named module's are in a consult.
4. **The database leaves alone what no program defines**: a control
   construct, an ISO builtin and a goal the compiler lowers, with or without
   clauses of its own. `assertz/1`, `asserta/1`, `retract/1`,
   `retractall/1` and `abolish/1` raise `permission_error(modify,
   static_procedure, PI)` for it.

### Tests

- `IfThenCutTests` (Embedding): a cut in Then or Else of each, in a clause,
  in the goal of a `findall/3`, in a goal built at run time, nested, in an
  asserted clause, in a module and in a bundle, one that starts from it
  with the prelude pruned among them, on Tier-0 and compiled, the prelude's
  helpers compiled too; a cut in the condition and a Then bound at run time
  stay where they are; a program's definition and a module's are not taken,
  under `arity_compat` too; a declaration of theirs is refused, once per
  name.
- `IfThenCutTests` (Wasm): a goal built at run time inside a module whose
  world has the prelude's predicates of the names.
- `Adr035ControlTransparencyTests`: the debugger steps through a goal built
  at run time onto its condition and its Then.
- `RedefinitionRulesTests`: a declaration of each kind in the global module
  is refused and assert adds nothing; a module declares engine and library
  predicates but not ISO ones; a bundle refuses the same declarations and
  the clauses of an ISO builtin; assert, retract, retractall and abolish
  refuse `not/1`, the control constructs and `\+/1` with the error.
- `ArityProgramDefinitionsTests`: a declaration of a builtin, of a lowered
  goal and of the C interface, consulted and compiled; a public builtin
  consulted.

