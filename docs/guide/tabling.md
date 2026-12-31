# Tabling

A tabled predicate remembers its answers. The first call to it with a given
shape computes them, and later calls read them. A tabled predicate may call
itself in any position: a left recursion that would loop forever ends.

```prolog
:- table path/2.

edge(rome, paris).  edge(paris, oslo).  edge(oslo, rome).

path(X, Y) :- path(X, Z), edge(Z, Y).
path(X, Y) :- edge(X, Y).
```

```
?- findall(Y, path(rome, Y), L).
L = [paris, oslo, rome].
```

`:- table Name/Arity` takes one predicate, a list or a comma-separated
sequence. Write the clauses as you would without the directive: a cut, a
grammar rule and a single-sided rule (`=>`) mean what they mean in any
predicate.

## What a call sees

A call from outside a recursion always sees every answer, wherever the call
is written: in a clause, in a helper predicate, inside `findall/3`, or under
`call/N`. Each distinct call, up to the names of its variables, has its own
table. Each answer is given once.

## Cuts

A cut after a tabled call is the usual cut when the table is finished. While
a recursion is still being evaluated its tables are not finished, and a cut
that would drop the rest of the answers of one is an error:

```prolog
:- table n/1.
n(X) :- n(Y), !, X is Y + 1, X < 3.
n(0).
```

```
?- n(X).
% error: permission_error(cut, incomplete_table, n/1)
```

`once/1` and `->` cut the same way and raise the same error.

## Negation

`\+ Goal` over tables that are finished is the usual negation. That covers
every program where no predicate depends on its own negation.

When a predicate does depend on its own negation, the engine gives each
answer its well-founded value: true, false or undefined.

```prolog
:- table win/1.
move(a, b).  move(b, a).  move(c, d).
win(X) :- move(X, Y), \+ win(Y).
```

```
?- well_founded(win(c), S).
S = true.
?- well_founded(win(a), S).
S = undefined.
?- win(a).
false.
```

A call gives the true answers only. `well_founded/2` tells the three values
apart.

For this the engine has to know the negation is over a tabled goal. It knows
when the goal written under `\+`, `not/1` or `forall/2` names a tabled
predicate declared in the same file or in a file loaded before. In any other
place write `tnot/1`:

```prolog
unless(Goal) :- tnot(Goal).
```

`tnot(Goal)` is `\+ Goal` for any goal. A `\+` the engine could not tell
apart, inside a recursion through it, raises
`permission_error(cut, incomplete_table, Name/Arity)`. It never gives a wrong
answer. The cases are a negation in a predicate loaded before the table was
declared, a negation of a goal built as the program runs, and `\+` inside the
body of a grammar rule outside `{}`.

## Aggregates

`findall/3`, `bagof/3`, `setof/3` and `aggregate_all/3` over finished tables
work as usual. An aggregate over a table that depends on the aggregate has
no answer, and raises
`permission_error(aggregate, incomplete_table, Evaluated-Read)`, naming the
two predicates. An aggregate over answers that turn out undefined raises
`permission_error(aggregate, undefined_table, Evaluated-Read)`.

## Constraints

An answer whose variables are constrained keeps its constraints. They are
put back when the answer is read.

```prolog
:- use_module(library(clpfd)).
:- table small/1.
small(X) :- X #> 3, X #< 7.
```

```
?- small(X), X = 9.
false.
?- small(X), label([X]).
X = 4 ;
X = 5 ;
X = 6.
```

A table is the same whoever fills it. Constraints the caller has on its
variables act as it reads each answer, and do not change what the table
holds.

## When the program changes

A table is emptied when a dynamic predicate that its clauses can reach
changes, by `assertz/1`, `asserta/1`, `retract/1`, `retractall/1` or
`abolish/1`. The engine reads what a tabled predicate reaches off the text of
the program: the predicates named in its clauses and in the clauses of what
they call. The next call computes the table again.

```prolog
:- dynamic edge/2.
:- table path/2.
```

```
?- assertz(edge(oslo, cairo)), findall(Y, path(rome, Y), L).
L = [paris, oslo, rome, cairo].
```

Loading or reloading a file empties every table.

A tabled predicate can be dynamic itself. Declare both, in either order.
`assertz/1`, `asserta/1`, `retract/1`, `retractall/1`, `abolish/1`,
`clause/2` and `listing/1` work on it as on any dynamic predicate, and each
change empties its tables.

```prolog
:- dynamic reach/2.
:- table reach/2.
reach(X, Y) :- reach(X, Z), link(Z, Y).
reach(X, Y) :- link(X, Y).
link(rome, paris).
link(paris, oslo).
```

```
?- findall(Y, reach(rome, Y), L).
L = [paris, oslo].
?- assertz(reach(rome, cairo)), findall(Y, reach(rome, Y), L).
L = [paris, cairo, oslo].
```

`abolish/1` removes its clauses. The predicate stays dynamic and tabled.

A multifile predicate is tabled the same way. When its files are compiled
apart with `shumway-compile`, each file that gives it clauses declares both
`:- multifile` and `:- table`.

A goal built as the program runs is not seen. If a table depends on a
dynamic predicate only through such a goal, empty it yourself:

- `abolish_all_tables` empties every table.
- `abolish_table(Name/Arity)` empties the tables of one predicate.

## Limits

- Tables with modes (`min`, `max`, lattices) are not supported.
- A recursion of N levels with no loop uses N frames of the stack, as the
  same predicate without a table does.
- A query that a foreign predicate starts while a table is being evaluated
  cannot read that table. It gets
  `permission_error(access, incomplete_table, Name/Arity)`.
