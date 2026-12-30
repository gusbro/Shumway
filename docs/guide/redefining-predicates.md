# Redefining predicates

A program can define a predicate with the same name and arity as one Shumway
provides. What is allowed depends on the kind of predicate and on whether the
clauses are in a module. Design: [ADR-059](../architecture/adr/059-what-a-program-may-redefine.md).

## Kinds of system predicates

| kind | examples | outside a module | inside a module |
|---|---|---|---|
| control construct | `,/2`, `;/2`, `->/2`, `*->/2`, `!/0`, `call/1`, `true/0`, `fail/0`, `catch/3`, `throw/1` | error | error |
| ISO builtin | `atom_length/2`, `write/1`, `functor/3`, `sort/2`, `assertz/1`, `call/2` to `call/8`, `phrase/3` | error | error |
| engine builtin | `format/2`, `between/3`, `succ/2`, `length/2`, `msort/2`, `nb_getval/2` | error | allowed |
| library predicate | `append/3`, `member/2`, `memberchk/2`, `reverse/2`, `nth0/3`, `maplist/3`, `foldl/4` | allowed, with a warning | allowed |

The ISO standard makes control constructs and ISO builtins static, so no
program can add clauses to them. The kind of each predicate is in the Kind
column of [predicates.md](predicates.md).

`ifthen/2` and `ifthenelse/3`, the if-then forms of Arity/Prolog, are engine
builtins that are control constructs too: `ifthen(C, T)` is `( C -> T ;
true )` and `ifthenelse(C, T, E)` is `( C -> T ; E )`, so a cut in Then or
Else cuts the clause they are written in, and a cut in the condition stays
in it. `t(X) :- m(X), ifthen(X >= 2, !).` gives the solutions of `m/1` up to
the first that is 2 or more. No program or module can define them, as for a
control construct, under `arity_compat` too.

## Outside a module

Predicates in a file without a `:- module` directive belong to the global
module. Redefining a library predicate there prints a warning:

```prolog
% lists.pl
member(X, [X|_]) :- !.
member(X, [_|T]) :- member(X, T).
```

```
?- [lists].
% member/2: the definition in lists.pl overrides the library predicate
```

Every call to `member/2` from the global module then runs these clauses.

A clause for any other kind of system predicate is an error. The clause is
dropped and the rest of the file loads:

```
error: no permission to modify static procedure (between)/3 - clause ignored
```

## Inside a module

A module can define its own engine builtins and library predicates, without a
warning. The definition applies to that module only; other modules keep the
system's.

```prolog
:- module(report, [show/1]).

format(Fmt, Args) :- ...          % report's own format/2

show(X) :- format("~w~n", [X]).   % calls report's format/2
```

## Libraries from other systems

A library loaded from a directory with a dialect prefix (`-L scryer:DIR`,
`-L swi:DIR`, `-L trealla:DIR`) may define control constructs or ISO builtins
of its own, as Scryer's `dcgs` does for `phrase/2` and `phrase/3`. Those
clauses are dropped without an error, and the library uses Shumway's
definitions. See [Loading third-party Prolog libraries](user-guide.md#loading-third-party-prolog-libraries).

## Library predicates keep the library's definitions

Library predicates call the library's versions of each other. With `member/2`
redefined as above, `nonmember/2`, which uses `member/2`, is unaffected.

## Programs under `arity_compat`

With the `arity_compat` flag on (a file compiled with `shumway-compile
--arity`, or consulted after `set_prolog_flag(arity_compat, true)`), the
table above is not applied to the program. What a file defines is the
program's:

- A predicate the file does not declare `:- public` is the file's own,
  whatever the engine provides under that name. The file's calls run the
  file's clauses; every other file, and the engine, keep the engine's
  predicate.
- A predicate declared `:- public` (or `:- visible`) that the engine's
  library defines in Prolog, such as `select/3` or `maplist/3`, is the
  program's in every file of the program, in a call and in a meta-call.
  The engine's own predicates go on calling the engine's: `permutation/2`
  gives the same answers whatever the program's `select/3` does.
  `shumway-link` prints a note for each such predicate.
- A public predicate with the name of a builtin, such as `append/3`, stays
  the engine's. The compiler drops the file's clauses and warns.
- So does a predicate the compiler expands where it is written (`call/N`,
  `not/1`, `once/1`, `ignore/1`, `forall/2`, `findall/3`, `bagof/3`,
  `setof/3`, `aggregate_all/3`, `catch/3`, `ifthen/2`, `ifthenelse/3`),
  with the same warning, and so do the predicates of the C interface (see
  [Generic term interop](generic-term-interop.md)).
- A `:- public`, `:- dynamic`, `:- visible` or `:- multifile` declaration
  of one of the predicates of the last two points is dropped, with the
  warning its clauses get, and `assertz/1` adds nothing to them.

A program that defines a predicate exactly as the engine does can leave its
definition out of the build.

The predicates of the dialect that mean something else outside it come from
`library(arity_compat)`, which a program under the flag imports without asking.
Its `string/1` is true of an atom, which is what `$text$` reads as there;
the engine's own, true of a list of characters or codes, is what every
other program calls. It also has the counters (`ctr_set/2`, `ctr_inc/2`,
`ctr_dec/2`, `ctr_is/2`), `chmod/2`, `read_line/2`, the database of the
dialect (`assert/2`, which adds a clause at a position, and `recorded/3` and
`recorded_tro/3`, which walk a dynamic predicate's clauses too and give
references that `replace/2` and `erase/1` take), and its text, hash table
and file builtins (`concat/3`, `int_text/2`, `substring/4`, `recordh/3`,
`create/2` and the rest). Its `time/1` gives the time of day, as the
dialect's does; the engine's `time/1`, which times a goal, is `time_goal/1`
there. Its `statistics/2` takes the dialect's keys too, and its `shell/1`
succeeds whatever the exit code of the command. See the
[predicate reference](predicates.md#arity-compatibility).

A program that defines one of those names public or dynamic runs its own
definition, in every module and at the top level, and the linker notes it.

What `consult/1` and `reconsult/1` load while the program runs goes into the
database, as Arity's interpreter keeps it. A predicate the text defines that
nothing else defines is dynamic: `assert/1`, `retract/1` and `abolish/1` work
on it, and after an `abolish/1` the next consult brings it back dynamic. A
name the engine or the program already defines keeps what it is. The program
the host loads (`ConsultFile`, `ConsultString`, a bundle) is the compiled
program, and stays static. The clauses of a predicate need not be together
in the text: all of them load, in the order of the text, with no error and
no warning.

A call to a dynamic predicate sees each clause as it is when the call reaches
it, as in Arity's interpreter. The user guide has the rule and examples:
[A dynamic predicate that changes while a call runs](user-guide.md#a-dynamic-predicate-that-changes-while-a-call-runs).

Arithmetic that cannot be evaluated answers the atom `err`, as in Arity: an
expression that is not ground, a name that is not an evaluable function, a
division by zero, an overflow, or an argument outside the domain of its
function. `X is foo + 1` binds `X` to `err`, arithmetic on `err` gives `err`,
and every comparison with it fails, so `1 < foo` and `1 > foo` both fail.
Nothing is raised for a `catch/3` to see. This holds in every predicate that
runs while the flag is on, those of the engine's libraries too, and `tab/1`
fails on a count that is not a number. Running out of memory still raises.
The flag `arithmetic_errors`, which exists only while `arity_compat` is on,
decides it: `err`, the default, or `error`, which keeps the standard's
errors. Turning `arity_compat` on sets it back to `err`.

Three names of arithmetic mean what they mean in Arity: `mod` is the
remainder of the division that truncates (`-7 mod 2` is `-1`), `log/1` is the
logarithm in base 10, and `ln/1` is the natural logarithm. This holds in the
program's own clauses. The engine's libraries, and a module that starts with
`:- module/2`, keep the standard's meanings.

A result of `is/2` that is a whole number is an integer, whatever computed
it: `X is 12 / 2` gives `6`, and `X is sqrt(16)` gives `4`. So the quotient
of an exact division can go on as a position, a count or an argument number.
This holds for a whole number that fits in 32 bits; a fraction stays a float,
and so does a float written in the text, such as `3.0`.

The standard order compares numbers by their value: `sort([3.5, 2, 10, 0.5], L)`
gives `[0.5, 2, 3.5, 10]`. Without the flag every float comes before every
integer.

`get0/1,2`, `get/1,2` and `skip/1,2` fail at the end of the input, so a loop
that reads characters until one of them fails ends with the file. The
standard's `get_code/2` and `get_char/2` give the end of file as they always
do.

A backslash is a character like any other in a quoted atom, in `$...$` and
in a double-quoted string: `"C:\dir\new.txt"` is that path, with one
backslash at each place.

A text is read with the operators of the dialect. The ones that matter in
practice:

| Operators | Under the flag | Standard |
|---|---|---|
| `/\`, `\/`, `and`, `or` | 655 to 675, looser than `+` and the comparisons | 500 |
| `<<`, `>>` | 550, looser than `+` | 400 |
| `<`, `>`, `=<`, `>=` | 600 | 700 |
| `=:=`, `=\=` | 650 | 700 |
| `->` | 800, tighter than a comma | 1050 |
| prefix `-`, `+` | 500 | 200 |
| `\+`, `not` | 900 | 200, and `not` is no operator |

So `X is A /\ 3 + 1` computes `A /\ (3 + 1)`, a goal `(A /\ 16) =:= 0`
needs its parentheses, `p, q -> r` is `p, (q -> r)`, and `- A mod 2` is
`-(A mod 2)`. `current_op/3` lists the whole table. Terms written with
`writeq/1` read back as they were.

`case([C1 -> A1, C2 -> A2 | Default])` runs the action of the first
condition that holds, and `Default` when none does; without a default it
succeeds. It commits to the condition it took, as `ifthenelse/3` does.

When a compiled program is linked, a predicate called inside
`ifthenelse/3`, `ifthen/2`, `not/1`, `\+`, a snip or `case/1` has to exist,
as one called in the body itself: defined in some module, declared with
`:- extrn name/N:interp.`, or asserted somewhere in the program. Otherwise
`shumway-link` stops with an error that names it and the predicate that
calls it. A predicate that is only given as a goal to `findall/3`,
`bagof/3`, `setof/3` or `call/N`, and that nothing defines, declares or
asserts, is linked with no clauses, and the linker warns: it may be a name
written wrong.

A condition of `:- if` or `:- elif` that is none of the forms the reader
knows is false, with no message, as in Arity's compiler: `:- if(debug > 0).`
with no `define` of `debug` leaves its text out, and `:- if(not(...))` of
such a condition keeps it.

A key of the recorded database is its name and arity. `recordz(cust(1), a, _)`
and `recordz(cust(2), b, _)` go to the same chain, `recorded(cust(_), X, _)`
gives both, and `eraseall(cust(_))` empties it. A loop that reads a record
and records another under the same key goes on to the one it added.

## Introspection after a redefinition

| query | result |
|---|---|
| `listing(member/2)` | the program's clauses |
| `predicate_property(member(_, _), P)` | `static`, `defined`, `number_of_clauses(N)`, `file(F)` and `redefined`; not `built_in` |
| `current_predicate(member/2)` | succeeds |
| `clause(member(X, L), Body)` | as for any static predicate of the program |

## Declarations

A `:- dynamic`, `:- multifile` or `:- public` declaration is part of a
definition. For a predicate the file could not define, it is reported and
ignored, with the error or warning a clause for it would get, and the rest
of the file loads. `:- dynamic between/3.` in a file without a module:

```
error: no permission to modify static procedure (between)/3 - declaration ignored
```

`shumway-compile` applies the same rules.

## Run-time changes

`assertz/1`, `asserta/1`, `retract/1`, `retractall/1` and `abolish/1` raise
`permission_error(modify, static_procedure, PI)` for every system predicate,
whatever its kind. That includes the control constructs and a predicate the
compiler expands where it is written, such as `not/1`, which have no clauses
of their own.

## Names the engine generates

The compiler makes predicates of its own for a program, for instance one for
each disjunction of a clause body. Their names start with `$shum_`
(`$shum_disj_12`). Nothing stops a program from defining a predicate with
that prefix, but the engine may treat it as one it generated, so leave the
prefix to the engine. A name with a leading `$` and any other prefix is the
program's own, as in any Prolog system.
