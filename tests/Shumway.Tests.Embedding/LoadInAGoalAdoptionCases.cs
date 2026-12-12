using System.Collections.Generic;

namespace Shumway.Tests.Embedding;

/// <summary>The cases of a goal that loads and the queries after it, shared by
/// the battery of the interpreter and Tier-1 and by the wasm tier's.</summary>
internal static class LoadInAGoalAdoptionCases
{
    /// <summary>A case. Files are name, text pairs; <c>$/</c> names the case's
    /// directory. The start files are consulted before any query; the goal
    /// consults the loaded ones in order and answers <c>Probe</c>, which
    /// binds <c>R</c>. The next query answers <c>Probe</c>; then each query of
    /// <c>Then</c> runs, and <c>Probe</c> again once <c>Warm</c> has run until
    /// its promotions settle. The reference consults every file before its
    /// first query. A case not <c>Adopted</c> lays the program out after the
    /// goal. The queries of <c>Before</c> run before the goal, each until its
    /// promotions settle: the load finds their code compiled. The reference
    /// runs them after its files. <c>Load</c>, when given, is the goal that
    /// loads the files, which the reference runs as a directive.</summary>
    internal sealed record Adoption(
        string[] Files, string[] Start, string[] Loaded, string Probe, string Warm, string[] Then,
        bool Adopted = true, string[]? Before = null, string? Load = null);

    internal static readonly Dictionary<string, Adoption> Cases = new()
    {
        // A predicate new to user, which the goal calls.
        ["a_new_predicate_the_goal_calls"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"r(1).
r(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, r(X), R)", @"r(_)",
            System.Array.Empty<string>()),

        // A predicate new to user, called by code linked before the load.
        ["a_new_predicate_code_linked_before_calls"] = new(
            new[] { "base.pl", @"old(X) :- foo(X).", "extra.pl", @"foo(new)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, old(X), R)", @"old(_)",
            System.Array.Empty<string>()),

        // Clauses added to a predicate of another file: its entry leads to
        // the new version.
        ["clauses_added_to_a_predicate_of_another_file"] = new(
            new[] { "base.pl", @"q(1).
p(X) :- q(X).", "extra.pl", @"q(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, p(X), R)", @"p(_)",
            System.Array.Empty<string>()),

        // User defines a name a library defines: the code that called the
        // library's calls user's, and so does the next query's own call.
        ["user_defines_a_library_name"] = new(
            new[] { "base.pl", @"run(R) :- last([a, b], R).", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"run(A), last([a, b], B), R = A-B", @"run(_)",
            System.Array.Empty<string>()),

        // Two loads in one goal, the second extending what the first defined.
        ["two_loads_the_second_extends_the_first"] = new(
            new[] { "base.pl", @"x.", "one.pl", @"s(1).", "two.pl", @"s(2)." },
            new[] { "base.pl" }, new[] { "one.pl", "two.pl" }, @"findall(X, s(X), R)", @"s(_)",
            System.Array.Empty<string>()),

        // A predicate indexed on its first argument: its switch tables.
        ["an_indexed_predicate"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"k(a, 1).
k(b, 2).
k(c, 3).
k(d, 4).
k(e, 5).
k(f, 6)." },
            new[] { "base.pl" }, new[] { "extra.pl" },
            @"findall(V, k(c, V), A), findall(K-V, k(K, V), B), R = A/B", @"k(c, _)",
            System.Array.Empty<string>()),

        // The program is laid out again later, from a product that is not the
        // one the adoption kept: what the goal loaded stays.
        ["laid_out_again_by_jit_compile_off"] = new(
            new[] { "base.pl", @"q(1).
p(X) :- q(X).", "extra.pl", @"q(2).
r(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, (p(X) ; r(X)), R)", @"p(_)",
            new[] { @"jit_compile(off), R = off" }),

        // A later goal creates a dynamic predicate: its trampoline joins the
        // layout the adoption kept.
        ["a_dynamic_predicate_a_later_goal_creates"] = new(
            new[] { "base.pl", @"q(1).
p(X) :- q(X).", "extra.pl", @"q(2).
r(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, (p(X) ; r(X)), R)", @"p(_)",
            new[] { @"assertz(nd(1)), R = ok", @"findall(X, nd(X), R)" }),

        // A later goal asserts a rule whose body takes a helper, which the
        // next setup derives again: a new product, laid out with both links.
        ["a_rule_with_a_helper_a_later_goal_asserts"] = new(
            new[] { "base.pl", @"q(1).
p(X) :- q(X).", "extra.pl", @"q(2).
r(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, (p(X) ; r(X)), R)", @"p(_)",
            new[] { @"assertz((h(X) :- catch(p(X), _, fail))), R = ok", @"findall(X, h(X), R)",
                @"findall(X, (p(X) ; r(X)), R)" }),

        // An expansion hook of the file rewrites the clauses after it once
        // the file is in place: the pass links its predicates again, and the
        // queries it makes lay the program out.
        ["a_term_expansion_of_the_file_rewrites_its_clauses"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"term_expansion(v(X), v(Y)) :- X < 5, Y is X * 10.
v(1).
v(2).
w(X) :- v(X)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, w(X), R)", @"w(_)",
            System.Array.Empty<string>(), Adopted: false),

        // A hook defined before expands the file's clauses as it is read:
        // the queries it makes find the program as the load left it so far.
        ["a_term_expansion_defined_before_expands_the_file"] = new(
            new[] { "base.pl", @"term_expansion(u(X), u(Y)) :- X < 5, Y is X * 100.
x.", "extra.pl", @"u(1).
u(2).
w(X) :- u(X)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, w(X), R)", @"w(_)",
            System.Array.Empty<string>(), Adopted: false),

        // The file's hook adds to one defined before, and rewrites the
        // clauses after it once the file is in place.
        ["a_term_expansion_of_the_file_adds_to_one_defined_before"] = new(
            new[] { "base.pl", @"term_expansion(u(X), u(Y)) :- X < 5, Y is X * 100.
x.", "extra.pl", @"term_expansion(v(X), v(Y)) :- X < 5, Y is X * 10.
v(1).
v(2).
w(X) :- v(X)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, w(X), R)", @"w(_)",
            System.Array.Empty<string>(), Adopted: false),

        // A public that a module compiled before the load calls: the module
        // took the name for its own then, and is transformed again.
        ["a_public_a_module_compiled_before_calls"] = new(
            new[] { "base.pl", @":- module(calls_later, [call_later/1]).
call_later(X) :- later(X).", "extra.pl", @":- module(defines_later).
:- public later/1.
later(1).
later(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, call_later(X), R)", @"call_later(_)",
            System.Array.Empty<string>(), Adopted: false),

        // The same, with the caller compiled before the load.
        ["a_public_a_module_compiled_and_run_before_calls"] = new(
            new[] { "base.pl", @":- module(ran_before, [call_later2/1]).
call_later2(X) :- later2(X).", "extra.pl", @":- module(defines_later2).
:- public later2/1.
later2(1).
later2(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, call_later2(X), R)", @"call_later2(_)",
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"call_later2(_)" }),

        // A module the goal loads, whose exports user imports.
        ["a_module_user_imports"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @":- module(shapes, [side/2]).
side(square, 4).
side(triangle, 3).
inner(X) :- side(X, _)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(S-N, side(S, N), R)", @"side(_, _)",
            System.Array.Empty<string>()),

        // The module's exports called by code linked before the load.
        ["a_module_whose_export_code_linked_before_calls"] = new(
            new[] { "base.pl", @"sides(R) :- findall(N, side(_, N), R).", "extra.pl", @":- module(shapes2, [side/2]).
side(square, 4).
side(triangle, 3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"sides(R)", @"sides(_)",
            System.Array.Empty<string>(), Before: new[] { @"sides(_)" }),

        // An export with the name of a library predicate that code of user
        // linked and compiled before calls: user's import hides the library's.
        ["a_module_whose_export_hides_a_library_name"] = new(
            new[] { "base.pl", @"run(R) :- last([a, b], R).", "extra.pl", @":- module(mylast, [last/2]).
last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"run(A), last([a, b], B), R = A-B", @"run(_)",
            System.Array.Empty<string>(), Before: new[] { @"run(_)" }),

        // A module loaded again from another file, without one of its
        // predicates and with another changed.
        ["a_module_loaded_again_without_a_predicate"] = new(
            new[] { "base.pl", @"x.", "one.pl", @":- module(turns, [turn/1, gone/1]).
turn(1).
gone(1).", "two.pl", @":- module(turns, [turn/1]).
turn(2).
turn(3)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl" },
            @"findall(X, turn(X), A), (catch(gone(_), _, fail) -> G = yes ; G = no), R = A-G", @"turn(_)",
            System.Array.Empty<string>()),

        // A file that imports a library, and calls what it imports.
        ["a_file_that_imports_a_library"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @":- use_module(library(lists)).
ends(L, X) :- last(L, X)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"ends([a, b, c], R)", @"ends([a], _)",
            System.Array.Empty<string>()),

        // A meta-predicate the load declares, called by code linked before.
        ["a_meta_predicate_declared_by_the_load"] = new(
            new[] { "base.pl", @"twice_of(X, R) :- findall(X, twice(member(X, [a, b])), R).", "extra.pl", @":- meta_predicate twice(0).
twice(G) :- call(G).
twice(G) :- call(G)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"twice_of(_, R)", @"twice_of(_, _)",
            System.Array.Empty<string>(), Adopted: false),

        // Clauses the file gives another module.
        ["clauses_for_another_module"] = new(
            new[] { "base.pl", @":- module(store, [stored/1]).
stored(X) :- item(X).
item(1).", "extra.pl", @"store:item(2).
store:more(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" },
            @"findall(X, stored(X), A), findall(X, store:more(X), B), R = A-B", @"stored(_)",
            System.Array.Empty<string>(), Adopted: false),

        // A static predicate the load declares dynamic and adds to.
        ["a_static_predicate_declared_dynamic"] = new(
            new[] { "base.pl", @"seen(1).
all_seen(R) :- findall(X, seen(X), R).", "extra.pl", @":- dynamic seen/1.
seen(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_seen(R)", @"all_seen(_)",
            new[] { @"assertz(seen(3)), R = ok", @"all_seen(R)" }),

        // A dynamic predicate the load declares, with clauses.
        ["a_dynamic_predicate_with_clauses"] = new(
            new[] { "base.pl", @"all_kept(R) :- findall(X, kept(X), R).", "extra.pl", @":- dynamic kept/1.
kept(1).
kept(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_kept(R)", @"all_kept(_)",
            new[] { @"assertz(kept(3)), R = ok", @"all_kept(R)" }),

        // A dynamic rule that calls a library's name, which the load defines
        // for user: its view is compiled again.
        ["a_dynamic_rule_whose_callee_the_load_defines"] = new(
            new[] { "base.pl", @":- dynamic pick/1.
pick(R) :- last([a, b], R).", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"pick(R)", @"pick(_)",
            System.Array.Empty<string>()),

        // A file that loads another: a load inside a load.
        ["a_file_that_loads_another"] = new(
            new[] { "base.pl", @"x.", "inner.pl", @"deep(1).
deep(2).", "extra.pl", @":- consult('$/inner.pl').
shallow(X) :- deep(X)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, shallow(X), R)", @"shallow(_)",
            System.Array.Empty<string>()),

        // A file loaded again by the goal, as it was.
        ["a_file_of_user_consulted_again"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"n(1).
n(2)." },
            new[] { "base.pl", "extra.pl" }, new[] { "extra.pl" }, @"findall(X, n(X), R)", @"n(_)",
            System.Array.Empty<string>()),

        // ---- a module loaded again ----

        // The same file again, as it was.
        ["a_module_consulted_again"] = new(
            new[] { "base.pl", @"x.", "mod.pl", @":- module(again, [val/1]).
val(1).
val(2)." },
            new[] { "base.pl", "mod.pl" }, new[] { "mod.pl" }, @"findall(X, val(X), R)", @"val(_)",
            System.Array.Empty<string>(), Before: new[] { @"val(_)" }),

        // An export that goes, called by code of user linked and compiled
        // before the load.
        ["a_withdrawn_export_code_of_user_calls"] = new(
            new[] { "base.pl", @"uses(R) :- catch((gone(X), R = got(X)), error(E, _), R = E).", "one.pl", @":- module(wd, [turn/1, gone/1]).
turn(1).
gone(1).", "two.pl", @":- module(wd, [turn/1]).
turn(2)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl" }, @"uses(R)", @"uses(_)",
            System.Array.Empty<string>(), Before: new[] { @"uses(_)" }),

        // A predicate of the module that its own code calls changes its
        // clauses; another one goes.
        ["a_changed_predicate_the_module_calls"] = new(
            new[] { "base.pl", @"x.", "one.pl", @":- module(chg, [all/1, helper_gone/1]).
all(R) :- findall(X, item(X), R).
item(1).
item(2).
helper_gone(X) :- item(X).", "two.pl", @":- module(chg, [all/1]).
all(R) :- findall(X, item(X), R).
item(7)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl" },
            @"all(A), (catch(helper_gone(_), _, fail) -> G = yes ; G = no), R = A-G", @"all(_)",
            System.Array.Empty<string>(), Before: new[] { @"all(_)" }),

        // An indexed predicate that comes back with one clause.
        ["an_indexed_predicate_loaded_again_with_one_clause"] = new(
            new[] { "base.pl", @"x.", "one.pl", @":- module(idx, [k/2]).
k(a, 1).
k(b, 2).
k(c, 3).
k(d, 4).
k(e, 5).
k(f, 6).", "two.pl", @":- module(idx, [k/2]).
k(c, 30)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl" },
            @"findall(K-V, k(K, V), A), findall(V, k(c, V), B), findall(V, k(a, V), C), R = A/B/C", @"k(c, _)",
            System.Array.Empty<string>(), Before: new[] { @"k(c, _)" }),

        // A predicate the module gains, which code of user linked before
        // calls and found undefined.
        ["a_predicate_the_module_gains"] = new(
            new[] { "base.pl", @"uses(R) :- catch((fresh(X), R = got(X)), error(E, _), R = E).", "one.pl", @":- module(gain, [old/1]).
old(1).", "two.pl", @":- module(gain, [old/1, fresh/1]).
old(1).
fresh(2)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl" }, @"uses(R)", @"uses(_)",
            System.Array.Empty<string>(), Before: new[] { @"uses(_)" }),

        // Loaded twice by the goal: a predicate goes, and comes back with
        // other clauses.
        ["a_predicate_that_goes_and_comes_back_in_one_goal"] = new(
            new[] { "base.pl", @"x.", "one.pl", @":- module(back, [keep/1, wander/1]).
keep(1).
wander(a).
wander(b).", "two.pl", @":- module(back, [keep/1]).
keep(2).", "three.pl", @":- module(back, [keep/1, wander/1]).
keep(3).
wander(c)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl", "three.pl" },
            @"findall(X, keep(X), A), findall(X, wander(X), B), R = A-B", @"keep(_), wander(_)",
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"keep(_)", @"wander(_)" }),

        // Loaded twice by the goal: a predicate changes, and then goes.
        ["a_predicate_that_changes_and_goes_in_one_goal"] = new(
            new[] { "base.pl", @"x.", "one.pl", @":- module(leave, [keep/1, fade/1]).
keep(1).
fade(a).", "two.pl", @":- module(leave, [keep/1, fade/1]).
keep(2).
fade(b).
fade(c).", "three.pl", @":- module(leave, [keep/1]).
keep(3)." },
            new[] { "base.pl", "one.pl" }, new[] { "two.pl", "three.pl" },
            @"findall(X, keep(X), A), catch(findall(X, fade(X), B), error(E, _), B = E), R = A-B", @"keep(_), fade(_)",
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"keep(_)", @"fade(_)" }),

        // ---- a static predicate turned dynamic ----

        // Its callers compiled before the load.
        ["a_static_predicate_declared_dynamic_callers_compiled"] = new(
            new[] { "base.pl", @"seen(1).
all_seen(R) :- findall(X, seen(X), R).", "extra.pl", @":- dynamic seen/1.
seen(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_seen(R)", @"all_seen(_)",
            new[] { @"retract(seen(1)), R = ok", @"all_seen(R)", @"assertz(seen(9)), R = ok", @"all_seen(R)" },
            Before: new[] { @"all_seen(_)", @"seen(_)" }),

        // Declared dynamic with no clause added.
        ["a_static_predicate_declared_dynamic_and_no_clause"] = new(
            new[] { "base.pl", @"seen(1).
seen(2).
all_seen(R) :- findall(X, seen(X), R).", "extra.pl", @":- dynamic seen/1.
other(1)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_seen(R)", @"all_seen(_)",
            new[] { @"retract(seen(1)), R = ok", @"all_seen(R)" },
            Before: new[] { @"all_seen(_)" }),

        // A caller that calls it directly, compiled before the load with the
        // predicate itself; clauses come and go after.
        ["a_static_predicate_declared_dynamic_called_directly"] = new(
            new[] { "base.pl", @"seen(1).
seen(2).
first_seen(X) :- seen(X), X > 0.", "extra.pl", @":- dynamic seen/1.
seen(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, first_seen(X), R)", @"first_seen(_), seen(_)",
            new[] { @"asserta(seen(0)), retract(seen(2)), assertz(seen(4)), R = ok", @"findall(X, first_seen(X), R)",
                @"findall(X, seen(X), R)" },
            Before: new[] { @"first_seen(_)", @"seen(_)" }),

        // The program is laid out again later, and its tier changes.
        ["a_static_predicate_declared_dynamic_then_laid_out_again"] = new(
            new[] { "base.pl", @"seen(1).
seen(2).
first_seen(X) :- seen(X), X > 0.", "extra.pl", @":- dynamic seen/1.
seen(3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(X, first_seen(X), R)", @"first_seen(_), seen(_)",
            new[] { @"jit_compile(off), R = off", @"findall(X, first_seen(X), R)", @"assertz(seen(4)), R = ok",
                @"findall(X, first_seen(X), R)", @"jit_compile(on), R = on", @"retract(seen(1)), R = ok" },
            Before: new[] { @"first_seen(_)", @"seen(_)" }),

        // One load of the goal defines it, the next turns it dynamic.
        ["a_predicate_one_load_defines_and_the_next_declares_dynamic"] = new(
            new[] { "base.pl", @"x.", "one.pl", @"made(1).
made(2).
all_made(R) :- findall(X, made(X), R).
first_made(X) :- made(X), X > 0.", "two.pl", @":- dynamic made/1.
made(3)." },
            new[] { "base.pl" }, new[] { "one.pl", "two.pl" }, @"all_made(R)", @"all_made(_), first_made(_), made(_)",
            new[] { @"retract(made(1)), assertz(made(4)), R = ok", @"all_made(R)", @"findall(X, first_made(X), R)" }),

        // ---- a dynamic predicate's view compiled again ----

        // The rule was asserted by a query, and has run.
        ["an_asserted_rule_whose_callee_the_load_defines"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"pick(R)", @"pick(_)",
            new[] { @"assertz((pick(R) :- last([c, d], R0), R = again(R0))), R = ok", @"findall(X, pick(X), R)" },
            Before: new[] { @"assertz((pick(R) :- last([a, b], R)))", @"pick(_)" }),

        // A dynamic rule compiled and run before the load, in a module, that
        // calls a name of user the load defines; the rule is extended after.
        ["a_dynamic_rule_run_before_whose_callee_the_load_defines"] = new(
            new[] { "base.pl", @":- dynamic choose/1.
choose(R) :- last([a, b], R).
choose(R) :- last([c], R0), R = second(R0).
chosen(R) :- findall(X, choose(X), R).", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"chosen(R)", @"chosen(_), choose(_)",
            new[] { @"assertz((choose(R) :- last([z], R0), R = third(R0))), R = ok", @"chosen(R)",
                @"retract((choose(second(_)) :- _)), R = ok", @"chosen(R)" },
            Before: new[] { @"chosen(_)", @"choose(_)" }),
    };
}
