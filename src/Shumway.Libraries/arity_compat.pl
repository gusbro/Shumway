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
                         gc/0, expunge/0, abort/1,
                         arg0/3, argrep/4, term_concat/3, eq/2, compare/4, varnames/1,
                         bit_count/2, bit_lit/2, bit_unlit/2, get_bit/3, set_bit/5, set_bits/4,
                         date_day/2, pfname/5, getEnvVar/2, command_string/1, disk/1,
                         reset_op/0, system/1,
                         recorded/4, nth_ref/3, mth_ref/3, recorded_nth/4, recorded_ref/4,
                         recorded_terms/3, sortkey/1, defineh/2, removeh/3,
                         seek/4, see_h/1, tell_h/1, stdin/2, stdout/2, stdinout/3, p_open/3,
                         read_string/2, read_string/3,
                         read_int8/2, read_int16/2, read_int32/2, read_float/2,
                         read_ascib/2, read_asciw/2, read_asciz/2, read_asciz_field/3,
                         write_int8/2, write_int16/2, write_int32/2, write_float/2,
                         write_ascib/2, write_asciw/2, write_asciz/2, write_asciz_field/3]).

:- meta_predicate(assert(:, *)).
:- meta_predicate(recorded(:, *, *)).
:- meta_predicate(recorded_tro(:, *, *)).
:- meta_predicate(case(:)).
:- meta_predicate(time_goal(0)).
:- meta_predicate(stdin(*, 0)).
:- meta_predicate(stdout(*, 0)).
:- meta_predicate(stdinout(*, *, 0)).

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

%! read_line(+Stream, -Line) | Arity compatibility | Reads the text up to the next line end of the input stream Stream and unifies Line with it as an atom, without the line end. An empty line gives ''. Fails at the end of the stream. A Stream of 0 is the current input.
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

%! int_text(?Number, ?Text) | Arity compatibility | Relates an integer to its text. From an integer, its decimal form. From an atom, the integer it reads as, with layout allowed around it; fails for any other text. With both given, true when the text reads as that integer.
int_text(Number, Text) :- '$arity_int_text'(Number, Text).

%! float_text(?Number, ?Text, +Format) | Arity compatibility | Relates a number to its text. From a number, Format says how it is written: `general` for its usual form, `fixed(Decimals)` for that many decimals, `scientific(Digits)` for that many digits and a power of ten; fails for any other Format. From an atom, the number it reads as, whatever Format is.
float_text(Number, Text, Format) :- '$arity_float_text'(Number, Text, Format).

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

% Terms.

%! arg0(+N, +Term, ?Value) | Arity compatibility | Value is argument number N of Term, counted from 0. Fails when Term has no such argument.
arg0(N, Term, Value) :-
    arity_whole(N, I), I >= 0, compound(Term),
    I1 is I + 1, arg(I1, Term, Value).

arity_whole(N, I) :-
    (   integer(N) -> I = N
    ;   float(N), I is truncate(N), I =:= N
    ).

%! argrep(+Term, +N, +Arg, ?NewTerm) | Arity compatibility | NewTerm is Term with its argument number N, counted from 1, replaced by Arg. Fails when Term has no such argument.
argrep(Term, N, Arg, NewTerm) :-
    arity_whole(N, I), I >= 1, compound(Term),
    Term =.. [Functor|Args],
    arity_replace_nth(I, Args, Arg, NewArgs),
    New =.. [Functor|NewArgs],
    NewTerm = New.

arity_replace_nth(1, [_|Rest], Arg, [Arg|Rest]) :- !.
arity_replace_nth(N, [Kept|Rest], Arg, [Kept|NewRest]) :-
    N > 1, N1 is N - 1,
    arity_replace_nth(N1, Rest, Arg, NewRest).

%! term_concat(+Functor, +Args, ?Term) | Arity compatibility | Term has the name of Functor, an atom or a term, and the arguments Args gives: the elements of a list, the arguments of a term that is no list, or an atomic value as the one argument.
term_concat(Functor, Args, Term) :-
    (   atom(Functor) -> Name = Functor
    ;   compound(Functor), functor(Functor, Name, _), atom(Name)
    ),
    arity_args_of(Args, List),
    Built =.. [Name|List],
    Term = Built.

arity_args_of(Args, [Args]) :- var(Args), !.
arity_args_of([], []) :- !.
arity_args_of([First|Rest], [First|List]) :- !, arity_rest_args(Rest, List).
arity_args_of(Args, List) :- compound(Args), !, Args =.. [_|List].
arity_args_of(Args, [Args]).

% A tail that is no list is the last argument.
arity_rest_args(Rest, [Rest]) :- var(Rest), !.
arity_rest_args([], []) :- !.
arity_rest_args([First|Rest], [First|List]) :- !, arity_rest_args(Rest, List).
arity_rest_args(Rest, [Rest]).

%! eq(?X, ?Y) | Arity compatibility | True when X and Y are the same object: one atom, one integer, one variable, or one term. Two terms built apart are not, whatever they hold.
eq(X, Y) :- '$arity_eq'(X, Y).

%! compare(?Order, +Term1, +Term2, +Case) | Arity compatibility | As compare/3 when Case is 0. When Case is 1 the letters A to Z of the atoms compare as their lower case.
compare(Order, Term1, Term2, Case) :-
    (   Case == 0 -> compare(Order, Term1, Term2)
    ;   Case == 1,
        '$arity_fold_case'(p(Term1, Term2), p(Folded1, Folded2)),
        compare(Order, Folded1, Folded2)
    ).

%! varnames(?Term) | Arity compatibility | Gives each variable of Term a name that write/1 and writeq/1 print: A, B and so on, in the order the variables stand in Term.
varnames(Term) :-
    term_variables(Term, Variables),
    arity_name_variables(Variables, 0).

arity_name_variables([], _).
arity_name_variables(['$arity_var'(N)|Variables], N) :-
    N1 is N + 1,
    arity_name_variables(Variables, N1).

% Bits of an integer of 32 bits.

%! bit_count(+Integer, ?Count) | Arity compatibility | Count is how many of the 32 bits of Integer are 1.
bit_count(Integer, Count) :-
    '$arity_int32'(Integer, I),
    Bits is popcount(I /\ 0xFFFFFFFF),
    Count = Bits.

arity_bit(Bit, Integer, B, I, Value) :-
    '$arity_int32'(Bit, B), B >= 0, B =< 31,
    '$arity_int32'(Integer, I),
    Value is (I >> B) /\ 1.

arity_signed32(Unsigned, Signed) :-
    Low is Unsigned /\ 0xFFFFFFFF,
    (   Low >= 0x80000000 -> Signed is Low - 0x100000000 ; Signed = Low ).

%! bit_lit(+Bit, +Integer) | Arity compatibility | True when bit number Bit of Integer, from 0 to 31, is 1.
bit_lit(Bit, Integer) :- arity_bit(Bit, Integer, _, _, 1).

%! bit_unlit(+Bit, +Integer) | Arity compatibility | True when bit number Bit of Integer, from 0 to 31, is 0.
bit_unlit(Bit, Integer) :- arity_bit(Bit, Integer, _, _, 0).

%! get_bit(+Bit, +Integer, ?Value) | Arity compatibility | Value is bit number Bit of Integer, from 0 to 31: 0 or 1.
get_bit(Bit, Integer, Value) :- arity_bit(Bit, Integer, _, _, V), Value = V.

%! set_bit(+Bit, +NewValue, +OldInteger, ?NewInteger, ?OldValue) | Arity compatibility | NewInteger is OldInteger with bit number Bit, from 0 to 31, set to 0 when NewValue is 0 and to 1 otherwise. OldValue is the bit as it was.
set_bit(Bit, NewValue, OldInteger, NewInteger, OldValue) :-
    '$arity_int32'(NewValue, New),
    arity_bit(Bit, OldInteger, B, I, Old),
    (   New =:= 0 -> Changed is I /\ (\ (1 << B))
    ;   Changed is I \/ (1 << B)
    ),
    arity_signed32(Changed, Signed),
    NewInteger = Signed,
    OldValue = Old.

%! set_bits(+OldInteger, +Mask, +Data, ?NewInteger) | Arity compatibility | NewInteger is OldInteger with the bits that are 1 in Mask taken from Data.
set_bits(OldInteger, Mask, Data, NewInteger) :-
    '$arity_int32'(OldInteger, I), '$arity_int32'(Mask, M), '$arity_int32'(Data, D),
    Changed is (I /\ (\ M)) \/ (D /\ M),
    arity_signed32(Changed, Signed),
    NewInteger = Signed.

% Dates, file names and the system.

%! date_day(+Date, ?WeekDay) | Arity compatibility | WeekDay is the day of the week of Date, a term date(Year, Month, Day): 0 for a Sunday to 6 for a Saturday.
date_day(date(Year, Month, Day), WeekDay) :-
    '$arity_date_day'(Year, Month, Day, Computed),
    WeekDay = Computed.

%! pfname(+FileName, ?Prefix, ?Name, ?Extension, ?HasExt) | Arity compatibility | Splits FileName into the Prefix up to its last `\`, `/` or `:`, the Name, and the Extension after the last dot. HasExt is the code of `y` when FileName has a dot after the prefix and of `n` when it has none.
pfname(FileName, Prefix, Name, Extension, HasExt) :-
    '$arity_pfname'(FileName, Prefix, Name, Extension, HasExt).

%! getEnvVar(+Variable, ?Value) | Arity compatibility | Value is the value of the environment variable Variable, as an atom. Fails when it is not set.
getEnvVar(Variable, Value) :- '$arity_getenv'(Variable, Value).

%! command_string(-Text) | Arity compatibility | Text is the command line the process was started with.
command_string(Text) :- '$arity_command_string'(Text).

%! disk(?Disk) | Arity compatibility | Disk is the letter of the drive of the working directory. Given a letter, makes that drive the current one; fails when there is no such drive.
disk(Disk) :-
    working_directory(Directory, Directory),
    atom_codes(Directory, [Code, 0':|_]),
    arity_upper(Code, Upper),
    (   var(Disk) -> atom_codes(Disk, [Upper])
    ;   atom(Disk), atom_codes(Disk, [Given]),
        arity_upper(Given, Wanted),
        (   Wanted =:= Upper -> true
        ;   atom_codes(Drive, [Wanted, 0':]),
            catch(working_directory(_, Drive), error(_, _), fail)
        )
    ).

arity_upper(Code, Upper) :-
    (   Code >= 0'a, Code =< 0'z -> Upper is Code - 32 ; Upper = Code ).

%! reset_op | Arity compatibility | Puts back the operators the program started with.
reset_op :- '$arity_reset_op'.

%! system(?Indicator) | Arity compatibility | True when Indicator, Name/Arity, names a builtin predicate or one of this library.
system(Name/Arity) :-
    (   atom(Name), integer(Arity) -> arity_is_system(Name, Arity)
    ;   atom(Name), var(Arity) -> between(0, 9, Arity), arity_is_system(Name, Arity)
    ).

arity_is_system(Name, Arity) :-
    functor(Head, Name, Arity),
    (   catch(predicate_property(Head, built_in), error(_, _), fail) -> true
    ;   catch(predicate_property(arity_compat:Head, exported), error(_, _), fail) -> true
    ).

% The recorded database by position and by reference.

%! recorded(+Key, +Direction, ?Term, -Ref) | Arity compatibility | As recorded/3 of the recorded terms when Direction is 1. When it is 0, the terms from the last recorded to the first.
recorded(Key, Direction, Term, Ref) :-
    (   Direction == 1 -> '$arity_recorded'(Key, Term, Ref)
    ;   Direction == 0,
        findall(R, '$arity_recorded'(Key, _, R), Refs),
        reverse(Refs, Reversed),
        member(Ref, Reversed),
        instance(Ref, Term)
    ).

%! nth_ref(+Key, +N, -Ref) | Arity compatibility | Ref is the reference of term number N recorded under Key: from the first with a positive N, from the last with a negative one.
nth_ref(Key, N, Ref) :-
    integer(N),
    findall(R, '$arity_recorded'(Key, _, R), Refs),
    (   N > 0 -> nth1(N, Refs, Found)
    ;   N < 0, length(Refs, Length), I is Length + N + 1, I >= 1, nth1(I, Refs, Found)
    ),
    Ref = Found.

%! mth_ref(+Ref, +Steps, -NewRef) | Arity compatibility | NewRef is the reference Steps terms after Ref in its chain, or before it with a negative Steps. Fails past either end.
mth_ref(Ref, Steps, NewRef) :-
    integer(Steps),
    arity_step_ref(Steps, Ref, Found),
    NewRef = Found.

arity_step_ref(0, Ref, Ref) :- !.
arity_step_ref(Steps, Ref, Found) :-
    Steps > 0, !,
    nref(Ref, Next), Left is Steps - 1,
    arity_step_ref(Left, Next, Found).
arity_step_ref(Steps, Ref, Found) :-
    pref(Ref, Previous), Left is Steps + 1,
    arity_step_ref(Left, Previous, Found).

%! recorded_nth(+Key, +N, ?Term, -Ref) | Arity compatibility | Term is term number N recorded under Key, counted from 1, and Ref its reference.
recorded_nth(Key, N, Term, Ref) :-
    integer(N), N >= 1,
    nth_ref(Key, N, Found),
    instance(Found, Term),
    Ref = Found.

%! recorded_ref(+Ref, +Direction, ?Term, -NewRef) | Arity compatibility | Enumerates on backtracking the terms recorded after Ref in its chain when Direction is 1, and those before it, the nearest first, when it is 0.
recorded_ref(Ref, Direction, Term, NewRef) :-
    (   Direction == 1 -> arity_ref_after(Ref, Found)
    ;   Direction == 0, arity_ref_before(Ref, Found)
    ),
    instance(Found, Term),
    NewRef = Found.

arity_ref_after(Ref, Found) :-
    nref(Ref, Next),
    (   Found = Next ; arity_ref_after(Next, Found) ).

arity_ref_before(Ref, Found) :-
    pref(Ref, Previous),
    (   Found = Previous ; arity_ref_before(Previous, Found) ).

%! recorded_terms(+Key, ?Match, -Terms) | Arity compatibility | Terms is the list of the terms recorded under Key that unify with Match, in the order they were recorded. Match is left as it is. Fails when nothing is recorded under Key.
recorded_terms(Key, Match, Terms) :-
    findall(Term, '$arity_recorded'(Key, Term, _), All),
    All \== [],
    arity_matching(All, Match, Terms).

arity_matching([], _, []).
arity_matching([Term|Rest], Match, Terms) :-
    (   \+ Term \= Match -> Terms = [Term|Others] ; Terms = Others ),
    arity_matching(Rest, Match, Others).

%! sortkey(+Key) | Arity compatibility | Sorts the terms recorded under Key in the standard order. The terms get new references.
sortkey(Key) :-
    findall(Term, '$arity_recorded'(Key, Term, _), Terms),
    (   Terms == [] -> true
    ;   msort(Terms, Sorted),
        eraseall(Key),
        arity_record_all(Sorted, Key)
    ).

arity_record_all([], _).
arity_record_all([Term|Terms], Key) :-
    recordz(Key, Term, _),
    arity_record_all(Terms, Key).

:- dynamic(arity_hash_table/1).

%! defineh(+Table, +Buckets) | Arity compatibility | Declares the hash table Table. Buckets is accepted and not used. Fails when the table exists.
defineh(Table, Buckets) :-
    atom(Table), integer(Buckets), Buckets >= 0,
    \+ arity_hash_table(Table),
    \+ arity_hash(Table, _, _),
    assertz(arity_hash_table(Table)).

%! removeh(+Table, ?Key, ?Term) | Arity compatibility | Removes from the hash table Table the first term under Key that unifies with Term; on backtracking, the next one.
removeh(Table, Key, Term) :-
    nonvar(Table),
    retract(arity_hash(Table, Key, Term)).

% Files by position and by bytes. A character of the file is one byte
% under the default encoding of the mode.

%! seek(+Handle, +Offset, +Method, -NewLocation) | Arity compatibility | Moves the pointer of the file Handle to Offset bytes from its start when Method is `bof`, from its end when it is `eof`, and from where it stands when it is `current`. NewLocation is the new position, counted from 0.
seek(Handle, Offset, Method, NewLocation) :-
    '$arity_seek'(Handle, Offset, Method, NewLocation).

%! see_h(+Handle) | Arity compatibility | Makes the open file Handle the current input.
see_h(Handle) :- catch(set_input(Handle), error(_, _), fail).

%! tell_h(+Handle) | Arity compatibility | Makes the open file Handle the current output.
tell_h(Handle) :- catch(set_output(Handle), error(_, _), fail).

%! stdin(+File, :Goal) | Arity compatibility | Runs Goal once with File as the current input, then puts the input back. Succeeds whatever Goal does, and keeps none of its bindings.
stdin(File, Goal) :-
    seeing(Old), see(File),
    arity_run(Goal),
    seen, see(Old).

%! stdout(+File, :Goal) | Arity compatibility | Runs Goal once with File as the current output, then puts the output back. Succeeds whatever Goal does, and keeps none of its bindings.
stdout(File, Goal) :-
    telling(Old), tell(File),
    arity_run(Goal),
    told, tell(Old).

%! stdinout(+InFile, +OutFile, :Goal) | Arity compatibility | Runs Goal once with InFile as the current input and OutFile as the current output, then puts both back. Succeeds whatever Goal does, and keeps none of its bindings.
stdinout(InFile, OutFile, Goal) :-
    seeing(OldIn), telling(OldOut),
    see(InFile), tell(OutFile),
    arity_run(Goal),
    seen, told, see(OldIn), tell(OldOut).

arity_run(Goal) :-
    (   \+ \+ catch(Goal, _, true) -> true ; true ).

%! p_open(-Handle, +File, +Access) | Arity compatibility | As open/3 with the access `r`, `w`, `a`, `rw` or `ra`, for a File looked for in the working directory and then in the directories of the PATH environment variable. Fails when it is in none.
p_open(Handle, File, Access) :-
    atom(File),
    (   arity_is_file(File) -> Found = File
    ;   '$arity_getenv'('PATH', Path),
        % A semicolon between the directories, or a colon where the system has none.
        atom_codes(Path, PathCodes),
        (   memberchk(59, PathCodes) -> atom_codes(Separator, [59]) ; atom_codes(Separator, [58]) ),
        atomic_list_concat(Directories, Separator, Path),
        member(Directory, Directories), Directory \== '',
        atomic_list_concat([Directory, '/', File], Found),
        arity_is_file(Found) -> true
    ),
    open(Handle, Found, Access).

arity_is_file(File) :- catch(exists_file(File), error(_, _), fail).

%! read_string(+MaxLength, -Text) | Arity compatibility | As read_string/3 from the current input.
read_string(MaxLength, Text) :- read_string(0, MaxLength, Text).

%! read_string(+Handle, +MaxLength, -Text) | Arity compatibility | Text is the atom of the next MaxLength characters of the file Handle, line ends included, or of those that are left. At the end of the file it is ''.
read_string(Handle, MaxLength, Text) :-
    integer(MaxLength), MaxLength >= 0,
    arity_read_up_to(MaxLength, Handle, Codes),
    atom_codes(Read, Codes),
    Text = Read.

arity_read_up_to(0, _, []) :- !.
arity_read_up_to(N, Handle, Codes) :-
    (   get0(Handle, Code) -> Codes = [Code|Rest], N1 is N - 1, arity_read_up_to(N1, Handle, Rest)
    ;   Codes = []
    ).

arity_read_exactly(0, _, []) :- !.
arity_read_exactly(N, Handle, [Code|Rest]) :-
    get0(Handle, Code), N1 is N - 1,
    arity_read_exactly(N1, Handle, Rest).

arity_put_all([], _).
arity_put_all([Code|Codes], Handle) :-
    put(Handle, Code),
    arity_put_all(Codes, Handle).

%! read_int8(+Handle, ?Integer) | Arity compatibility | Integer is the next byte of the file Handle, from 0 to 255. Fails at the end of the file.
read_int8(Handle, Integer) :- get0(Handle, Byte), Integer = Byte.

%! read_int16(+Handle, ?Integer) | Arity compatibility | Integer is the next two bytes of the file Handle, the low one first, from 0 to 65535. Fails at the end of the file.
read_int16(Handle, Integer) :-
    arity_read_exactly(2, Handle, [B0, B1]),
    Value is B0 + (B1 << 8),
    Integer = Value.

%! read_int32(+Handle, ?Integer) | Arity compatibility | Integer is the next four bytes of the file Handle, the low one first, as a signed integer. Fails at the end of the file.
read_int32(Handle, Integer) :-
    arity_read_exactly(4, Handle, [B0, B1, B2, B3]),
    Unsigned is B0 + (B1 << 8) + (B2 << 16) + (B3 << 24),
    arity_signed32(Unsigned, Value),
    Integer = Value.

%! read_float(+Handle, ?Float) | Arity compatibility | Float is the next eight bytes of the file Handle read as a double, the low byte first. Fails at the end of the file.
read_float(Handle, Float) :-
    arity_read_exactly(8, Handle, Bytes),
    '$arity_float_bytes'(Value, Bytes),
    Float = Value.

%! read_ascib(+Handle, ?Text) | Arity compatibility | Text is the atom of the characters that follow a byte with their count in the file Handle.
read_ascib(Handle, Text) :-
    get0(Handle, Length),
    arity_read_exactly(Length, Handle, Codes),
    atom_codes(Read, Codes),
    Text = Read.

%! read_asciw(+Handle, ?Text) | Arity compatibility | Text is the atom of the characters that follow two bytes with their count, the low one first, in the file Handle.
read_asciw(Handle, Text) :-
    arity_read_exactly(2, Handle, [B0, B1]),
    Length is B0 + (B1 << 8),
    arity_read_exactly(Length, Handle, Codes),
    atom_codes(Read, Codes),
    Text = Read.

%! read_asciz(+Handle, ?Text) | Arity compatibility | Text is the atom of the characters of the file Handle up to the next zero byte, which is read too.
read_asciz(Handle, Text) :-
    arity_read_to_zero(Handle, Codes),
    atom_codes(Read, Codes),
    Text = Read.

arity_read_to_zero(Handle, Codes) :-
    get0(Handle, Code),
    (   Code =:= 0 -> Codes = []
    ;   Codes = [Code|Rest], arity_read_to_zero(Handle, Rest)
    ).

%! read_asciz_field(+Handle, +Width, ?Text) | Arity compatibility | Reads Width bytes of the file Handle. Text is the atom of those before the first zero byte.
read_asciz_field(Handle, Width, Text) :-
    integer(Width), Width >= 0,
    arity_read_exactly(Width, Handle, Field),
    arity_before_zero(Field, Codes),
    atom_codes(Read, Codes),
    Text = Read.

arity_before_zero([], []).
arity_before_zero([Code|Rest], Codes) :-
    (   Code =:= 0 -> Codes = []
    ;   Codes = [Code|More], arity_before_zero(Rest, More)
    ).

%! write_int8(+Handle, +Integer) | Arity compatibility | Writes Integer, from 0 to 255, to the file Handle as one byte. Any other integer is written as the two low bytes of it, the high one first.
write_int8(Handle, Integer) :-
    integer(Integer),
    (   Integer >= 0, Integer =< 255 -> put(Handle, Integer)
    ;   High is (Integer >> 8) /\ 255, Low is Integer /\ 255,
        put(Handle, High), put(Handle, Low)
    ).

%! write_int16(+Handle, +Integer) | Arity compatibility | Writes the two low bytes of Integer to the file Handle, the low one first.
write_int16(Handle, Integer) :-
    integer(Integer),
    B0 is Integer /\ 255, B1 is (Integer >> 8) /\ 255,
    put(Handle, B0), put(Handle, B1).

%! write_int32(+Handle, +Integer) | Arity compatibility | Writes the four low bytes of Integer to the file Handle, the low one first.
write_int32(Handle, Integer) :-
    integer(Integer),
    B0 is Integer /\ 255, B1 is (Integer >> 8) /\ 255,
    B2 is (Integer >> 16) /\ 255, B3 is (Integer >> 24) /\ 255,
    put(Handle, B0), put(Handle, B1), put(Handle, B2), put(Handle, B3).

%! write_float(+Handle, +Number) | Arity compatibility | Writes Number to the file Handle as the eight bytes of a double, the low one first.
write_float(Handle, Number) :-
    number(Number),
    '$arity_float_bytes'(Number, Bytes),
    arity_put_all(Bytes, Handle).

%! write_ascib(+Handle, +Text) | Arity compatibility | Writes to the file Handle a byte with the length of the atom Text, up to 255, and then its characters.
write_ascib(Handle, Text) :-
    atom(Text), atom_codes(Text, Codes),
    length(Codes, Length), Length =< 255,
    put(Handle, Length),
    arity_put_all(Codes, Handle).

%! write_asciw(+Handle, +Text) | Arity compatibility | Writes to the file Handle two bytes with the length of the atom Text, the low one first, and then its characters.
write_asciw(Handle, Text) :-
    atom(Text), atom_codes(Text, Codes),
    length(Codes, Length), Length =< 65535,
    B0 is Length /\ 255, B1 is Length >> 8,
    put(Handle, B0), put(Handle, B1),
    arity_put_all(Codes, Handle).

%! write_asciz(+Handle, +Text) | Arity compatibility | Writes the characters of the atom Text to the file Handle. No zero byte is written after them.
write_asciz(Handle, Text) :-
    atom(Text), atom_codes(Text, Codes),
    arity_put_all(Codes, Handle).

%! write_asciz_field(+Handle, +Width, +Text) | Arity compatibility | Writes Width bytes to the file Handle: the characters of the atom Text, cut at Width, and zero bytes after them.
write_asciz_field(Handle, Width, Text) :-
    atom(Text), integer(Width), Width >= 0,
    atom_codes(Text, Codes),
    arity_field(Width, Codes, Field),
    arity_put_all(Field, Handle).

arity_field(0, _, []) :- !.
arity_field(N, [], [0|Rest]) :- !, N1 is N - 1, arity_field(N1, [], Rest).
arity_field(N, [Code|Codes], [Code|Rest]) :- N1 is N - 1, arity_field(N1, Codes, Rest).
