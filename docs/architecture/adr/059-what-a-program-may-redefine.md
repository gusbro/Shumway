# ADR-059: What a Program May Redefine

## Status

Accepted (2026-09-28). Amends [ADR-008](008-module-visibility.md) (a module may
no longer shadow an ISO builtin) and replaces the rule in
`ConsultPipeline.IsProtectedHead`.

Amended 2026-12-04: the predicates the engine generates for a program are
named `$shum_...`. Amended 2026-12, for Arity compatibility: a program under
`arity_compat` keeps what it defines, `ifthen/2` and `ifthenelse/3` are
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

## Amendment (2026-12): Arity compatibility, what a program defines

### A program under `arity_compat` keeps what it defines

A program written for Arity/Prolog32 defines the list predicates and the
helpers it needs, some with the meaning the engine gives the name and some
with another. Its modules are files without `:- module/2`: what a file
declares `:- public` is one flat namespace for the whole program, and the
rest is the file's own. Under `arity_compat` the table of point 2 is not
applied to the program:

1. **A predicate the module does not declare public is the module's own**,
   whatever the engine provides under that name (ADR-008's order, local
   before builtin). Every other module, and the engine, keep the engine's.
   It is also apart from the database predicate of the same name and arity:
   the rest of the program asserts to that one, retracts from it and
   abolishes it, and the module's calls go on running the module's own. This
   holds for a linked program, whose modules run from bytecode under their
   own names. A module loaded from source is still as ADR-056 has it: a
   global dynamic of the name would take its private over, so the database
   refuses the name.
   An ISO name is no exception: a closure that names one, handed to a
   meta-predicate of another module, takes the module that wrote it
   (ADR-056).
2. **A public predicate the engine defines in Prolog is the program's**, for
   the whole program, in a call and in a meta-call. One declared
   `:- visible`, which is dynamic here, is the same. The prelude goes on
   calling its own: its predicate moves to the prelude's private name and
   the prelude's callers are linked to that one.
   - The prelude's declaration is not a second owner of the name: the load
     is not refused, as it is when two modules of the program declare it.
   - The `meta_predicate` declaration the prelude made for the name
     describes the prelude's predicate, not the program's.
   - Compiled code that came with the prelude is not offered for the
     program's predicate. Once a predicate the prelude itself calls has
     moved, the prelude promotes from its bytecode in that engine.
   - An engine that consulted its prelude from source is not covered.
3. **What stays the engine's**, the program's clauses dropped with a
   warning:
   - what the compiler lowers where it is written: the control constructs,
     `call/N`, `\+/1`, `not/1`, `once/1`, `ignore/1`, `forall/2`,
     `findall/3,4`, `bagof/3`, `setof/3`, `aggregate_all/3`, `catch/3`,
     `ifthen/2` and `ifthenelse/3`;
   - the predicates of the C interface: `reftype_term/2,3`,
     `reftype_functor/4`, `fill_par/2`, `fill_reftype/3`, `fill_args/4`,
     `preftype/1`, `quote_str/2`, `make_c_string/4`, `make_prolog_string/2`
     and `make_prolog_string_c/2`;
   - a public predicate that is a builtin written in C#: a call to a builtin
     is bound when its module is compiled, and a module is compiled without
     the others.
4. **The linker says which definition runs**, once per predicate. A replaced
   predicate reports as the program's, with the property `redefined`.

Sources consulted under the flag load into one module, `user`: every
definition is that module's own (point 1), and a `:- public` declaration
there for a predicate of the prelude is point 2.

### `ifthen/2` and `ifthenelse/3` are control constructs

They behave as `( C -> T ; true )` and `( C -> T ; E )`: a cut in Then or
Else cuts the clause they are written in, and a cut in the condition stays
in it. The compiler writes them as those in every goal position. A goal
built at run time goes with the call's cut barrier to `'$call_ifthen'/3` and
`'$call_ifthenelse'/4`, as `;/2` goes to `'$call_disj'/3`, on Tier-0, in
compiled code and in the wasm tier.

No program or module defines them: a clause for one is the error of point
2's first row, and under `arity_compat` it is dropped with the warning.
Their category stays engine.

### A declaration is part of a definition

A `public`, `dynamic`, `visible` or `multifile` declaration is refused where
a clause for the name is, by point 2's table, with the same report and the
words "declaration ignored". The rule holds in a consult, in a text
`consult/1` loads into the database, and in `shumway-compile`, which knows
the kinds without an engine.

Under `arity_compat` a declared name is never the module's own, so it
follows the rules of a public definition above. A refused declaration still
marks the name declared: the module's clauses for it are not taken for its
own.

### The database leaves alone what no program defines

For a control construct, an ISO builtin and a goal the compiler lowers, with
or without clauses of its own, `assertz/1`, `asserta/1`, `retract/1`,
`retractall/1` and `abolish/1` raise `permission_error(modify,
static_procedure, PI)`.

Tests: `ArityProgramDefinitionsTests`, `ArityOwnClosuresTests`,
`ArityLocalAndDatabaseNameTests`,
`IfThenCutTests` (Embedding and Wasm), `Adr035ControlTransparencyTests`,
`RedefinitionRulesTests`.
