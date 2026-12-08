% Predicates of Arity/Prolog32 that mean something else, or nothing, to a
% program not written for it. A program under the arity_compat flag imports
% this library without asking: shumway-compile --arity records the import in
% each object, and a consult under the flag loads it into user. Any other
% program gets it with use_module(library(arity_compat)).
%
% What the library exports hides a builtin of the same name for its
% importers alone (ADR-038: an import is resolved before a builtin, in a
% call and in a meta-call). The engine and the other libraries keep the
% builtin.

:- module(arity_compat, [string/1, ctr_set/2, ctr_inc/2, ctr_dec/2, ctr_is/2,
                         chmod/2, read_line/2, assert/2, recorded/3,
                         recorded_tro/3, hard_erase/1]).

:- meta_predicate(assert(:, *)).
:- meta_predicate(recorded(:, *, *)).
:- meta_predicate(recorded_tro(:, *, *)).

%! string(@Term) | Arity compatibility | True if Term is a string of the program. Under arity_compat a `$text$` is read as an atom, so it is true of an atom and of nothing else: a list of characters or codes is not one.
string(Term) :- atom(Term).

% Counters: integers kept by number, 0 to 65535. They are the engine's, as
% global variables are: a query finds them as the last one left them, and
% backtracking does not undo a change. One never set is 0.

%! ctr_set(+Counter, +Value) | Arity compatibility | Sets the counter numbered Counter to the integer Value. Counters are numbered from 0, belong to the engine, and keep a change on backtracking.
ctr_set(Counter, Value) :- '$arity_ctr_set'(Counter, Value).

%! ctr_inc(+Counter, ?Value) | Arity compatibility | Unifies Value with the counter's value, then adds 1 to the counter. A counter never set is 0.
ctr_inc(Counter, Value) :- '$arity_ctr'(Counter, 1, Value).

%! ctr_dec(+Counter, ?Value) | Arity compatibility | Unifies Value with the counter's value, then subtracts 1 from the counter.
ctr_dec(Counter, Value) :- '$arity_ctr'(Counter, -1, Value).

%! ctr_is(+Counter, ?Value) | Arity compatibility | Unifies Value with the counter's value.
ctr_is(Counter, Value) :- '$arity_ctr'(Counter, 0, Value).

%! chmod(+Path, ?Attributes) | Arity compatibility | With Attributes unbound, gives the attributes of the file or directory Path as the sum directory/6 gives: 1 read-only, 2 hidden, 4 system, 16 directory, 32 archive. With an integer, sets the read-only, hidden, system and archive attributes to it. Fails when Path names nothing.
chmod(Path, Attributes) :- '$arity_chmod'(Path, Attributes).

%! read_line(+Stream, -Line) | Arity compatibility | Reads the text up to the next line end of the input stream Stream and unifies Line with it as an atom, without the line end. An empty line gives ''. Fails at the end of the stream. A Stream of 0 is the standard input.
read_line(Stream, Line) :- Stream == 0, !, '$arity_read_line'(user_input, Line).
read_line(Stream, Line) :- '$arity_read_line'(Stream, Line).

% The database. In Arity/Prolog32 the clauses of a predicate are a chain of
% the database too, under the predicate's name and arity: recorded/3 walks
% them and its references go to replace/2 and erase/1 as any other.

%! assert(+Clause, +Position) | Arity compatibility | Adds Clause, a fact or a rule, to its dynamic predicate as clause number Position, counted from 1. A Position of 1 or less puts it first; one past the last clause or more puts it last. A goal already running the predicate does not see it.
assert(Clause, Position) :- '$assert_at'(Clause, Position).

%! recorded(+Key, ?Term, -Ref) | Arity compatibility | Enumerates on backtracking the terms recorded under Key, when it is ground, with their references, then the clauses of the dynamic predicate with Key's name and arity: a fact as itself, a rule as Head :- Body. A clause's reference goes to replace/2 and erase/1. The clauses are those of the predicate when the call began.
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, _, Key),
    var(Key), !,
    '$arity_recorded'(Key, Term, Ref).
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, _, Key),
    ground(Key),
    '$arity_recorded'(Key, Term, Ref).
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, Module, Key),
    arity_clause(Module, Key, Term, Ref).

%! recorded_tro(+Key, ?Term, -Ref) | Arity compatibility | As recorded/3.
recorded_tro(Key, Term, Ref) :- recorded(Key, Term, Ref).

%! hard_erase(+Ref) | Arity compatibility | As erase/1: removes the recorded term or the clause Ref names.
hard_erase(Ref) :- erase(Ref).

% The key comes qualified with the caller's module, whose database holds
% the predicate.
arity_key(Qualified, Module, Key) :-
    (   nonvar(Qualified), Qualified = Module:Key
    ->  true
    ;   Module = user, Key = Qualified
    ).

% Unifying a fact pattern with the head first lets clause/3 select by the
% arguments.
arity_clause(Module, Key, Term, Ref) :-
    callable(Key),
    functor(Key, Name, Arity),
    functor(Head, Name, Arity),
    predicate_property(Module:Head, dynamic),
    (   var(Term)
    ->  clause(Module:Head, Body, Ref),
        ( Body == true -> Term = Head ; Term = (Head :- Body) )
    ;   Term = (H :- B)
    ->  Head = H,
        clause(Module:Head, B, Ref)
    ;   Head = Term,
        clause(Module:Head, true, Ref)
    ).
