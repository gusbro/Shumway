% The helpers a notebook's author calls (ADR-067 D9): what the reference
% offers as jupyter::Name is jupyter:Name here.
%
% A helper that shows something other than text leaves it for the server as
% additional data of the query's answer ('$jupyter_extra'/2).
%
% doc/3 is the one description of each helper: help/0 prints it, and the
% kernel asks for it to show beside the code.

:- module(jupyter, [print_table/1, print_table/2, print_and_save_table/3,
                    print_variable_bindings/0, print_queries/0, print_queries/1,
                    print_query_time/0, pwd/0, cd/1, import_library/1,
                    print_transition_graph/3, print_transition_graph/4,
                    show_graph/2, show_term/1, '$jupyter_data'/2,
                    help/0, magic/0, version/0, version/4, versions/0,
                    '$jupyter_table'/2, '$jupyter_saved_table'/4, '$jupyter_docs'/1]).

:- use_module(jupyter_session).

:- meta_predicate(print_table(0)).
:- meta_predicate(print_and_save_table(0, *, *)).
:- meta_predicate('$jupyter_table'(0, *)).
:- meta_predicate('$jupyter_saved_table'(0, *, *, *)).

% ----- tables -----

print_table(Goal) :-
    term_variables(Goal, Variables),
    lettered(Variables, 0, Names),
    '$jupyter_table'(Goal, Names).

print_table(Rows, Names) :-
    must_be_rows(Rows),
    (   Names == [], Rows = [Row|_] ->
        lettered(Row, 0, Lettered),
        headers(Lettered, Headers)
    ;   Headers = Names
    ),
    rows_texts(Rows, Headers, Texts),
    table(Headers, Texts).

% '$jupyter_table'(:Goal, +Names): the table of Goal's solutions, the
% columns being the variables of Names, a list of Name=Variable.
'$jupyter_table'(Goal, Names) :-
    shown(Names, Headers, Variables),
    findall(Variables, Goal, Rows),
    rows_texts(Rows, Headers, Texts),
    table(Headers, Texts).

table(Headers, Texts) :-
    header_strings(Headers, Strings),
    '$jupyter_extra'(print_table, obj(['ValuesLists'-Texts, 'VariableNames'-Strings])).

% ----- display -----

% display(+Mime, +Data): Data, a text, shown as the MIME type Mime with the
% answer of the query. Not exported: display/2 is a name a program may want.
display(Mime, Data) :-
    text_atom(Mime, MimeText),
    text_atom(Data, DataText),
    '$jupyter_extra_item'(display_data, obj([mime-str(MimeText), data-str(DataText)])).

text_atom(Text, Atom) :-
    (   var(Text) -> throw(error(instantiation_error, display/2))
    ;   is_list(Text), catch(atom_chars(Chars, Text), error(_, _), fail) -> Atom = Chars
    ;   is_list(Text), catch(atom_codes(Codes, Text), error(_, _), fail) -> Atom = Codes
    ;   atom(Text) -> Atom = Text
    ;   throw(error(type_error(text, Text), display/2))
    ).

print_and_save_table(Goal, Format, File) :-
    term_variables(Goal, Variables),
    lettered(Variables, 0, Names),
    '$jupyter_saved_table'(Goal, Names, Format, File).

% '$jupyter_saved_table'(:Goal, +Names, +Format, +File): as
% '$jupyter_table'/2, and the table goes to File.
'$jupyter_saved_table'(Goal, Names, Format, File) :-
    separator(Format, Separator),
    shown(Names, Headers, Variables),
    findall(Variables, Goal, Rows),
    rows_texts(Rows, Headers, Texts),
    header_strings(Headers, Strings),
    setup_call_cleanup(open(File, write, Stream),
                       write_lines([Strings|Texts], Separator, Stream),
                       close(Stream)),
    '$jupyter_extra'(print_and_save_table,
                     obj(['ValuesLists'-Texts, 'VariableNames'-Strings,
                          'Format'-str(Format), 'File'-str(File)])).

separator(Format, Separator) :-
    (   var(Format) -> throw(error(instantiation_error, print_and_save_table/3))
    ;   Format == csv -> Separator = (',')
    ;   Format == tsv -> Separator = '\t'
    ;   throw(error(domain_error(table_format, Format), print_and_save_table/3))
    ).

write_lines([], _, _).
write_lines([Line|Lines], Separator, Stream) :-
    write_fields(Line, Separator, Stream),
    nl(Stream),
    write_lines(Lines, Separator, Stream).

write_fields([], _, _).
write_fields([str(Text)], Separator, Stream) :-
    !,
    write_field(Text, Separator, Stream).
write_fields([str(Text)|Fields], Separator, Stream) :-
    write_field(Text, Separator, Stream),
    put_char(Stream, Separator),
    write_fields(Fields, Separator, Stream).

% A value with the separator, a quote or a line end in it goes between
% quotes, with its own quotes doubled.
write_field(Text, Separator, Stream) :-
    (   atom(Text) -> atom_chars(Text, Chars) ; Chars = Text ),
    (   member(C, Chars), ( C == Separator ; C == '"' ; C == '\n' ; C == '\r' ) ->
        put_char(Stream, '"'),
        write_quoted(Chars, Stream),
        put_char(Stream, '"')
    ;   format(Stream, "~s", [Chars])
    ).

write_quoted([], _).
write_quoted([C|Cs], Stream) :-
    (   C == '"' -> put_char(Stream, '"'), put_char(Stream, '"')
    ;   put_char(Stream, C)
    ),
    write_quoted(Cs, Stream).

shown([], [], []).
shown([Name=Variable|Names], Headers, Variables) :-
    (   sub_atom(Name, 0, 1, _, '_') -> Headers = Headers1, Variables = Variables1
    ;   Headers = [Name|Headers1], Variables = [Variable|Variables1]
    ),
    shown(Names, Headers1, Variables1).

headers([], []).
headers([Name=_|Names], [Name|Headers]) :- headers(Names, Headers).

header_strings([], []).
header_strings([Header|Headers], [str(Header)|Strings]) :-
    header_strings(Headers, Strings).

% A, B, ... Z, then V26, V27, ...
lettered([], _, []).
lettered([Variable|Variables], N, [Name=Variable|Names]) :-
    (   N < 26 -> Code is 0'A + N, char_code(Name, Code)
    ;   number_chars(N, Digits), atom_chars(Name, ['V'|Digits])
    ),
    N1 is N + 1,
    lettered(Variables, N1, Names).

rows_texts([], _, []).
rows_texts([Row|Rows], Headers, [Texts|More]) :-
    row_texts(Row, Headers, Texts),
    rows_texts(Rows, Headers, More).

% A value still unbound in a solution shows the name of its column.
row_texts([], _, []).
row_texts([Value|Values], Headers, [str(Text)|Texts]) :-
    (   var(Value), Headers = [Header|_] -> atom_chars(Header, Text)
    ;   with_output_to(string(Text), write_term(Value, [quoted(true)]))
    ),
    (   Headers = [_|Rest] -> true ; Rest = [] ),
    row_texts(Values, Rest, Texts).

must_be_rows(Rows) :-
    (   var(Rows) -> throw(error(instantiation_error, print_table/2))
    ;   rows(Rows) -> true
    ;   throw(error(type_error(list_of_lists, Rows), print_table/2))
    ).

rows(Rows) :- Rows == [], !.
rows(Rows) :-
    nonvar(Rows),
    Rows = [Row|More],
    is_list(Row),
    rows(More).

% ----- what the session remembers -----

% Each value as $Var reads it. Its free variables are named _A, _B, ...,
% and the goals that put back their constraints come after the values.
print_variable_bindings :-
    '$jupyter_values'(Pairs),
    pair_values(Pairs, Values),
    copy_term(Values, Copies, Goals),
    term_variables(Copies-Goals, Free),
    free_names(Free, 0, Names),
    print_values(Pairs, Copies, Names),
    print_goals(Goals, Names).

pair_values([], []).
pair_values([_-Value|Pairs], [Value|Values]) :- pair_values(Pairs, Values).

free_names([], _, []).
free_names([Variable|Variables], I, [Name=Variable|Names]) :-
    Code is 0'A + I mod 26,
    char_code(Letter, Code),
    atom_concat('_', Letter, Stem),
    Round is I // 26,
    (   Round =:= 0 -> Name = Stem
    ;   number_codes(Round, Digits),
        atom_codes(Suffix, Digits),
        atom_concat(Stem, Suffix, Name)
    ),
    Next is I + 1,
    free_names(Variables, Next, Names).

print_values([], [], _).
print_values([Name-_|Pairs], [Value|Values], Names) :-
    format("$~w = ", [Name]),
    write_term(Value, [quoted(true), variable_names(Names)]),
    nl,
    print_values(Pairs, Values, Names).

print_goals([], _).
print_goals([Goal|Goals], Names) :-
    write_term(Goal, [quoted(true), variable_names(Names)]),
    nl,
    print_goals(Goals, Names).

print_queries :-
    '$jupyter_queries'(Queries),
    print_texts(Queries).

print_queries(Ids) :-
    (   is_list(Ids) -> true
    ;   throw(error(type_error(list, Ids), print_queries/1))
    ),
    '$jupyter_queries'(Queries),
    of_requests(Queries, Ids, Wanted),
    print_texts(Wanted).

of_requests([], _, []).
of_requests([query(Id, Text, Seconds)|Queries], Ids, Wanted) :-
    (   member(Wanted0, Ids), Wanted0 == Id -> Wanted = [query(Id, Text, Seconds)|Rest]
    ;   Wanted = Rest
    ),
    of_requests(Queries, Ids, Rest).

% One query to a line, as a program that runs them all: a $Var whose Var an
% earlier query of the lines names is written as Var, the variable that
% query bound. Otherwise $Var stays.
print_texts(Queries) :-
    print_texts(Queries, []).

print_texts([], _).
print_texts([query(_, Goal-Names, _)|Queries], Earlier) :-
    as_program(Goal, Names, Earlier, Written),
    write_term(Written, [quoted(true), variable_names(Names)]),
    (   Queries == [] -> format(".~n", []) ; format(",~n", []) ),
    names_of(Names, Earlier, Later),
    print_texts(Queries, Later).

as_program(Term, Names, Earlier, Written) :-
    (   var(Term) -> Written = Term
    ;   Term = $(Variable), var(Variable),
        name_of(Names, Variable, Name), memberchk(Name, Earlier) ->
        Written = Variable
    ;   compound(Term) ->
        Term =.. [Functor|Arguments],
        as_program_all(Arguments, Names, Earlier, WrittenArguments),
        Written =.. [Functor|WrittenArguments]
    ;   Written = Term
    ).

as_program_all([], _, _, []).
as_program_all([Term|Terms], Names, Earlier, [Written|Writtens]) :-
    as_program(Term, Names, Earlier, Written),
    as_program_all(Terms, Names, Earlier, Writtens).

name_of([Name=Named|Names], Variable, Found) :-
    (   Named == Variable -> Found = Name
    ;   name_of(Names, Variable, Found)
    ).

names_of([], Earlier, Earlier).
names_of([Name=_|Names], Earlier, Later) :-
    names_of(Names, [Name|Earlier], Later).

print_query_time :-
    '$jupyter_queries'(Queries),
    (   last_of(Queries, query(_, Goal-Names, Seconds)) ->
        format("Query:   ", []),
        write_term(Goal, [quoted(true), variable_names(Names)]),
        format("~nRuntime: ~w s~n", [Seconds])
    ;   format("No query has run yet.~n", [])
    ).

last_of([Query], Query) :- !.
last_of([_|Queries], Query) :- last_of(Queries, Query).

% ----- tracing -----

% trace(+Goal): the ports of Goal as it runs. Goal runs once, and trace/1
% succeeds whether Goal did or not, as the reference's does.
% The tracer goes on inside the catch/3 and under a name it does not show:
% the trace is of Goal, not of what runs it.
trace(Goal) :-
    (   catch('$jupyter_traced'(Goal), Ball, ( '$jupyter_tracing'(false), throw(Ball) )) -> true
    ;   true
    ),
    '$jupyter_tracing'(false).

'$jupyter_traced'(Goal) :-
    '$jupyter_tracing'(true),
    user:Goal.

% ----- completion -----

% update_completion_data: the names a kernel completes with, as additional
% data of the answer. Each is a head with its arguments lettered: the
% helpers of this module, the predicates the engine documents, the ones the
% session defined and the exports of the modules it loaded.
update_completion_data :-
    findall(jupyter:Name/Arity, doc(Name/Arity, _, _), Helpers),
    '$jupyter_documented'(Documented),
    findall(Indicator, session_predicate(Indicator), Defined),
    append(Documented, Defined, Unsorted),
    sort(Unsorted, Indicators),
    append(Helpers, Indicators, All),
    head_texts(All, Texts),
    '$jupyter_extra'(predicate_atoms, Texts).

% What user defines, and what the modules export: by name where user
% imports it, qualified where a cell has to qualify it to call it. A
% module's private predicates are not offered. The server's own modules are
% left out; the helpers of jupyter are listed above.
session_predicate(Name/Arity) :-
    current_predicate(user:Name/Arity),
    \+ sub_atom(Name, 0, 1, _, '$').
session_predicate(Indicator) :-
    current_module(Module),
    \+ server_module(Module),
    current_predicate(Module:Name/Arity),
    functor(Head, Name, Arity),
    predicate_property(Module:Head, exported),
    (   predicate_property(user:Head, imported_from(Module)) -> Indicator = Name/Arity
    ;   Indicator = Module:Name/Arity
    ).

server_module(user).
server_module(jupyter).
server_module(jupyter_json).
server_module(jupyter_session).
server_module(jupyter_server).

head_texts([], []).
head_texts([Indicator|Indicators], [str(Text)|Texts]) :-
    head(Indicator, Head, Arguments),
    lettered(Arguments, 0, Names),
    with_output_to(string(Text), write_term(Head, [quoted(true), variable_names(Names)])),
    head_texts(Indicators, Texts).

head(Indicator, Head, Arguments) :-
    (   Indicator = Module:Name/Arity -> Head = Module:Plain
    ;   Indicator = Name/Arity, Head = Plain
    ),
    functor(Plain, Name, Arity),
    Plain =.. [_|Arguments].

% ----- the session's directory -----

pwd :-
    working_directory(Directory, Directory),
    format("Working directory: ~q~n", [Directory]).

cd(Directory) :-
    working_directory(_, Directory).

% ----- libraries -----

% import_library(+Spec): the page fetches the collection and keeps it, shared
% with WebShumway (ADR-070, O3). Spec is a dialect, for the library the page
% suggests for it; Dialect:Location; or Location, a URL or a file.
import_library(Spec) :-
    library_spec(Spec, Dialect, Location),
    % The page's reason, with this predicate as the context.
    catch('$jupyter_import_library'(Dialect, Location, Note),
          error(system_error(Why), _),
          throw(error(system_error(Why), import_library/1))),
    format("~s~n", [Note]).

library_spec(Spec, _, _) :-
    var(Spec), !,
    throw(error(instantiation_error, import_library/1)).
library_spec(Dialect:Where, Dialect, Location) :- !,
    library_dialect(Dialect),
    library_location(Where, Location).
library_spec(Spec, Spec, '') :-
    atom(Spec), library_dialect_name(Spec), !.
library_spec(Where, '', Location) :-
    library_location(Where, Location).

library_dialect(Dialect) :-
    (   var(Dialect) -> throw(error(instantiation_error, import_library/1))
    ;   \+ atom(Dialect) -> throw(error(type_error(atom, Dialect), import_library/1))
    ;   library_dialect_name(Dialect) -> true
    ;   throw(error(domain_error(library_dialect, Dialect), import_library/1))
    ).

% The dialects with a library the page suggests.
library_dialect_name(scryer).
library_dialect_name(swi).
library_dialect_name(trealla).

% A URL is the page's to fetch. Anything else names a file, which the page
% reads where the session sees it; a word that is no file was meant as a
% dialect.
library_location(Where, Location) :-
    (   var(Where) -> throw(error(instantiation_error, import_library/1))
    ;   location_atom(Where, Atom) -> true
    ;   throw(error(type_error(text, Where), import_library/1))
    ),
    (   ( sub_atom(Atom, 0, _, _, 'https://') ; sub_atom(Atom, 0, _, _, 'http://') ) ->
        Location = Atom
    ;   absolute_file_name(Atom, Location),
        exists_file(Location) -> true
    ;   \+ sub_atom(Atom, _, _, _, '/'), \+ sub_atom(Atom, _, _, _, '.') ->
        throw(error(domain_error(library_dialect, Atom), import_library/1))
    ;   throw(error(existence_error(source_sink, Atom), import_library/1))
    ).

location_atom(Text, Atom) :- atom(Text), !, Atom = Text.
location_atom(Text, Atom) :- is_list(Text), catch(atom_chars(Atom, Text), _, fail), !.
location_atom(Text, Atom) :- is_list(Text), catch(atom_codes(Atom, Text), _, fail).

% ----- graphs -----

% A graph is DOT text under the answer's print_transition_graph key, written
% as the reference's server writes it; the kernel draws it (ADR-072, D15).

print_transition_graph(Spec, From, To) :-
    transition_graph(true, Spec, From, To, 0, print_transition_graph/3).

print_transition_graph(Spec, From, To, Label) :-
    transition_graph(true, Spec, From, To, Label, print_transition_graph/4).

% show_graph(+NodeSpec, +EdgeSpec): the edges between the nodes NodeSpec
% gives, whose second argument may hold their DOT attributes. An edge
% predicate of arity 2 has no labels; of a greater arity, the second
% argument labels the edge from the first to the last.
show_graph(NodeSpec, EdgeSpec) :-
    graph_spec(EdgeSpec, _, _, Arity, show_graph/2),
    (   Arity =< 2 -> Label = 0 ; Label = 2 ),
    transition_graph(NodeSpec, EdgeSpec, 1, Arity, Label, show_graph/2).

% show_term(+Term): Term as a tree of its subterms.
show_term(Term) :-
    show_graph(jupyter:term_node(_, _, Term), jupyter:term_edge/3).

transition_graph(NodeSpec, EdgeSpec, From, To, Label, Context) :-
    graph_spec(EdgeSpec, Module, Edge, Arity, Context),
    graph_indices(Arity, From, To, Label, Context),
    Edge =.. [_|Args],
    (   NodeSpec == true ->
        Nodes = [], Call = Module:Edge
    ;   graph_spec(NodeSpec, NodeModule, Node, _, Context),
        findall(node(Name, Attributes),
                ( Node =.. [_, Name|Rest], NodeModule:Node, node_attributes(Rest, Attributes) ),
                Found),
        sort(Found, Nodes),
        nth1(From, Args, F),
        nth1(To, Args, T),
        Call = ( member(node(F, _), Nodes), Module:Edge, member(node(T, _), Nodes) )
    ),
    findall(Args, Call, Edges),
    with_output_to(string(Dot), write_graph(Nodes, Edges, From, To, Label)),
    '$jupyter_extra'(print_transition_graph, str(Dot)).

% graph_spec(+Spec, -Module, -Goal, -Arity, +Context): a predicate of user
% (or of Module, as Module:Spec) as Name/Arity, as a name it defines, or as
% a goal whose arguments are passed on.
graph_spec(Spec, _, _, _, Context) :-
    var(Spec), !,
    throw(error(instantiation_error, Context)).
graph_spec(Module:Spec, Module, Goal, Arity, Context) :-
    atom(Module), !,
    graph_spec_in(Module, Spec, Goal, Arity, Context).
graph_spec(Spec, Module, Goal, Arity, Context) :-
    graph_spec_in(user, Spec, Goal, Arity, Context),
    Module = user.

graph_spec_in(_, Name/Arity, Goal, Arity, _) :-
    atom(Name), integer(Arity), Arity > 0, !,
    functor(Goal, Name, Arity).
graph_spec_in(Module, Name, Goal, Arity, _) :-
    atom(Name), current_predicate(Module:Name/Arity), Arity > 0, !,
    functor(Goal, Name, Arity).
graph_spec_in(_, Goal, Goal, Arity, _) :-
    compound(Goal), Goal \= _/_, !,
    functor(Goal, _, Arity).
graph_spec_in(_, Spec, _, _, Context) :-
    throw(error(type_error(predicate_indicator, Spec), Context)).

% The indices of the arguments for an edge's ends, at most Arity, and of its
% label: 0 for none, or an atom that labels every edge.
graph_indices(Arity, From, To, Label, Context) :-
    graph_index(Arity, From, Context),
    graph_index(Arity, To, Context),
    (   atom(Label) -> true
    ;   integer(Label), Label >= 0, Label =< Arity -> true
    ;   throw(error(domain_error(argument_index(0, Arity), Label), Context))
    ).

graph_index(Arity, Index, Context) :-
    (   integer(Index), Index >= 1, Index =< Arity -> true
    ;   throw(error(domain_error(argument_index(1, Arity), Index), Context))
    ).

% The DOT attributes of a node, from Name=Value, Name/Value or Name-Value
% pairs in its second argument.
node_attributes([List|_], Attributes) :-
    findall(Name-Value, ( attribute_pair(Key, Value, List), node_attribute(Key, Name) ), Attributes),
    !.
node_attributes(_, []).

node_attribute(label, label).
node_attribute(color, color).
node_attribute(colour, color).
node_attribute(fillcolor, fillcolor).
node_attribute(shape, shape).
node_attribute(style, style).

attribute_pair(Key, Value, List) :-
    is_list(List),
    member(Pair, List),
    pair(Pair, Key, Value).

pair(Key=Value, Key, Value).
pair(Key/Value, Key, Value).
pair(Key-Value, Key, Value).

write_graph(Nodes, Edges, From, To, Label) :-
    write('digraph {\n'),
    forall(member(node(Name, Attributes), Nodes), write_node(Name, Attributes)),
    forall(member(Args, Edges), write_edge(Args, From, To, Label)),
    write('}').

write_node(_, []) :- !.
write_node(Name, Attributes) :-
    write_quoted(Name), write(' ['),
    write_attributes(Attributes),
    write(']\n').

write_attributes([Name-Value]) :- !,
    format("~w=", [Name]), write_quoted(Value).
write_attributes([Name-Value|Rest]) :-
    format("~w=", [Name]), write_quoted(Value), write(', '),
    write_attributes(Rest).

write_edge(Args, From, To, Label) :-
    nth1(From, Args, F),
    nth1(To, Args, T),
    write('    '), write_quoted(F), write(' -> '), write_quoted(T),
    (   edge_label(Label, Args, Text) ->
        write(' [label='), write_quoted(Text),
        (   edge_style(Label, Args, Color, Style) ->
            write(', color='), write_quoted(Color), write(', style='), write_quoted(Style)
        ;   true
        ),
        write(']')
    ;   true
    ),
    nl.

edge_label(0, _, _) :- !, fail.
edge_label(Label, _, Label) :- atom(Label), !.
edge_label(Index, Args, Text) :-
    nth1(Index, Args, Value),
    (   attribute_pair(label, Text0, Value) -> Text = Text0 ; Text = Value ).

% An edge whose label comes from an argument has a colour and a style: the
% argument's when it is a list that names them.
edge_style(Index, Args, Color, Style) :-
    integer(Index),
    nth1(Index, Args, Value),
    (   ( attribute_pair(colour, C, Value) ; attribute_pair(color, C, Value) ) -> Color = C
    ;   Color = black
    ),
    (   attribute_pair(style, S, Value), line_style(S) -> Style = S
    ;   Style = solid
    ).

line_style(bold).
line_style(dashed).
line_style(dotted).
line_style(invis).
line_style(solid).

% A name or a label in DOT's double quotes. The reference writes the text as
% it is; a double quote or a backslash in it is escaped here, or the graph
% would not read.
write_quoted(Term) :-
    with_output_to(string(Text), write(Term)),
    string_chars(Text, Chars),
    write('"'), forall(member(C, Chars), dot_char(C)), write('"').

dot_char('"') :- !, write('\\"').
dot_char('\\') :- !, write('\\\\').
dot_char(C) :- put_char(C).

% The tree of a term, for show_term/1: its subterms are the nodes, an edge
% goes from a term to each of its arguments.
term_edge(Term, Position, Sub) :-
    nonvar(Term),
    Term =.. [_|Args],
    nth1(Position, Args, Sub).

term_subterm(Term, Term).
term_subterm(Term, Sub) :-
    term_edge(Term, _, Arg),
    term_subterm(Arg, Sub).

term_node(Sub, [shape/Shape, label/Label], Term) :-
    term_subterm(Term, Sub),
    (   var(Sub) -> Shape = ellipse, Label = Sub
    ;   functor(Sub, Label, _),
        (   atom(Sub) -> Shape = egg
        ;   number(Sub) -> Shape = oval
        ;   Shape = rect
        )
    ).

% ----- plots -----

% '$jupyter_data'(:Goal, ?Data): the first solution of Goal binds Data, a
% list of Key-Value pairs: the keys of a matplotlib call. The answer carries
% them as the reference's server does, under show_data; the kernel draws them
% (ADR-072, D15).
'$jupyter_data'(Goal, Data) :-
    once(Goal),
    (   ground(Data), data_object(Data, Json) -> '$jupyter_extra'(show_data, Json)
    ;   throw(error(domain_error(show_data, Data), show_data/1))
    ).

data_object(Pairs, obj(Members)) :-
    is_list(Pairs),
    data_members(Pairs, Members).

data_members([], []).
data_members([Key-Value|Pairs], [Key-Json|Members]) :-
    atom(Key),
    (   Value = [_-_|_] -> data_object(Value, Json)
    ;   data_value(Value, Json)
    ),
    data_members(Pairs, Members).

data_value(Value, Value) :- number(Value), !.
data_value([], []) :- !.
data_value(Value, str(Value)) :- atom(Value), !.
data_value(Values, Json) :-
    is_list(Values),
    data_values(Values, Json).

data_values([], []).
data_values([Value|Values], [Json|Jsons]) :-
    (   Value = [_-_|_] -> data_object(Value, Json) ; data_value(Value, Json) ),
    data_values(Values, Jsons).

% ----- versions -----

version :-
    version(Major, Minor, Patch, _),
    format("Shumway notebook server ~w.~w.~w~n", [Major, Minor, Patch]).

% The server is part of the engine: its version is the engine's, and Status
% is the commit the engine was built from, or release.
version(Major, Minor, Patch, Status) :-
    current_prolog_flag(version_data, Data),
    Data =.. [_, Major, Minor, Patch, Details],
    (   member(git-Commit, Details) -> Status = Commit
    ;   Status = release
    ).

versions :-
    version(Major, Minor, Patch, _),
    format("Shumway Prolog ~w.~w.~w~n", [Major, Minor, Patch]),
    version.

% ----- help -----

help :-
    findall(Text, doc_text(_, Text), Texts),
    print_docs(Texts).

print_docs([]).
print_docs([Text]) :-
    !,
    format("~s~n", [Text]).
print_docs([Text|Texts]) :-
    format("~s~n~n--------------------------------------------------------------------------------~n~n", [Text]),
    print_docs(Texts).

% '$jupyter_docs'(-Pairs): Key-Text for each helper, Key being
% 'jupyter:Name/Arity'.
'$jupyter_docs'(Pairs) :-
    findall(Key-Text, ( doc_text(Name/Arity, Text), doc_key(Name, Arity, Key) ), Pairs).

doc_key(Name, Arity, Key) :-
    with_output_to(string(Chars), format("jupyter:~w/~w", [Name, Arity])),
    atom_chars(Key, Chars).

doc_text(Indicator, Text) :-
    doc(Indicator, Usage, Lines),
    with_output_to(string(Text), ( format("~w~n", [Usage]), print_indented(Lines) )).

print_indented([]).
print_indented([Line|Lines]) :-
    format("~n    ~w", [Line]),
    print_indented(Lines).

doc(halt/0, 'jupyter:halt or halt', [
    'Stops the session.',
    'The next cell starts a new one, with nothing of what this one defined.',
    'Must be the whole query.']).
doc(retry/0, 'jupyter:retry or retry', [
    'Asks the latest query that can still give one for its next solution.',
    'Must be the whole query.']).
doc(help/0, 'jupyter:help', [
    'Prints this description of the predicates of module jupyter.']).
doc(magic/0, 'jupyter:magic', [
    'Prints the description of the cell and line magics.']).
doc(version/0, 'jupyter:version', [
    'Prints the version of the notebook server.']).
doc(version/4, 'jupyter:version(-Major, -Minor, -Patch, -Status)', [
    'The version of the notebook server, which is the engine''s.',
    'Status is the commit the engine was built from, or release.']).
doc(versions/0, 'jupyter:versions', [
    'Prints the versions of the engine and of the notebook server.']).
doc(pwd/0, 'jupyter:pwd', [
    'Prints the working directory of the session.']).
doc(cd/1, 'jupyter:cd(+Directory)', [
    'Changes the working directory of the session.']).
doc(print_transition_graph/4,
    'jupyter:print_transition_graph(+PredSpec, +FromIndex, +ToIndex, +LabelIndex)', [
    'Draws a graph with an edge for each solution of the predicate PredSpec,',
    'Name/Arity or Module:Name/Arity: from its argument FromIndex to its',
    'argument ToIndex, labelled by its argument LabelIndex, or not when',
    'LabelIndex is 0. A label argument that is a list such as',
    '[label/L, color/C, style/S] gives the edge those.']).
doc(print_transition_graph/3,
    'jupyter:print_transition_graph(+PredSpec, +FromIndex, +ToIndex)', [
    'As print_transition_graph/4, with no labels.']).
doc(show_graph/2, 'jupyter:show_graph(+NodeSpec, +EdgeSpec) or show_graph(+NodeSpec, +EdgeSpec)', [
    'Draws the edges of EdgeSpec between the nodes of NodeSpec, two predicates',
    'given as for print_transition_graph/4. A node is the first argument of',
    'NodeSpec; its second may list its DOT attributes, such as',
    '[label/L, shape/box, color/C]. The edges go from the first argument of',
    'EdgeSpec to its last, labelled by its second when it has more than two.']).
doc(show_term/1, 'jupyter:show_term(+Term) or show_term(+Term)', [
    'Draws Term as a tree: a node for each subterm, and an edge from a term',
    'to each of its arguments, labelled by the argument''s position.',
    '%%tree draws the term of the cell.']).
doc(show_data/1, 'jupyter:show_data(+Goal) or show_data(+Goal)', [
    'Draws a plot. Goal binds Data (or _Data) to a list of Key-Value pairs:',
    'type, the kind of plot (plot, scatter, step, stem, ecdf, bar, barh, hist,',
    'pie, stackplot, errorbar, boxplot, eventplot, loglog, semilogx or',
    'semilogy), and the keys of matplotlib''s function of that name, such as',
    'x, y, height, labels, color or title. %%data draws the goal of the cell.',
    'An option that is not drawn is named below the plot.']).
doc(import_library/1, 'jupyter:import_library(+Spec)', [
    'Brings in a collection of libraries: then use_module(library(Name))',
    'loads the libraries in it. Spec is scryer, swi or trealla, for the',
    'library of that system; Dialect:Location; or Location, the URL of a',
    'GitHub directory, of a Prolog file or of a .zip or .tar.gz archive, or',
    'such a file of the session. A collection that is here already is left',
    'as it is. The browser keeps the collections, for every notebook and',
    'for WebShumway.']).
doc(trace/1, 'jupyter:trace(+Goal)', [
    'Prints the calls, exits, retries and failures of Goal as it runs.',
    'Goal runs once, and the query goes on whether it succeeded or failed.']).
doc(update_completion_data/0, 'jupyter:update_completion_data', [
    'Gives the kernel the names it completes with.',
    'Call it after loading code, to complete the names of its predicates.']).
doc(print_variable_bindings/0, 'jupyter:print_variable_bindings', [
    'Prints the latest value each variable of an earlier query was given.',
    'In a query, $Var stands for the latest value of Var.']).
doc(print_queries/0, 'jupyter:print_queries or print_queries', [
    'Prints the queries that had a solution, in the order they ran.']).
doc(print_queries/1, 'jupyter:print_queries(+Ids) or print_queries(+Ids)', [
    'Prints the queries of the cells whose execution counts are in Ids.']).
doc(print_query_time/0, 'jupyter:print_query_time', [
    'Prints the latest query that had a solution and the CPU time it took.']).
doc(display/2, 'jupyter:display(+Mime, +Data)', [
    'Shows Data, a text, as the MIME type Mime: image/svg+xml, text/html,',
    'text/markdown, or a type whose name ends in json, whose Data is the',
    'JSON text. Each call in a query shows one more.']).
doc(print_table/1, 'jupyter:print_table(+Goal) or print_table(+Goal)', [
    'Shows a table with a row for each solution of Goal and a column for',
    'each of its variables. A variable whose name starts with an underscore',
    'gets no column. Called from a program, where variables have no names,',
    'the columns are named A, B and so on.']).
doc(print_table/2, 'jupyter:print_table(+Rows, +Names)', [
    'Shows a table of Rows, a list of lists of values, under the column',
    'names of Names. An empty Names names the columns A, B and so on.']).
doc(print_and_save_table/3, 'jupyter:print_and_save_table(+Goal, +Format, +File) or print_and_save_table(+Goal, +Format, +File)', [
    'As print_table/1, and writes the table to File as well: a line for the',
    'column names and one for each row. Format is csv, with commas between',
    'the values, or tsv, with tabs.']).

magic :-
    forall(magic_line(Line), format("~w~n", [Line])).

magic_line('Cell magic, on the first line of a cell:').
magic_line('').
magic_line('    %%user').
magic_line('        Writes the rest of the cell to NAME.user.pl, for the notebook NAME.ipynb,').
magic_line('        or to user.pl in a console, and loads it').
magic_line('    %%user+').
magic_line('        Appends the rest of the cell to that file and loads it').
magic_line('    %%file FILE').
magic_line('        Writes the rest of the cell to FILE and loads it').
magic_line('    %%file+ FILE').
magic_line('        Appends the rest of the cell to FILE and loads it').
magic_line('    %%load FILE').
magic_line('        The same as %%file FILE').
magic_line('    %%save FILE').
magic_line('        Writes the rest of the cell to FILE').
magic_line('').
magic_line('    %%table').
magic_line('        Shows each query of the cell as the table of its solutions').
magic_line('    %%csv FILE').
magic_line('        As %%table, and writes the table to FILE with commas between the values').
magic_line('    %%tsv FILE').
magic_line('        As %%table, and writes the table to FILE with tabs between the values').
magic_line('').
magic_line('    %%highlight').
magic_line('        Shows the cell as code, without running it').
magic_line('    %%tree').
magic_line('        Draws each term of the cell as a tree, as show_term/1').
magic_line('    %%data').
magic_line('        Draws the plot the goal of the cell gives, as show_data/1').
magic_line('').
magic_line('Line magic, as the whole cell:').
magic_line('').
magic_line('    %bindings').
magic_line('        Prints the latest value of each variable of earlier queries').
magic_line('    %queries').
magic_line('        Prints the queries that had a solution').
magic_line('    %pwd').
magic_line('        Prints the working directory of the session').
magic_line('    %help').
magic_line('        Prints the description of the predicates of module jupyter').
magic_line('    %versions').
magic_line('        Prints the versions of the engine and of the notebook server').
magic_line('    %flags').
magic_line('        Shows a table of the Prolog flags and their values').
magic_line('    %magic').
magic_line('        Prints this description').
