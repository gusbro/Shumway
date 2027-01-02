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
`writeq/1` read back as they were, but for one: a minus sign applied to a
number, `-(1)`, is written `- 1`, which is read as the number `-1`, as in
Arity.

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

A cut written inside a snip, in the condition of `ifthenelse/3` or
`ifthen/2`, or inside `not/1` or `\+`, cuts the clause it is written in: the
other clauses of the predicate are not tried, and a goal that fails after it
fails the predicate. Inside `call/1`, `findall/3` and `bagof/3` a cut is
local to that goal, and so is a cut a variable holds (`G = !, G`). A module
that starts with `:- module/2` keeps the standard's cut, which is local in
all of these.

Arithmetic reads these as Arity does:

- `round(X, N)` rounds X to N decimals, a half to the even digit:
  `round(2.5, 0)` is `2` and `round(1234.5, -2)` is `1200`.
- `min` and `max` take any number of arguments.
- `ifthenelse(C, A, B)` is A when C is not zero and B when it is. Only the
  one it gives is evaluated.
- `not(X)` is 1 when X is zero and 0 otherwise. `and` and `or` give 1 or 0.
  `\+/` is the exclusive or of the bits.
- A list of one element, or a string of one character, is the value of that
  element: `X is "a"` gives `97`.
- `2 ^ (-1)` is `0.5`. `0 ^ 0` answers `err`.
- `//`, `/\`, `\/`, `\+/`, `<<` and `>>` take the whole part of a float.
  `mod` takes floats: `7.5 mod 2` is `1.5`.
- A shift works on 32 bits: `1 << 31` is `-2147483648` and `1 << 32` is `1`.
- A comparison used as a function gives 1 or 0, and its two sides are
  compared the other way round: `X is 1 < 2` gives `0`.
- `random` is a float between 0 and 1.

An integer past 32 bits stays an integer here. In Arity it becomes a float.

A float is written with 11 digits, with no zeros at the end: `0.1 + 0.2`
writes `0.3` and `1 / 3` writes `0.33333333333`. From `1.0E12` up, and below
`0.000000000001`, it is written with an exponent, as `1.5E20`.

`write/1`, `writeq/1`, `print/1`, `display/1`, `string_term/2` and
`string_termq/2` lay a term out as Arity does:

- An infix operator has a space on each side, the comma too: `a = b`,
  `foo / 2`, `a :- b , c`. A prefix operator has a space after it: `- a`.
- The arguments of a term have no space after the comma: `f(a + b,c)`.
- `writeq/1` puts a space inside the brackets of a list: `[ a,b ]`. `write/1`
  does not.
- `display/1` quotes atoms as `writeq/1` does: `'+'(a,b)`.
- `'$VAR'(1)` is written as it is. `write/1` does not turn it into a
  variable name.

`write_canonical/1` and `write_term/2` keep the standard layout.

`listing/1` writes the clauses and nothing else: no `:- dynamic` line before
them, and no message for a predicate that does not exist. Inside `tell/1`
such a message would go to the file.

A file is read and written one byte a character (ISO-8859-1), so an accented
letter of a DOS or Windows source is one character, and `put(233)` writes
one byte. This is the default of source files and of the files the program
opens. `shumway-compile --encoding`, a `:- encoding/1` directive and
`set_prolog_flag(encoding, utf8)` choose another one.

A term that `read/1` or `read/2` cannot read does not stop the program.
With `syntaxerrors` on, the read writes `syntax error:` and what is wrong on
the error output, passes over that term and reads the next one. With
`syntaxerrors` off, the read of that term fails and the next read goes on
after it. `string_term/2` and `string_termq/2` fail for a text that is no
term and write nothing, and give `end_of_file` for an empty text.

`get/1` and `get/2` give the next printing character: a space, a control
character and a delete (127) are passed over.

The handles 0 and 1 are the input and the output of the moment. After
`see(File)`, `read_line(0, L)` reads a line of the file, and after
`tell(File)`, `write(1, X)` writes to it.

`int_text/2` relates an integer and its text. The text may have spaces
around the number. Any other text fails, a float too. `float_text/3` writes
a number as its format says: `general` (`3` is `'3.0'`), `fixed(N)` with N
decimals, a half rounded to the even digit, or `scientific(N)` with N
digits (`'1.23E3'`). It fails for any other format. When the text is given,
both read it and compare it with the number by value, so
`int_text(12, '012')` holds. `name/2` gives a number only for a text that
is an integer: `name(X, "1.5")` gives the atom `'1.5'`.

`:- define` has these forms:

| Directive | What it does |
|---|---|
| `:- define(lim = 7).` | `lim` is replaced by `7` |
| `:- define(double(X) = X * 2).` | `double(4)` is replaced by `4 * 2` |
| `:- define(half(X) is X / 2).` | `half(4)` is replaced by `2`, computed when the file is read |
| `:- define(debug).` | `debug` is defined, for `:- if(defined(debug))`, and stands for `1` |
| `:- define ptF/ptN =.. point(ptX, ptY).` | `ptF` is `point`, `ptN` is `2`, `ptX` is `1` and `ptY` is `2` |

A macro with arguments matches by unification. What a macro gives is looked
at again, so a macro can use another one, defined before or after it. A
second `define` of the same name and number of arguments replaces the first.
A macro that gives itself back is an error of the clause that uses it. A
`define(Term is Expression)` that cannot be computed gives `err`.

These forms of Arity's compiler are taken too:

- `:- extrn (p/1, q/2):interp.` declares each predicate of the list.
- `:- visible all.` and `:- visible arity_builtins.` need nothing here:
  `call/1` reaches every predicate.
- A line `#prolog` ends a `:- c.` section, as `:- prolog.` does. The
  compiler warns about a section that reaches the end of the file, since
  everything after `:- c.` is then read as C.
- `:- arith(long).` and `:- arith(short).` are refused with an error. Under
  them `/` of two integers gives an integer in Arity, and the program would
  compute other numbers here.

One thing is not as in Arity. There a compiled predicate and the clauses
asserted under its name are two predicates: a call written in the module
runs the compiled one, `assertz/1`, `retract/1` and `clause/2` work on the
other, and `call/1` and `findall/3` reach the compiled one only when it is
declared `:- visible`. Here:

- A predicate declared `:- visible` is one predicate. A call, `call/1`,
  `findall/3` and `clause/2` see the clauses of the text and the ones added
  later, and `retract/1` can remove a clause of the text.
- A predicate of a file with no declaration keeps its compiled clauses apart
  from the ones asserted under its name for a call written in the file, as
  in Arity. But `call/1` and `findall/3` in that file run the file's
  compiled predicate, with or without `:- visible`.

So a program that has compiled clauses and asserted clauses under one name
gets other answers here.

The library of the mode also defines these predicates of Arity
([predicates.md](predicates.md) has each one):

- Terms: `arg0/3`, `argrep/4`, `term_concat/3`, `eq/2`, `compare/4`,
  `varnames/1`.
- Bits of a 32-bit integer: `bit_count/2`, `bit_lit/2`, `bit_unlit/2`,
  `get_bit/3`, `set_bit/5`, `set_bits/4`.
- The recorded database by position and by reference: `recorded/4`,
  `nth_ref/3`, `mth_ref/3`, `recorded_nth/4`, `recorded_ref/4`,
  `recorded_terms/3`, `sortkey/1`. Hash tables: `defineh/2`, `removeh/3`.
- Files: `seek/4`, `see_h/1`, `tell_h/1`, `stdin/2`, `stdout/2`,
  `stdinout/3`, `p_open/3`, `read_string/2,3`, and the predicates that read
  and write bytes, words, doubles and text fields (`read_int8/2`,
  `write_int16/2`, `read_float/2`, `write_ascib/2`, `read_asciz_field/3` and
  the rest of that family).
- The system: `date_day/2`, `pfname/5`, `getEnvVar/2`, `command_string/1`,
  `disk/1`, `reset_op/0`, `system/1`.

Three of them differ from Arity on purpose. `pfname/5` takes `/` as a
separator too. `write_float/2` writes an integer as a double, where Arity
fails. `recorded/4` and `recorded_ref/4` go backwards when their direction is
0, as Arity's help says; Arity itself stops with an error there.

A file the program opens with `see/1` or with `open(Handle, File, Access)` is
read as its bytes: a byte order mark at its start is data.

These are not defined, and a call to one fails: the predicates for windows,
dialogs, the keyboard and the mouse, B-trees and DLLs, and `key/2`,
`data_world/2`, `system/3`, `sysflag/3`, `searchPath/4`, `p_open/4`,
`shell/0` and `flush/0`. In a compiled program `shumway-link` stops at a
call to one of them.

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
