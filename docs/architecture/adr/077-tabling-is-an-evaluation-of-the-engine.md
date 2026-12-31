# ADR-077: Tabling Is an Evaluation of the Engine

## Status

Accepted (2026-12-30), with the five questions the proposal left open
decided the same day; not implemented yet. It replaces the
consult-time transform and the prelude driver of phase 7, which had no ADR.
It adds no cell tag, no opcode and no change to the choice point model.

## Context

`:- table p/N` is handled today by a transform of the source and a driver
written in the prelude:

- The clauses of `p/N` are split by their text. A clause with no tabled goal
  in its body goes to one helper predicate, a clause with tabled goals to
  another, where one tabled goal is replaced by a read of the answers that
  are new since the last round.
- The driver keeps subgoals, answers and deltas as dynamic facts and runs
  rounds over every subgoal of every table until a round adds nothing.
- "A fixpoint is running" and "this program has negation" are dynamic facts
  too.
- `\+ G` with a tabled name anywhere in `G` is rewritten, and a program with
  such a goal is evaluated by an alternating fixpoint that empties every
  table at each step.

Checked against an evaluator that computes the answers from the rules as
data, this gives the right answers for the programs it was built for:
definite programs and stratified negation where every tabled call is a goal
written in a clause of the same file. Outside that, the design itself is the
limit:

1. Completeness depends on the text of a clause. A tabled call reached
   through a helper predicate, `findall/3` or `call/N` reads a table that is
   not finished: answers are missing, and under negation wrong.
2. No subgoal is ever marked complete. A call to a finished table starts a
   round over every subgoal of every table, and the first evaluation of a
   recursion of N levels costs between N squared and N cubed.
3. The state is in the database. An error or a time limit inside a tabled
   predicate leaves the flags up, and every later tabled call answers from
   incomplete tables until `abolish_all_tables/0`.
4. The tabled predicate and its two helpers are made public so that their
   names can be kept as data. Two modules with a private tabled predicate
   of the same name make every later query fail (ADR-056 says a private
   predicate stays private).
5. The split of the clauses breaks a cut: a cut in a clause does not stop
   the clauses below it.
6. A grammar rule, a `=>` rule, a multifile and a dynamic predicate are not
   seen by the transform: the directive has no effect and says nothing.
7. A call with a constrained variable fills the table under the constraint,
   and the next call without it reads that table. An answer loses the
   constraints on its variables.
8. `\+` over anything but one plain tabled call always succeeds.

Each can be patched. Together they say that tabling cannot be a property of
the text of the clauses: it has to be a property of the evaluation.

## Decision

### 1. A tabled predicate keeps its clauses

The clauses of a tabled predicate are compiled as they are written, all
together, under a name of the predicate's own module (a generated name,
ADR-059). The predicate itself is one clause that hands the call to the
evaluation. Which clauses are the predicate's is decided by the head they
define, after a grammar rule and a `=>` rule are translated, so both are
tabled as any other clause, and `:- table Name//Arity` is read.

Nothing is made public. The table of a private predicate is keyed by the
predicate, which is the module's own.

The clause that hands the call to the evaluation is there from the
declaration, whichever text gives the predicate its clauses: a later text of
the module, or another source that writes them with the module in the head
(ADR-055). Those clauses take the generated name too. A tabled predicate
with no clause is unknown, and the error names the predicate.

A multifile predicate is tabled, and so is a dynamic one. Its clauses are a
dynamic predicate under the generated name, and its own name is still the
one clause that hands the call to the evaluation. A database builtin given
the predicate's name works on the generated one: `assertz/1`, `asserta/1`,
`retract/1`, `retractall/1`, `abolish/1`, `clause/2`, `clause/3`,
`predicate_property/2` and `listing/1`. A clause read back has the
predicate's name in its head, and `current_predicate/1` does not list the
generated name. `abolish/1` removes the clauses and the predicate stays
dynamic and tabled. The two declarations may come in either order, and in
different texts: the clauses the predicate has when the second one is read
move to the generated name. Section 8 says what happens to its tables when
its clauses change.

### 2. The table space is the engine's

Each engine has a table space, in C#, in place of the dynamic facts:

- A subgoal is a tabled predicate and a variant of a call. It is found by a
  hash of the call's image (ADR-063), with variables numbered by first
  occurrence.
- Its answers are images in a list that only grows, with a set for the test
  of a duplicate (a variant of an answer already there).
- Its state is one of new, evaluating, or complete.

The table space lives as long as the engine. `abolish_all_tables/0` empties
it, `abolish_table/1` removes the subgoals of one predicate and nothing
else.

### 3. Evaluation is linear

A call to a tabled predicate does one of three things.

- The subgoal is complete: the call reads its answers, with a cursor over
  the list. No clause runs. This is the only cost of a call to a finished
  table.
- The subgoal is new: the call is its generator. It runs the predicate's
  clauses on a copy of the call to exhaustion, adding each solution that is
  no variant of an answer already there. This is a round.
- The subgoal is being evaluated, by a generator below on the stack or
  earlier in this round: the call is a consumer. It reads the answers the
  list has, including those added while it reads, and then fails. The
  generator of the subgoal now depends on itself, and so does every
  generator between the two.

Subgoals that depend on each other are a component, and the oldest of them
is its leader. When the generator of a leader ends a round in which any
subgoal of its component gained an answer, it runs another round. When a
round adds nothing, every subgoal of the component is complete. A generator
that is no leader ends its round and stays incomplete: the next round of its
leader runs its clauses again, once.

A generator gives its answers to its caller only when the round is over, and
a leader only when its component is complete. So a caller outside a
component never sees a table that is not finished, wherever the call is
written: in a clause, in a helper, inside `findall/3`, under `call/N`.

No stack is frozen and no goal is suspended: every step is a call, a
failure or a builtin with a choice point. That is why this evaluation and
not one that suspends consumers (see Alternatives).

### 4. A cut

The clauses of a tabled predicate run as the clauses of any predicate, so a
cut in one of them stops the clauses below it for that call.

A cut after a tabled call is the cut of Prolog when the call was to a
complete table, or was the generator of a leader, which has all its answers
before it gives the first. A cut that removes a read of a table that is not
complete, by `!`, `once/1` or `->`, raises
`permission_error(cut, incomplete_table, Name/Arity)`: the answers the cut
drops are answers the round still has to read. The reference systems raise
the same error for `!`. Inside an evaluation the same holds for a read of a
table that depends on the pass and of one with undefined answers
(section 5): what the cut would decide is not decided yet.

### 5. Negation

`\+ G` over tables that are complete is the negation of Prolog. A tabled
call inside `G` that does not depend on the table being evaluated is complete
before it answers, wherever the call is written. This is stratified
negation, and it needs nothing.

A negation whose goal depends on a table being evaluated has to be one the
evaluation knows it is under. That is a marked negation:

- `tnot(G)`, a predicate, for any goal `G`;
- `\+ G`, `not(G)` and `forall(C, A)` written in a clause, when the goal
  names a tabled predicate the compiler knows at that point: one the text
  declares, or one a text loaded before it declared. They are compiled as
  `tnot/1`, and `forall(C, A)` as `tnot((C, tnot(A)))`. Only goal positions
  are read: a term that is data stays as written.

The evaluation runs in passes. A generator runs in a pass, and a tabled call
under `d` marked negations of a generator of pass `j` is of pass `j - d`. So
a marked negation reads the table of the pass before, which is complete, and
never a table that is still growing.

- The first evaluation is pass 0. A subgoal of the recursion that is called
  in a pass before it has no answer in an odd pass, and stands for every
  answer in an even one: the negation that holds that call fails.
- A component that read no table of another pass is the same in every pass.
  Its tables are final when its leader ends. A program with no recursion
  through negation never runs a second pass.
- The generator at the bottom of an evaluation that ends depending on the
  pass runs the passes 1, 2, and so on. It stops when the tables of a pass
  hold the answers of the pass two before, for as many passes in a row as
  the deepest negation read. The odd pass of the last two is what is true.
  What the even one adds is undefined.
- A call gives the true answers. `well_founded/2` says which of the three a
  goal is.

A negation that is not marked is the negation of Prolog. When its goal reads
a table that is being evaluated, or one that depends on the pass, and has an
answer, its cut removes that read: that is the error of section 4. It gives
no wrong answer. When its goal has no answer yet, it succeeds, and a later
round or pass that finds an answer raises the error then. The error says
what to write: `tnot/1`. A negation in a predicate compiled before the table
was declared, and one built as the program runs with `\+`, are the cases.

`findall/3`, `bagof/3`, `setof/3` and `aggregate_all/3` over tables that are
complete need nothing. One of them between a table being evaluated and a
call of its subgoal is a loop through an aggregate, which has no
well-founded answer: it raises
`permission_error(aggregate, incomplete_table, Evaluated-Read)`, with the
two predicates as `Name/Arity`. An aggregate over answers that turn out
undefined raises `permission_error(aggregate, undefined_table,
Evaluated-Read)`.

### 6. Constraints

A call is tabled without its constraints. The generator runs on a copy with
plain variables, and the caller's own goal is unified with each answer as it
is read, which is where its constraints act. A table is the same whoever
filled it.

An answer whose variables are constrained is stored with its constraints as
goals (`copy_term/3`), which are called when the answer is read, as the
reference systems keep the attributes of an answer. Two answers that mean
the same and are written differently are two answers: nothing false is
answered, and a program whose constraints grow without end may not end.

### 7. When an evaluation is left

A generator that is left before its round ends, by an error, a time limit
or its query being abandoned, removes the subgoals that were not complete
when it started and that it or the generators above it created. Complete
tables stay. Nothing is kept in the database, so there is no flag to be
left up.

`abolish_all_tables/0` and `abolish_table/1` called while a table they would
remove is being evaluated raise a permission error.

### 8. Clauses that change

A table is emptied when clauses it was computed from change. No declaration
is asked for.

- When a file is loaded, each tabled predicate gets the list of the dynamic
  predicates its clauses can reach through the text of the program: its own
  clauses when it is dynamic itself, and those called from its clauses
  directly or through predicates that are not tabled. A tabled predicate
  that reaches another tabled one depends on it.
- `assertz/1`, `asserta/1`, `retract/1`, `retractall/1` and `abolish/1` on a
  dynamic predicate that some table depends on mark the tabled predicates
  that depend on it, and those that depend on them. A marked predicate's
  tables are emptied at its next call. For a dynamic predicate no table
  depends on, which is every one in a program with no tabling, the change
  reads one field it already has in hand.
- A load that adds or replaces clauses of a tabled predicate, or of a
  predicate one depends on, marks it the same way.
- A change made while a table that depends on it is being evaluated takes
  effect when that evaluation ends.
- A dynamic predicate reached only by a goal built as the program runs is
  not seen. `abolish_all_tables/0` and `abolish_table/1` are for that.

### 9. Tiers and bundles

The clauses of a tabled predicate are ordinary clauses, compiled by every
tier. The evaluation is builtins with choice points and a short driver in
the prelude. An object file and a bundle already carry which predicates are
tabled. The tables themselves are never saved.

### Not in this ADR

- Tables with modes (`min`, `max`, lattices), which are refused today with a
  message.
- Updating a table for a change: a change empties the tables that depend on
  it (section 8), and the next call computes them again.
- Reading only the new answers of a round. A consumer reads the list as it
  grows, which already makes a left recursion over a chain one round and a
  check; a clause with two tabled goals is run whole each round.
- Tables shared by engines.
- Knowing every negation at run time, with no mark. In compiled code the
  callers of a goal do not say which of them are negations: a region's
  continuation names the region, and code compiled in line repeats one
  continuation in several frames. Counting the choice points of the
  negations is the way that fits, and it needs the emitters of the two
  compiled tiers and the bundles to mark them. Until then an unmarked
  negation in a recursion is the error of section 5.

## Consequences

- A call to a complete table costs a lookup and a cursor, whatever else is
  tabled.
- A recursion with no loop, such as a count down or a memoized function, is
  evaluated once: each subgoal is its own component and is complete when its
  generator returns.
- A component of S subgoals takes as many rounds as its longest chain of
  dependencies needs, each round running the clauses of the S subgoals. For
  a left recursion that is two or three rounds. For a right recursion over a
  cycle of N nodes it can be N rounds of N subgoals; reading only new
  answers, left out above, is what would lower that.
- A recursion of N levels with no loop uses N frames of the Prolog stack, as
  the same predicate without a table does.
- The memory of a table is the cells of its answers.
- The transform, the two helper predicates, the dynamic facts and the flags
  go away. `listing/1` and `file_list/1` show the clauses as written.
- Programs that rely on reading a table before it is complete, if any
  exist, change: they now get every answer.

## Verification

- The generated programs of the comparison that found the faults (definite
  programs, terms of every kind, answers with variables, negation of every
  shape, stratified and not), with answers computed by the exact evaluator,
  as a test of the repository.
- The same programs and the hand-written ones on a reference system that
  has tabling, with the answers recorded in the repository and compared on
  every run.
- One test for each of the eight limits above.
- Cost: the sizes of the tables below, as tests of a count of steps and not
  of time: a call to a complete table with 10 and with 10,000 other
  subgoals; a count down of 100, 1,000 and 10,000 levels; a left and a right
  recursion over a chain and over a cycle.
- The three tiers, consulted and linked.

## Alternatives

**Suspending consumers** (the evaluation the reference systems use). A
consumer that finds no more answers is suspended and resumed when one comes,
so no clause runs twice. It needs frozen stacks or copied ones, which is a
change of the choice point model (ADR-005, ADR-014, ADR-058) on three tiers.
Linear evaluation gives the same answers and the same completeness, pays
with rounds, and touches no stack.

**Continuations taken by the program** (tabling as a library over
`reset/shift`). The engine has no delimited continuations, and they are the
same change of the stacks.

**Repairing the transform.** Each of the eight limits has a patch, and two
of them (completeness through a helper, and the cost of a finished table)
cannot be patched without the engine knowing which subgoals are complete
and which depend on which, which is this ADR without the rest of it.

**The clauses of a dynamic tabled predicate under its own name**, with only
its calls sent to the evaluation. The engine compiles a dynamic predicate's
clauses by the functor of their heads, so a head that differs from the key
of the store gives a second, static copy of the predicate. The clauses take
the generated name, and the database builtins translate (section 1).

## Decided on the proposal

1. A loop through negation keeps the well-founded answers, for a negation
   the compiler can mark or one written `tnot/1` (section 5). Any other
   negation in a loop is an error.
2. An answer with constraints is stored with them.
3. `:- table` on a dynamic predicate is accepted, and tables follow the
   changes of the dynamic predicates they can reach (section 8).
4. A cut over a read of an incomplete table is an error, for `!`, `once/1`
   and `->` alike.
5. A loop through an aggregate is an error. An aggregate over tables that
   are complete, which is the stratified case, needs nothing and raises
   nothing.

## Related

ADR-015 (the dynamic store the tables leave), ADR-056 (a private predicate
stays private), ADR-059 (generated names), ADR-063 (images of answers).
