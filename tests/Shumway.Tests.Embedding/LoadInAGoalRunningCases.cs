using System.Collections.Generic;

namespace Shumway.Tests.Embedding;

/// <summary>The cases of code running at a load, shared by the battery of
/// the interpreter and Tier-1 and by the wasm tier's.</summary>
internal static class LoadInAGoalRunningCases
{
    /// <summary>A case of code that runs while the load happens: the goal's
    /// own body, or a caller's frame. <c>Goal</c> loads and then answers
    /// <c>R</c>; <c>Next</c> answers it in the query after; a cold engine
    /// consults the start files, runs <c>Load</c> as a query of its own and
    /// then <c>Next</c>. In the Tier-1 run, <c>Warm</c> runs before the goal
    /// until <c>Compiled</c> is on Tier-1.</summary>
    internal sealed record Running(
        string[] Files, string[] Start, string Load, string Goal, string Next,
        string Warm, string? Compiled);

    internal const string LoadExtra = @"consult('$/extra.pl')";

    internal static readonly Dictionary<string, Running> Cases = new()
    {
        // The goal's own body calls a name the load defines.
        ["the_goal_itself"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, LoadExtra + @", last([a, b], R)", @"last([a, b], R)",
            @"true", null),

        // A caller loads, then calls a name the load defines.
        ["a_caller_that_loads"] = new(
            new[] { "base.pl", @"
run(R, Load) :- ( Load == yes -> " + LoadExtra + @" ; true ), last([a, b], R).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A caller that copied a wrapper in (MetaWrapperUnfold) waits in the
        // copy while the load gives the wrapper a clause: it goes on with its
        // copy, and the code it calls after calls the wrapper.
        ["a_caller_waiting_in_a_wrapper_the_load_changes"] = new(
            new[] { "base.pl", @"
w(C, T) :- (C -> T ; true).
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N).
run(R, Load) :- w(true, load(Load)), n(R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"w(_, _)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // Another file declares a meta-predicate a compiled caller calls: its
        // goal argument runs in the caller's module (ADR-056).
        ["a_caller_of_a_meta_predicate_another_file_declares"] = new(
            new[] { "m.pl", @"
:- module(m, [mp/1]).
mp(G) :- call(G).
g(m).",
                "c.pl", @"
:- module(c, [t/1]).
:- use_module('$/m.pl').
g(c).
t(X) :- mp(g(X)).",
                "base.pl", @"
:- use_module('$/c.pl').
run(R, Load) :- load(Load), t(R).
load(yes) :- consult('$/d.pl').
load(no).",
                "d.pl", @":- meta_predicate m:mp(0)." },
            new[] { "base.pl" }, @"consult('$/d.pl')", @"run(R, yes)", @"run(R, no)",
            @"t(_)", "c:t/1"),

        // A caller's frame waits in a call that loads.
        ["a_caller_waiting_in_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- load(Load), last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, the program's predicates named with a leading '$': only the
        // names with the engine's prefix are generated (ADR-059, amendment).
        ["a_caller_named_with_a_dollar_waiting_in_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- '$run'(R, Load).
'$run'(R, Load) :- '$load_it'(Load), last([a, b], R).
'$load_it'(yes) :- " + LoadExtra + @".
'$load_it'(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:$run/2"),

        // And one named with a kind and a number.
        ["a_caller_named_as_a_helper_was_waiting_in_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- '$cutb_900000'(R, Load).
'$cutb_900000'(R, Load) :- '$load_it'(Load), last([a, b], R).
'$load_it'(yes) :- " + LoadExtra + @".
'$load_it'(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:$cutb_900000/2"),

        // A caller waits in two loads. The first defines a name its helper
        // calls: the helper is linked again, its entry becomes a trampoline,
        // and the asserts take the bytes of its old code. The second defines
        // a name the caller calls, whose old code calls that entry.
        ["a_second_load_after_the_callers_helper_moved"] = new(
            new[] { "base.pl", @"
:- dynamic(d/2).
q(1).
run(R, Load) :-
    first(Load),
    ( m1(X), q(X), q(_), q(_) ; X = none, q(_), q(_), q(_) ),
    second(Load), m2(X), R = X.
first(yes) :- consult('$/extra.pl'), fill.
first(no).
second(yes) :- consult('$/more.pl').
second(no).
fill :- forall(between(1, 60, I), assertz(d(I, I))).",
                "extra.pl", @"m1(_).",
                "more.pl", @"m2(_)." },
            new[] { "base.pl" }, LoadExtra + @", fill, consult('$/more.pl')",
            @"run(R, yes)", @"run(R, no)", @"true", null),

        // The same, the name imported by the load.
        ["a_caller_waiting_in_a_load_that_imports"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
run(R, Load) :- load(Load), catch(lp(R), error(E, _), R = err(E)).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @":- use_module('$/lib.pl')." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The goal's own body loads a module, calls a name it imports and
        // calls the module by name: that call was compiled before the module
        // existed, and resolves as it runs.
        ["the_goal_itself_imports_and_calls_the_module_by_name"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"x." },
            new[] { "base.pl" }, @"use_module('$/lib.pl')",
            @"use_module('$/lib.pl'), lp(A), lib:lp(B), R = A-B", @"lp(A), lib:lp(B), R = A-B",
            @"true", null),

        // The same, the call by name in a helper of the goal.
        ["the_goal_itself_imports_and_collects_from_the_module_by_name"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"x." },
            new[] { "base.pl" }, @"use_module('$/lib.pl')",
            @"use_module('$/lib.pl'), lp(_), findall(X, lib:lp(X), R)", @"lp(_), findall(X, lib:lp(X), R)",
            @"true", null),

        // The module's name qualifies goals no module defines: a control
        // construct, a goal the compiler lowers in line, an ISO builtin.
        // They compile the same before the module is loaded and after.
        ["the_goal_itself_imports_and_qualifies_goals_no_module_defines"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"x." },
            new[] { "base.pl" }, @"use_module('$/lib.pl')",
            @"use_module('$/lib.pl'), lp(A), lib:true, lib:(X = A), lib:(N is 1 + 2), lib:atom_length(abc, L), lib:call(lp(B)), lib:call(lp, C), R = r(A, X, N, L, B, C)",
            @"lp(A), lib:true, lib:(X = A), lib:(N is 1 + 2), lib:atom_length(abc, L), lib:call(lp(B)), lib:call(lp, C), R = r(A, X, N, L, B, C)",
            @"true", null),

        // The module's name qualifies a builtin a module may define its
        // own of: the old call resolves it as it runs.
        ["the_goal_itself_imports_and_qualifies_a_builtin_a_module_may_define"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"x." },
            new[] { "base.pl" }, @"use_module('$/lib.pl')",
            @"use_module('$/lib.pl'), lp(A), lib:between(1, 1, N), lib:length([a, b], L), R = r(A, N, L)",
            @"lp(A), lib:between(1, 1, N), lib:length([a, b], L), R = r(A, N, L)",
            @"true", null),

        // A caller's frame waits in the use_module, and a helper of the
        // caller makes the two calls.
        ["a_caller_waiting_in_a_use_module_calls_the_module_by_name"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
run(R, Load) :- load(Load), catch((lp(A), lib:lp(B), R = A-B), error(E, _), R = err(E)).
load(yes) :- use_module('$/lib.pl').
load(no)." },
            new[] { "base.pl" }, @"use_module('$/lib.pl')", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The goal's own body imports a name that named another module's
        // public predicate, then calls it.
        ["the_goal_itself_imports_over_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"x." },
            new[] { "g.pl", "base.pl" }, @"use_module('$/lib.pl')", @"use_module('$/lib.pl'), lp(R)",
            @"lp(R)", @"true", null),

        // A caller's frame waits in a use_module of that name.
        ["a_caller_waiting_in_a_use_module_over_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
run(R, Load) :- load(Load), lp(R).
load(yes) :- use_module('$/lib.pl').
load(no)." },
            new[] { "g.pl", "base.pl" }, @"use_module('$/lib.pl')", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same through a load that imports it.
        ["a_caller_waiting_in_a_consult_over_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
run(R, Load) :- load(Load), lp(R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @":- use_module('$/lib.pl')." },
            new[] { "g.pl", "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A caller's frame waits in a load that gives clauses to the
        // predicate it calls next.
        ["a_caller_waiting_in_a_load_that_adds_clauses"] = new(
            new[] { "base.pl", @"
p(1).
run(X, Load) :- load(Load), p(X).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"findall(X, run(X, yes), R)", @"findall(X, run(X, no), R)",
            @"run(_, no)", "user:run/2"),

        // A caller's frame waits in a load that makes the predicate it calls
        // next nondeterministic, and cuts after it.
        ["a_caller_waiting_in_a_load_cuts_after_a_changed_predicate"] = new(
            new[] { "base.pl", @"
p(1).
run(X, Load) :- load(Load), p(X), !.
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"findall(X, run(X, yes), R)", @"findall(X, run(X, no), R)",
            @"run(_, no)", "user:run/2"),

        // The load runs in an if-then-else's condition, whose commit is the
        // next goal after it, and adds clauses to what the caller calls after.
        ["a_caller_waiting_in_a_load_inside_a_condition"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- (load(Load) -> true ; true), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same inside a double negation.
        ["a_caller_waiting_in_a_load_inside_a_double_negation"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- \+ \+ load(Load), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The builtin that loads is a goal of the condition.
        ["a_builtin_that_loads_inside_a_condition"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- (Load == yes, " + LoadExtra + @" -> true ; true), findall(X, p(X), R).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // One branch of a soft-cut if-then-else, compiled in the clause, loads;
        // the other calls a builtin. The cut after the join follows either.
        ["a_cut_after_a_branch_that_loaded"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- (Load == yes *-> load(Load) ; atom_length(Load, _)), !, findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // After the load, a unification fails into the choice point the old
        // code pushed after it: the backtrack keeps the load's mark.
        ["a_backtrack_after_the_load_into_the_old_code"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- load(Load), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @", (yes = no *-> true ; true).
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The caller waits in the load inside a soft-cut condition, whose else
        // choice point goes to the interpreter: the region code that pushed it
        // is shared with predicates the load changed.
        ["a_soft_cut_condition_waiting_in_the_load"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- (load(Load), Load = no *-> true ; true), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The caller calls the load through call/1 of a goal built as it
        // runs: the continuation after a meta-call is a point too.
        ["a_caller_waiting_in_a_load_it_calls_by_call_1"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- G = load(Load), call(G), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A goal a binding wakes loads code in the drain in front of a cut,
        // with no call before it: the code under the drain goes on in the
        // interpreter.
        ["a_goal_a_binding_wakes_loads_at_a_cut"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), V = 1, !, findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, the load redefining the predicate whose clause cuts: the
        // clause goes on as it was.
        ["a_woken_goal_reloads_the_clause_at_its_cut"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), V = 1, !, findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2).
run(R, _) :- R = new." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A woken goal loads at the neck cut of a callee.
        ["a_woken_goal_loads_at_a_neck_cut"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), g(V), findall(X, p(X), R).
g(1) :- !.
g(_).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same at the commit of a guard with no choice point.
        ["a_woken_goal_loads_at_a_guard_commit"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), g(V, W), W == a, findall(X, p(X), R).
g(1, W) :- W = a, !.
g(_, b).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same at the commit of a guard in an index bucket.
        ["a_woken_goal_loads_at_a_bucket_guard_commit"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), g(a, V, W), W == x, findall(X, p(X), R).
g(a, V, W) :- V = 1, W = x, !.
g(a, _, y).
g(b, _, z).
g(c, _, z).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A woken goal loads at a callee's cut after a call, the clause's
        // alternative pending.
        ["a_woken_goal_loads_at_a_cut_after_a_call"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), g(V), findall(X, p(X), R).
g(X) :- h, X = 1, !.
g(_).
h.
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same at a callee's second cut, past the drain of the first.
        ["a_woken_goal_loads_at_a_second_cut"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), g(V), findall(X, p(X), R).
g(X) :- !, X = 1, !.
g(_).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A woken goal loads at a soft cut.
        ["a_woken_goal_loads_at_a_soft_cut"] = new(
            new[] { "base.pl", @"
:- use_module(library(coroutining)).
p(1).
run(R, Load) :- freeze(V, load(Load)), (V = 1 *-> true ; true), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A cut is the goal after the builtin that loads.
        ["a_cut_after_the_builtin_that_loads"] = new(
            new[] { "base.pl", @"
p(1).
run(R, Load) :- load(Load), findall(X, p(X), R).
load(yes) :- " + LoadExtra + @", !.
load(no).",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A caller's frame waits in a call that asserts a fact the caller
        // then collects.
        ["a_caller_waiting_in_an_assert"] = new(
            new[] { "base.pl", @"
:- dynamic(fact/1).
fact(1).
a.
run(Zs, Load) :- a, b(Load), findall(Z, call(fact(Z)), Zs).
b(yes) :- assertz(fact(2)).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, onto a dynamic predicate with a rule.
        ["a_caller_waiting_in_an_assert_onto_a_rule"] = new(
            new[] { "base.pl", @"
:- dynamic(fact/1).
fact(X) :- X = 1.
a.
run(Zs, Load) :- a, b(Load), findall(Z, call(fact(Z)), Zs).
b(yes) :- assertz(fact(2)).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, with a retract.
        ["a_caller_waiting_in_a_retract"] = new(
            new[] { "base.pl", @"
:- dynamic(fact/1).
fact(1).
fact(2).
a.
run(Zs, Load) :- a, b(Load), findall(Z, call(fact(Z)), Zs).
b(yes) :- retract(fact(1)).
b(no)." },
            new[] { "base.pl" }, @"retract(fact(1))", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, the clauses brought by a load.
        ["a_caller_waiting_in_a_load_of_what_it_collects"] = new(
            new[] { "base.pl", @"
fact(1).
a.
run(Zs, Load) :- a, b(Load), findall(Z, call(fact(Z)), Zs).
b(yes) :- " + LoadExtra + @".
b(no).",
                "extra.pl", @"fact(2)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, a static fact called directly.
        ["a_caller_waiting_in_a_load_of_what_it_calls"] = new(
            new[] { "base.pl", @"
fact(1).
a.
run(Z, Load) :- a, b(Load), fact(Z).
b(yes) :- " + LoadExtra + @".
b(no).",
                "extra.pl", @"fact(2)." },
            new[] { "base.pl" }, LoadExtra, @"findall(Z, run(Z, yes), R)", @"findall(Z, run(Z, no), R)",
            @"run(_, no)", "user:run/2"),

        // The same, a dynamic fact called directly after an assert.
        ["a_caller_waiting_in_an_assert_of_what_it_calls"] = new(
            new[] { "base.pl", @"
:- dynamic(fact/1).
fact(1).
a.
run(Z, Load) :- a, b(Load), fact(Z).
b(yes) :- assertz(fact(2)).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))", @"findall(Z, run(Z, yes), R)", @"findall(Z, run(Z, no), R)",
            @"run(_, no)", "user:run/2"),

        // The same, the asserted term built at run time.
        ["a_caller_waiting_in_an_assert_of_a_built_term"] = new(
            new[] { "base.pl", @"
:- dynamic(fact/1).
fact(1).
a.
run(Zs, Load) :- a, b(Load), findall(Z, call(fact(Z)), Zs).
b(yes) :- atom_chars(N, [f, a, c, t]), G =.. [N, 2], assertz(G).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, onto a predicate that did not exist when the caller
        // compiled.
        ["a_caller_waiting_in_an_assert_that_creates_the_predicate"] = new(
            new[] { "base.pl", @"
a.
run(Zs, Load) :- a, b(Load), catch(findall(Z, call(fact(Z)), Zs), error(E, _), Zs = E).
b(yes) :- atom_chars(N, [f, a, c, t]), G =.. [N, 2], assertz(G).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, the predicate called directly.
        ["a_caller_waiting_in_an_assert_that_creates_what_it_calls"] = new(
            new[] { "base.pl", @"
a.
run(Z, Load) :- a, b(Load), fact(Z).
b(yes) :- atom_chars(N, [f, a, c, t]), G =.. [N, 2], assertz(G).
b(no)." },
            new[] { "base.pl" }, @"assertz(fact(2))",
            @"catch(findall(Z, run(Z, yes), R), error(R, _), true)",
            @"catch(findall(Z, run(Z, no), R), error(R, _), true)",
            @"catch(run(_, no), _, true)", "user:run/2"),

        // A rule of a dynamic predicate waits in the load.
        ["a_dynamic_rule_waiting_in_the_load"] = new(
            new[] { "base.pl", @"
:- dynamic(run/2).
run(R, Load) :- load(Load), last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "run/2"),

        // A dynamic predicate's clause is left for after the load.
        ["a_dynamic_rule_with_a_clause_left_at_the_load"] = new(
            new[] { "base.pl", @"
:- dynamic(run/2).
run(_, Load) :- load(Load), fail.
run(R, _) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "run/2"),

        // A caller waits in the load inside a disjunction, a helper's code.
        ["a_caller_waiting_in_the_load_inside_a_disjunction"] = new(
            new[] { "base.pl", @"
run(R, Load) :- ( load(Load), last([a, b], R) ; R = none ).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A module's caller waits in a load of the module again, which
        // defines the name it calls next.
        ["a_module_caller_waiting_in_a_load_of_the_module"] = new(
            new[] { "m.pl", @"
:- module(m, [run/2]).
run(R, Load) :- load(Load), last([a, b], R).
load(yes) :- consult('$/m2.pl').
load(no).",
                "m2.pl", @"
:- module(m, [run/2]).
run(R, Load) :- load(Load), last([a, b], R).
load(yes).
load(no).
last(_, mine).",
                "base.pl", @":- use_module('$/m.pl')." },
            new[] { "base.pl" }, @"consult('$/m2.pl')", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "m:run/2"),

        // The same, the load withdrawing the module's own definition of the
        // name.
        ["a_module_caller_waiting_in_a_load_that_withdraws"] = new(
            new[] { "m.pl", @"
:- module(m, [run/2]).
run(R, Load) :- load(Load), last([a, b], R).
load(yes) :- consult('$/m2.pl').
load(no).
last(_, mine).",
                "m2.pl", @"
:- module(m, [run/2]).
run(R, Load) :- load(Load), last([a, b], R).
load(yes).
load(no).",
                "base.pl", @":- use_module('$/m.pl')." },
            new[] { "base.pl" }, @"consult('$/m2.pl')", @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "m:run/2"),

        // A choice point pushed before the load resumes a clause that calls
        // the name the load defines.
        ["a_clause_alternative_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- p(Load, R).
p(Load, _) :- load(Load), fail.
p(_, R) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // Two choice points pushed before the load, one in a callee of the
        // other's clause: each resumes a clause that calls the name the load
        // defines.
        ["two_clause_alternatives_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- findall(X, p(Load, X), R).
p(Load, R) :- q(Load, R).
p(_, R) :- last([e, f], R).
q(Load, _) :- load(Load), fail.
q(_, R) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:p/2"),

        // The else branch of an if-then-else whose condition loads.
        ["an_else_branch_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- ( load(Load), fail -> R = none ; last([a, b], R) ).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A builtin's redo after the load continues in code that calls the
        // name the load defines.
        ["a_builtin_redo_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- between(1, 2, N), step(N, Load, R).
step(1, Load, _) :- load(Load), fail.
step(2, _, R) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, the redo in the caller's own code.
        ["a_builtin_redo_in_the_caller_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- between(1, 2, N), ( N =:= 1 -> load(Load), fail ; last([a, b], R) ).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // An indexed predicate's next clause after the load.
        ["an_indexed_alternative_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- q(k, Load, R).
q(k, Load, _) :- load(Load), fail.
q(j, _, none).
q(k, _, R) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The alternative calls a fact the load redefines, which compiled
        // code may have copied in.
        ["a_clause_alternative_of_a_fact_the_load_redefines"] = new(
            new[] { "base.pl", @"
run(R, Load) :- p(Load, R).
p(Load, _) :- load(Load), fail.
p(_, R) :- val(R).
val(old).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"val(new)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A guard that loads and fails goes on to the next clause.
        ["a_guard_that_loads"] = new(
            new[] { "base.pl", @"
run(R, Load) :- p(Load, R).
p(Load, R) :- loaded(Load), !, R = none.
p(_, R) :- last([a, b], R).
loaded(yes) :- " + LoadExtra + @", fail.",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A fact's next clause after the load, in code that calls the name
        // the load defines.
        ["a_fact_alternative_after_the_load"] = new(
            new[] { "base.pl", @"
run(R, Load) :- pick(X), step(X, Load, R).
pick(1).
pick(2).
pick(3).
step(1, Load, _) :- load(Load), fail.
step(2, _, _) :- fail.
step(3, _, R) :- last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A fact's next clause after the load, and right after it, in the
        // caller, a call of the name the load defines.
        ["a_fact_alternative_before_a_changed_call"] = new(
            new[] { "base.pl", @"
run(R, Load) :- pick(X), last([a, b], R), step(X, Load).
pick(1).
pick(2).
pick(3).
step(1, Load) :- load(Load), fail.
step(2, _).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same with a fact of two arguments.
        ["a_wider_fact_alternative_before_a_changed_call"] = new(
            new[] { "base.pl", @"
run(R, Load) :- pair(X, _), last([a, b], R), step(X, Load).
pair(1, one).
pair(2, two).
pair(3, three).
step(1, Load) :- load(Load), fail.
step(2, _).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A callee of builtins alone loads in the condition of an
        // if-then-else; its caller goes on to a call of the name the load
        // defines.
        ["a_callee_of_builtins_that_loads"] = new(
            new[] { "base.pl", @"
run(R, Load) :- choose(Load), last([a, b], R).
choose(Load) :- ( Load == yes, " + LoadExtra + @", fail -> true ; true ).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A rule of one goal calls the load; its caller goes on to a call of
        // the name the load defines.
        ["a_rule_of_one_goal_that_loads"] = new(
            new[] { "base.pl", @"
run(R, Load) :- wrap(Load), last([a, b], R).
wrap(Load) :- load(Load).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // The same, with a goal after the load in the rule.
        ["a_rule_of_two_goals_that_loads"] = new(
            new[] { "base.pl", @"
run(R, Load) :- wrap(Load, R).
wrap(Load, R) :- load(Load), last([a, b], R).
load(yes) :- " + LoadExtra + @".
load(no).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "user:run/2"),

        // A module's caller waits in a load into the module.
        ["a_module_caller_waiting_in_the_load"] = new(
            new[] { "m.pl", @"
:- module(m, [run/2]).
run(R, Load) :- load(Load), last([a, b], R).
load(yes) :- m:" + LoadExtra + @".
load(no).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, @"m:" + LoadExtra, @"run(R, yes)", @"run(R, no)",
            @"run(_, no)", "m:run/2"),
    };
}
