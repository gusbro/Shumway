% What a notebook session remembers between queries (ADR-067): the latest
% value each variable was given, the queries that ran, and the additional
% data a helper leaves for the answer of the query that is running.
%
% All of it lives in global variables of the engine. The server's loop is
% one query for as long as the session lives, and a dynamic predicate that
% is read and changed at every step of it costs far more than a global.
% Each answer and each query has a key of its own, so remembering one more
% copies only that one.

:- module(jupyter_session, ['$jupyter_remember'/1, '$jupyter_value'/4, '$jupyter_values'/1,
                            '$jupyter_ran'/3, '$jupyter_queries'/1,
                            '$jupyter_extra'/2, '$jupyter_extra_item'/2, '$jupyter_extras'/1]).

global(Key, Value, Default) :-
    catch(nb_getval(Key, Value), error(_, _), Value = Default).

% ----- values -----

% The values of one answer are kept together, on the blackboard, which keeps
% their constraints. A query that reads two values of one answer gets them as
% they were in it, sharing what they shared there.

% '$jupyter_remember'(+Pairs): the values Name-Value of an answer are the
% latest values of their variables. An answer that gives none writes nothing.
'$jupyter_remember'([]) :- !.
'$jupyter_remember'(Pairs) :-
    pair_values(Pairs, Values),
    global('$jupyter_answers', Count, 0),
    Answer is Count + 1,
    nb_setval('$jupyter_answers', Answer),
    answer_key(Answer, AnswerKey),
    bb_put(AnswerKey, Values),
    global('$jupyter_names', Names0, []),
    point(Pairs, Answer, 1, Names0, Names),
    nb_setval('$jupyter_names', Names),
    release(Names).

pair_values([], []).
pair_values([_-Value|Pairs], [Value|Values]) :- pair_values(Pairs, Values).

% Each name of Pairs comes to stand for its place in the answer.
point([], _, _, Names, Names).
point([Name-_|Pairs], Answer, Place, Names0, Names) :-
    value_key(Name, Key),
    (   catch(nb_getval(Key, _), error(_, _), fail) -> Names1 = Names0
    ;   Names1 = [Name|Names0]
    ),
    nb_setval(Key, Answer-Place),
    Next is Place + 1,
    point(Pairs, Answer, Next, Names1, Names).

% An answer no name stands for any more is let go.
release(Names) :-
    global('$jupyter_kept', Kept, []),
    answers_of(Names, [], Live),
    let_go(Kept, Live),
    nb_setval('$jupyter_kept', Live).

answers_of([], Live, Live).
answers_of([Name|Names], Live0, Live) :-
    value_key(Name, Key),
    nb_getval(Key, Answer-_),
    (   memberchk(Answer, Live0) -> Live1 = Live0 ; Live1 = [Answer|Live0] ),
    answers_of(Names, Live1, Live).

let_go([], _).
let_go([Answer|Kept], Live) :-
    (   memberchk(Answer, Live) -> true
    ;   answer_key(Answer, Key),
        bb_put(Key, [])
    ),
    let_go(Kept, Live).

% '$jupyter_value'(+Name, -Value, +Taken0, -Taken): Value is the latest value
% of Name, with its constraints. Taken is the answers a query has taken so
% far, Answer-Values: two values of one answer come from one copy of it.
% Fails when Name was never given one.
'$jupyter_value'(Name, Value, Taken0, Taken) :-
    value_key(Name, Key),
    catch(nb_getval(Key, Answer-Place), error(_, _), fail),
    (   memberchk(Answer-Values, Taken0) -> Taken = Taken0
    ;   answer_key(Answer, AnswerKey),
        bb_get(AnswerKey, Values),
        Taken = [Answer-Values|Taken0]
    ),
    nth1(Place, Values, Value).

% '$jupyter_values'(-Pairs): Name-Value for every variable, in the order
% they were first given a value, with their constraints.
'$jupyter_values'(Pairs) :-
    global('$jupyter_names', Latest, []),
    reverse(Latest, Names),
    values(Names, [], Pairs).

values([], _, []).
values([Name|Names], Taken0, [Name-Value|Pairs]) :-
    '$jupyter_value'(Name, Value, Taken0, Taken),
    values(Names, Taken, Pairs).

value_key(Name, Key) :-
    atom_concat('$jupyter_value ', Name, Key).

answer_key(Answer, Key) :-
    number_chars(Answer, Digits),
    atom_chars(Key, ['$', j, u, p, y, t, e, r, '_', a, n, s, w, e, r, ' '|Digits]).

% ----- queries -----

% '$jupyter_ran'(+Id, +Query, +Seconds): a query of the request Id had a
% solution after Seconds. Query is Goal-Names, the query as it was written
% and the names of its variables.
'$jupyter_ran'(Id, Query, Seconds) :-
    global('$jupyter_ran', Count, 0),
    Number is Count + 1,
    query_key(Number, Key),
    nb_setval(Key, query(Id, Query, Seconds)),
    nb_setval('$jupyter_ran', Number).

% '$jupyter_queries'(-Queries): query(Id, Goal-Names, Seconds) for each,
% first to last.
'$jupyter_queries'(Queries) :-
    global('$jupyter_ran', Count, 0),
    queries(1, Count, Queries).

queries(Number, Count, Queries) :-
    (   Number > Count -> Queries = []
    ;   query_key(Number, Key),
        nb_getval(Key, Query),
        Queries = [Query|More],
        Next is Number + 1,
        queries(Next, Count, More)
    ).

query_key(Number, Key) :-
    number_chars(Number, Digits),
    atom_chars(Key, ['$', j, u, p, y, t, e, r, '_', q, u, e, r, y, ' '|Digits]).

% ----- additional data -----

% '$jupyter_extra'(+Key, +Json): Key of the answer of the query that is
% running. A later value for the same key replaces the earlier one.
'$jupyter_extra'(Key, Json) :-
    global('$jupyter_extras', Pairs, []),
    without(Pairs, Key, Others),
    nb_setval('$jupyter_extras', [Key-Json|Others]).

% '$jupyter_extra_item'(+Key, +Json): one more item of Key, a list, in the
% answer of the query that is running. The items stay in the order given.
'$jupyter_extra_item'(Key, Json) :-
    global('$jupyter_extras', Pairs, []),
    (   memberchk(Key-Items, Pairs) -> append(Items, [Json], All)
    ;   All = [Json]
    ),
    without(Pairs, Key, Others),
    nb_setval('$jupyter_extras', [Key-All|Others]).

without([], _, []).
without([Key-Json|Pairs], Wanted, Others) :-
    (   Key == Wanted -> Others = Rest
    ;   Others = [Key-Json|Rest]
    ),
    without(Pairs, Wanted, Rest).

% '$jupyter_extras'(-Pairs): the additional data left since the last call,
% first to last, as Key-Json.
'$jupyter_extras'(Pairs) :-
    global('$jupyter_extras', Latest, []),
    nb_setval('$jupyter_extras', []),
    reverse(Latest, Pairs).
