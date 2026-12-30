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
                         recorded_tro/3, hard_erase/1, case/1,
                         concat/2, concat/3, int_text/2, float_text/3, list_text/2,
                         atom_string/2, string_length/2,
                         substring/4, nth_char/3, string_upper/2, string_lower/2,
                         inc/2, dec/2, date/1, time/1, time_goal/1,
                         statistics/2, shell/1,
                         recordh/3, retrieveh/3, replaceh/4, removeallh/1,
                         create/2, fileerrors/2, syntaxerrors/2, errcode/2,
                         create_world/1, code_world/2, delete_world/1, what_worlds/1,
                         gc/0, expunge/0, abort/1]).

:- meta_predicate(assert(:, *)).
:- meta_predicate(recorded(:, *, *)).
:- meta_predicate(recorded_tro(:, *, *)).
:- meta_predicate(case(:)).
:- meta_predicate(time_goal(0)).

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

%! recorded(+Key, ?Term, -Ref) | Arity compatibility | Enumerates on backtracking the terms recorded under the name and arity of Key, with their references, then the clauses of the dynamic predicate with Key's name and arity: a fact as itself, a rule as Head :- Body. A clause's reference goes to replace/2 and erase/1. The clauses are those of the predicate when the call began.
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, _, Key),
    var(Key), !,
    '$arity_recorded'(Key, Term, Ref).
% Under the mode a key is its name and arity, whatever its arguments are;
% without it the key is the whole term, and one that is not ground has no
% records.
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, _, Key),
    nonvar(Key),
    '$arity_recorded'(Key, Term, Ref).
recorded(Qualified, Term, Ref) :-
    arity_key(Qualified, Module, Key),
    arity_clause(Module, Key, Term, Ref).

%! case(+Cases) | Arity compatibility | Cases is a list of Condition -> Action, with an optional default goal after a bar. Runs the Action of the first Condition that holds, committed to that Condition; with none, the default, or succeeds when there is none. Fails when an element is not of that form.
case(Qualified) :-
    arity_key(Qualified, Module, Cases),
    nonvar(Cases),
    arity_case(Cases, Module).

arity_case([], _).
arity_case([(Condition -> Action)|Rest], Module) :- !,
    (   call(Module:Condition) -> call(Module:Action)
    ;   arity_case_rest(Rest, Module)
    ).

arity_case_rest(Rest, Module) :-
    nonvar(Rest),
    (   Rest = [] -> true
    ;   Rest = [_|_] -> arity_case(Rest, Module)
    ;   call(Module:Rest)
    ).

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

% Text. A string of the dialect is an atom (see string/1); a character is
% its code.

%! concat(+Parts, ?Text) | Arity compatibility | Text is the atom made of the parts in the list Parts, in order: an atom stands for its characters, an integer from 1 to 255 for the character with that code, and 0 for nothing.
concat(Parts, Text) :-
    arity_concat_codes(Parts, Codes),
    (   var(Text) -> atom_codes(Text, Codes)
    ;   atom(Text), atom_codes(Text, Codes)
    ).

%! concat(+Text1, +Text2, ?Text) | Arity compatibility | As concat([Text1, Text2], Text).
concat(Text1, Text2, Text) :- concat([Text1, Text2], Text).

arity_concat_codes(Parts, Codes) :-
    is_list(Parts),
    arity_concat_codes(Parts, Codes, []).

arity_concat_codes([], Codes, Codes).
arity_concat_codes([Part|Parts], Codes, Tail) :-
    (   atom(Part) -> atom_codes(Part, PartCodes), append(PartCodes, Rest, Codes)
    ;   Part == 0 -> Rest = Codes
    ;   integer(Part), Part > 0, Part =< 255 -> Codes = [Part|Rest]
    ),
    arity_concat_codes(Parts, Rest, Tail).

%! int_text(?Number, ?Text) | Arity compatibility | Relates a number to its text. From a number, its decimal form, without the `.0` of a float with no fraction. From an atom, the number it reads as; fails for one that does not read as a number, and for a hexadecimal one (`0x...`).
int_text(Number, Text) :-
    number(Number), !,
    (   var(Text) -> true ; atom(Text) ),
    number_codes(Number, Codes),
    (   append(Whole, [0'., 0'0], Codes) -> atom_codes(Text, Whole)
    ;   atom_codes(Text, Codes)
    ).
int_text(Number, Text) :-
    atom(Text),
    atom_codes(Text, Codes),
    Codes \= [_, 0'x|_],
    catch(number_codes(Number, Codes), _, fail).

%! float_text(?Number, ?Text, +Format) | Arity compatibility | Relates a number to its text. From a number: with Format fixed(Decimals), a float written with that many decimals (none rounds it to an integer); otherwise its usual form. From an atom, the number it reads as.
float_text(Number, Text, Format) :-
    number(Number), !,
    (   float(Number), nonvar(Format), Format = fixed(0)
    ->  Rounded is round(Number), int_text(Rounded, Text)
    ;   float(Number), nonvar(Format), Format = fixed(Decimals), integer(Decimals), Decimals > 0
    ->  atomic_list_concat(['~', Decimals, 'f'], Control),
        with_output_to(atom(Text), format(Control, [Number]))
    ;   with_output_to(atom(Text), write(Number))
    ).
float_text(Number, Text, _) :-
    atom(Text),
    atom_codes(Text, Codes),
    catch(number_codes(Number, Codes), _, fail).

%! list_text(?Codes, ?Text) | Arity compatibility | Relates a list of character codes to the atom of those characters.
list_text(Codes, Text) :- catch(atom_codes(Text, Codes), error(_, _), fail).

%! atom_string(?Atom, ?String) | Arity compatibility | Relates an atom to the string of its characters. Under arity_compat a `$text$` is read as an atom, so the two are the same atom; fails when neither is one.
atom_string(Atom, String) :- Atom = String, atom(Atom).

%! string_length(+Text, ?Length) | Arity compatibility | Length is the number of characters of Text. The empty list `[]` is an atom like any other, so its length is 2.
string_length(Text, Length) :-
    atom(Text), !,
    atom_length(Text, N),
    Length = N.
string_length(Text, Length) :-
    catch(string_codes(Text, Codes), error(_, _), fail),
    length(Codes, N),
    Length = N.

%! substring(+Text, +From, +Length, ?Sub) | Arity compatibility | Sub is the Length characters of Text from position From, counted from 0. Fails when they are not all there.
substring(Text, From, Length, Sub) :-
    integer(From), From >= 0,
    integer(Length), Length >= 0,
    catch(sub_atom(Text, From, Length, _, Sub), _, fail).

%! nth_char(+N, +Text, ?Code) | Arity compatibility | Code is the code of the character at position N of Text, counted from 0.
nth_char(N, Text, Code) :-
    integer(N), N >= 0,
    catch(atom_codes(Text, Codes), _, fail),
    N1 is N + 1,
    nth1(N1, Codes, Code).

%! string_upper(+Text, ?Upper) | Arity compatibility | Upper is Text with its letters in upper case.
string_upper(Text, Upper) :- catch(upcase_atom(Text, Upper), _, fail).

%! string_lower(+Text, ?Lower) | Arity compatibility | Lower is Text with its letters in lower case.
string_lower(Text, Lower) :- catch(downcase_atom(Text, Lower), _, fail).

%! inc(+Number, ?Next) | Arity compatibility | Next is Number plus 1.
inc(Number, Next) :- number(Number), Next is Number + 1.

%! dec(+Number, ?Previous) | Arity compatibility | Previous is Number minus 1.
dec(Number, Previous) :- number(Number), Previous is Number - 1.

%! date(?Date) | Arity compatibility | Date is date(Year, Month, Day), today's local date.
date(date(Year, Month, Day)) :-
    get_time(Now),
    stamp_date_time(Now, date(Year, Month, Day, _, _, _, _, _, _), local).

%! time(?Time) | Arity compatibility | Time is time(Hour, Minute, Second, Hundredth), the local time now. Does not set the clock.
% The prelude's meta_predicate(time(0)) is the name's, for every time/1
% (ADR-056): a caller qualifies the argument, so it comes as Module:Time.
% One whole number of hundredths, so that a second and its hundredths come
% from the same instant.
time(Qualified) :-
    arity_unqualified(Qualified, Time),
    get_time(Now),
    Hundredths is truncate(Now * 100),
    Whole is Hundredths // 100,
    stamp_date_time(Whole, date(_, _, _, Hour, Minute, Seconds, _, _, _), local),
    Second is truncate(Seconds),
    Hundredth is Hundredths mod 100,
    Time = time(Hour, Minute, Second, Hundredth).

arity_unqualified(Term, Plain) :-
    (   nonvar(Term), Term = _:Inner -> arity_unqualified(Inner, Plain) ; Plain = Term ).

%! time_goal(:Goal) | Arity compatibility | Replaces the engine's time/1: calls Goal and prints the resources each answer used.
time_goal(Goal) :-
    '$time_start'(Mark),
    (   call(Goal) *->
        '$time_report'(Mark)
    ;   '$time_report'(Mark),
        fail
    ).

%! statistics(?Key, ?Value) | Arity compatibility | Takes Arity's keys too, with sizes in bytes: stacks, local, global, trail, garbage, version, atoms, database, edb and cache.
statistics(Key, Value) :-
    var(Key), !,
    arity_statistics_key(Key),
    '$arity_statistics'(Key, Value).
statistics(Key, Value) :-
    catch('$arity_statistics'(Key, Value), error(_, _), fail).

arity_statistics_key(stacks).
arity_statistics_key(local).
arity_statistics_key(global).
arity_statistics_key(trail).
arity_statistics_key(garbage).
arity_statistics_key(version).
arity_statistics_key(database).
arity_statistics_key(edb).

% Hash tables: terms kept under a table and a key. Global to the engine, as
% the dynamic database is.

:- dynamic(arity_hash/3).

%! recordh(+Table, +Key, +Term) | Arity compatibility | Records Term in the hash table Table under Key, after the terms recorded there before.
recordh(Table, Key, Term) :-
    nonvar(Table), nonvar(Key), nonvar(Term),
    assertz(arity_hash(Table, Key, Term)).

%! retrieveh(+Table, ?Key, ?Term) | Arity compatibility | Enumerates on backtracking the terms of the hash table Table with their keys, in the order they were recorded.
retrieveh(Table, Key, Term) :-
    nonvar(Table),
    arity_hash(Table, Key, Term).

%! replaceh(+Table, +Key, ?Old, +New) | Arity compatibility | Replaces the first term of the hash table Table under Key that unifies with Old by New, where it stands. Fails when there is none.
replaceh(Table, Key, Old, New) :-
    nonvar(Table), nonvar(Key), nonvar(New),
    clause(arity_hash(Table, Key, Old), true, Ref), !,
    replace(Ref, arity_hash(Table, Key, New)).

%! removeallh(+Table) | Arity compatibility | Removes every term of the hash table Table.
removeallh(Table) :- retractall(arity_hash(Table, _, _)).

% Files and settings.

%! create(-Stream, +File) | Arity compatibility | Creates File, or empties it, and opens it for writing as Stream.
create(Stream, File) :- open(File, write, Stream).

% open/3 is ISO and the engine's (no module defines it): under the flag the
% engine takes Arity's order too.
%! open(-Stream, +File, +Access) | Arity compatibility | Opens File, which must exist. Access is r, w, a, rw or ra: w writes over the file from its start, rw and ra read and write it through one pointer, and a and ra write at its end.

%! shell(+Command) | Arity compatibility | Runs Command in the platform shell and succeeds whatever its exit code.
shell(Command) :- catch(shell(Command, _), error(_, _), fail).

% The error settings and the error code are the engine's, as the counters
% are: a query finds them as the last one left them.

%! fileerrors(?Old, +New) | Arity compatibility | Turns file input/output error messages on or off, or checks their setting: Old is the setting, on or off, and New the one to leave. On by default: a file or directory that open/3, open/4, see/1, tell/1, delete/1, rename/2, mkdir/1 or rmdir/1 cannot find, open, create or change is reported on user_error and the call fails, and consult/1 or reconsult/1 of a file that is not there fails without a word. Off: each of them fails without a word. Either way errcode/2 gives the reason. Without the arity_compat flag, a call under on raises its error. `fileerrors(X, X)` checks the setting.
fileerrors(Old, New) :- '$arity_errors'(file, Old, New).

%! syntaxerrors(?Old, +New) | Arity compatibility | Turns syntax error messages on or off, or checks their setting: Old is the setting, on or off, and New the one to leave. On by default: a consult reports a clause that does not parse and goes on with the next one, and read/1, read/2, read_term/2 and read_term/3 raise syntax_error. Off: the consult goes on without reporting it, the read fails, and errcode/2 gives the reason. `syntaxerrors(X, X)` checks the setting.
syntaxerrors(Old, New) :- '$arity_errors'(syntax, Old, New).

%! errcode(?Old, +New) | Arity compatibility | Old is the code of the most recent file or syntax error, and New, an integer, the code to leave; 0 says there is no error. The codes are Arity's: 1 a syntax error, 1001 file not found, 1002 path not found, 1004 access denied. 0 until an error happens.
errcode(Old, New) :- '$arity_errcode'(Old, New).

% Code worlds. The current world's clauses are the dynamic database itself;
% the engine keeps those of every other world, as save/0 keeps its snapshot.
% Static predicates are the same in every world, and so are the recorded
% database and the hash tables, which are data.

%! create_world(+World) | Arity compatibility | Creates the code world World, where no dynamic predicate has clauses until the program adds them.
create_world(World) :-
    atom(World),
    arity_worlds(Worlds),
    \+ memberchk(World, Worlds),
    append(Worlds, [World], Next),
    nb_setval('$arity_worlds', Next).

%! code_world(?Old, +New) | Arity compatibility | Old is the current code world, main at the start, and New the one to make current. The dynamic predicates of the program then have the clauses they had when New was last left, or none in a world just created; those of the world left are kept for it.
code_world(Old, New) :-
    arity_code_world(Current),
    Old = Current,
    atom(New),
    (   New == Current
    ->  true
    ;   arity_worlds(Worlds),
        memberchk(New, Worlds),
        '$arity_world_keep'(Current),
        '$arity_world_take'(New),
        nb_setval('$arity_code_world', New)
    ).

%! delete_world(+World) | Arity compatibility | Deletes the code world World and the clauses kept for it. The current world cannot be deleted.
delete_world(World) :-
    atom(World),
    arity_code_world(Current),
    World \== Current,
    arity_worlds(Worlds),
    arity_world_without(Worlds, World, Rest),
    '$arity_world_drop'(World),
    nb_setval('$arity_worlds', Rest).

%! what_worlds(?World) | Arity compatibility | Enumerates the code worlds on backtracking, main first and then the others in the order they were created.
what_worlds(World) :- arity_worlds(Worlds), member(World, Worlds).

arity_worlds(Worlds) :-
    (   nb_current('$arity_worlds', Known) -> Worlds = Known ; Worlds = [main] ).

arity_code_world(World) :-
    (   nb_current('$arity_code_world', Current) -> World = Current ; World = main ).

arity_world_without([World|Rest], World, Rest) :- !.
arity_world_without([Other|Worlds], World, [Other|Rest]) :-
    arity_world_without(Worlds, World, Rest).

%! gc | Arity compatibility | Succeeds: the engine collects its memory by itself.
gc.

%! expunge | Arity compatibility | Succeeds: the engine reclaims the space of erased clauses by itself.
expunge.

%! abort(+Code) | Arity compatibility | Ends the program with the exit code Code, as halt/1 does. Fails when Code is not an integer. abort/0 is another predicate: it stops the running query and the program goes on.
abort(Code) :- integer(Code), halt(Code).
