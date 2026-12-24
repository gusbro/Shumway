using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The case directory and the helpers of the load-in-a-goal
/// batteries.</summary>
public abstract class LoadInAGoalBase : IDisposable
{
    protected string CaseDir { get; } = Path.Combine(Path.GetTempPath(), $"shumway-lig-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(CaseDir, recursive: true); } catch (IOException) { }
    }

    // warm/1: 100 rounds, past IlPromotionStore.DefaultThreshold with room;
    // more rounds only repeat the work.
    protected const string Probe = @"
outcome(G, R) :- catch(findall(G, G, R), error(E, _), R = err(E)).
outcomes([], []).
outcomes([G|Gs], [R|Rs]) :- outcome(G, R), outcomes(Gs, Rs).
warm(Gs) :- forall(between(1, 100, _), forall(member(G, Gs), catch((G -> true ; true), _, true))).
";

    protected string Dir => CaseDir.Replace(Path.DirectorySeparatorChar, '/');

    protected string Expand(string text) => text.Replace("$/", Dir + "/");

    protected void WriteFiles(string[] pairs)
    {
        for (int i = 0; i < pairs.Length; i += 2)
            File.WriteAllText(Path.Combine(CaseDir, pairs[i]), Expand(pairs[i + 1]) + "\n");
    }

    // module:name/arity, or name/arity for a predicate under its bare name
    // (a dynamic predicate of user).
    protected static int Fid(string spec)
    {
        int colon = spec.IndexOf(':'), slash = spec.LastIndexOf('/');
        int name = AtomTable.Intern(spec.Substring(colon + 1, slash - colon - 1), permanent: true).Id;
        int arity = int.Parse(spec.Substring(slash + 1));
        if (colon < 0) return FunctorTable.Intern(name, arity);
        int module = AtomTable.Intern(spec.Substring(0, colon), permanent: true).Id;
        return ModuleQualify.Mangle(module, name, arity);
    }

    protected static string Answer(PrologEngine e, string query)
    {
        var r = e.Query(query + ", term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }
}

/// <summary>A goal that loads code answers as the next query does. What the
/// load adds, redefines or removes, in the file's own module or in another
/// one, reaches the goal at once, through its own calls and through code
/// linked before the load, and the query after the goal finds the same
/// program. Each case runs with its callers on Tier-0, and again with a caller
/// compiled to Tier-1 before the load.</summary>
public sealed class LoadInAGoalTests : LoadInAGoalBase
{
    /// <summary>A case. Files and rewrites are name, text pairs; <c>$/</c> in a
    /// text or in the load names the case's directory. The start files are
    /// consulted before any query; the rewrites replace a file's text after
    /// the warm-up, before the goal loads it. Each probe answers the list of
    /// its solutions, or <c>err(E)</c> for the error it raises. The compiled
    /// caller, <c>module:name/arity</c>, must be on Tier-1 before the load in
    /// the Tier-1 run; a case with none runs on Tier-0 only.</summary>
    private sealed record Case(
        string[] Files, string[] Start, string[] Rewrite, string Load,
        string Probes, string Expected, string? Compiled);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        // A predicate new to user, called by code linked before.
        ["new_predicate"] = new(
            new[] { "base.pl", @"old(X) :- foo(X).", "extra.pl", @"foo(new)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[foo(_), old(_)]", @"[[foo(new)], [old(new)]]", "user:old/1"),

        // Clauses appended to a static predicate of user.
        ["clauses_appended"] = new(
            new[] { "base.pl", @"
p(1).
q(L) :- findall(X, p(X), L).
c(X) :- p(X), X > 1, !.",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[p(_), q(_), c(_)]", @"[[p(1), p(2)], [q([1, 2])], [c(2)]]", "user:q/1"),

        // A wrapper whose body its callers copied in (MetaWrapperUnfold) gains
        // a clause: the callers call it again.
        ["wrapper_gains_a_clause"] = new(
            new[] { "base.pl", @"
w(C, T) :- (C -> T ; true).
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N).",
                "extra.pl", @"w(_, _)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[n(_)]", @"[[n(2)]]", "user:n/1"),

        // A reconsult gives the wrapper another body.
        ["wrapper_redefined"] = new(
            new[] { "f.pl", @"w(C, T) :- (C -> T ; true).",
                "base.pl", @"
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N)." },
            new[] { "base.pl", "f.pl" }, new[] { "f.pl", @"w(C, T) :- (C -> fail ; T)." },
            @"reconsult('$/f.pl')", @"[n(_)]", @"[[n(0)]]", "user:n/1"),

        // The goal itself linked the caller that copied the wrapper in.
        ["wrapper_linked_by_the_goal"] = new(
            new[] { "base.pl", @"n(N) :- findall(x, q, L), length(L, N).",
                "a.pl", @"
w(C, T) :- (C -> T ; true).
q :- w(true, true).",
                "extra.pl", @"w(_, _)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/a.pl'), consult('$/extra.pl')",
            @"[n(_)]", @"[[n(2)]]", "user:n/1"),

        // Another file redefines a module's wrapper (ADR-055).
        ["wrapper_of_a_module_redefined"] = new(
            new[] { "m.pl", @"
:- module(m, [n/1]).
w(C, T) :- (C -> T ; true).
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"m:w(C, T) :- (C -> fail ; T)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[n(_)]", @"[[n(0)]]", "m:n/1"),

        // The file's own expansion hook makes the wrapper's new clause.
        ["wrapper_gains_a_clause_from_a_hook"] = new(
            new[] { "base.pl", @"
w(C, T) :- (C -> T ; true).
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N).",
                "extra.pl", @"
term_expansion(make_w, w(_, _)).
make_w." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[n(_)]", @"[[n(2)]]", "user:n/1"),

        // The load runs inside a caller that copied the wrapper in: the
        // caller's frame goes on with its copy, the program calls the wrapper.
        ["wrapper_caller_running_at_the_load"] = new(
            new[] { "base.pl", @"
w(C, T) :- (C -> T ; true).
q :- w(true, true).
n(N) :- findall(x, q, L), length(L, N).
t :- w(true, true), consult('$/extra.pl').",
                "extra.pl", @"w(_, _)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"t",
            @"[n(_)]", @"[[n(2)]]", "user:n/1"),

        // A clause for another module (ADR-055), called from that module.
        ["clause_for_a_module"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- bar(X).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"m:bar(mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[t(_), m:bar(_)]", @"[[t(mine)], [m:bar(mine)]]", "m:t/1"),

        // A clause a module file gives user, called by code linked before.
        ["clause_for_user"] = new(
            new[] { "base.pl", @"old(X) :- baz(X).",
                "k.pl", @"
:- module(k, []).
user:baz(k)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/k.pl')",
            @"[old(_), baz(_)]", @"[[old(k)], [baz(k)]]", "user:old/1"),

        // Another source redefines what a source gave a module.
        ["clause_for_a_module_redefined"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- bar(X).",
                "base.pl", @"
:- use_module('$/m.pl').
m:bar(first).",
                "extra.pl", @"m:bar(second)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[t(_), m:bar(_)]", @"[[t(second)], [m:bar(second)]]", "m:t/1"),

        // A reconsult replaces what the file defines and keeps the rest.
        ["reconsult"] = new(
            new[] { "f.pl", @"
gone(1).
keep(1).",
                "base.pl", @"
old(X) :- gone(X).
old2(X) :- keep(X)." },
            new[] { "base.pl", "f.pl" }, new[] { "f.pl", @"keep(2)." }, @"reconsult('$/f.pl')",
            @"[old(_), old2(_), gone(_), keep(_)]", @"[[old(1)], [old2(2)], [gone(1)], [keep(2)]]",
            "user:old2/1"),

        // A reconsult withdraws what the file gave another module.
        ["reconsult_withdraws_a_clause_for_a_module"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- bar(X).",
                "base.pl", @":- use_module('$/m.pl').",
                "f.pl", @"
m:bar(x).
other(1)." },
            new[] { "base.pl", "f.pl" }, new[] { "f.pl", @"other(2)." }, @"reconsult('$/f.pl')",
            @"[t(_), m:bar(_), other(_)]",
            @"[err(existence_error(procedure, bar/1)), err(existence_error(procedure, bar/1)), [other(2)]]",
            "m:t/1"),

        // A reload withdraws what a module file gave user.
        ["reload_withdraws_a_clause_for_user"] = new(
            new[] { "base.pl", @"old(X) :- baz(X).",
                "k.pl", @"
:- module(k, []).
user:baz(k)." },
            new[] { "base.pl", "k.pl" }, new[] { "k.pl", @":- module(k, [])." }, @"reconsult('$/k.pl')",
            @"[old(_), baz(_)]",
            @"[err(existence_error(procedure, baz/1)), err(existence_error(procedure, baz/1))]",
            "user:old/1"),

        // A module the load imports into user, called by code linked before.
        ["import"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"old(X) :- lp(X).",
                "extra.pl", @":- use_module('$/lib.pl')." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), lp(_)]", @"[[old(lib)], [lp(lib)]]", "user:old/1"),

        // The goal imports into user a name that named another module's
        // public predicate: user's code linked before calls the import.
        ["goal_imports_a_name_over_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"old(X) :- lp(X)." },
            new[] { "g.pl", "base.pl" }, Array.Empty<string>(), @"use_module('$/lib.pl')",
            @"[old(_), lp(_)]", @"[[old(lib)], [lp(lib)]]", "user:old/1"),

        // The same through a module without module/2, which calls what user
        // imports before the global name (ADR-038, fifth amendment).
        ["goal_imports_a_name_over_a_global_for_a_module"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "m.pl", @"
:- module(m).
t(X) :- lp(X)." },
            new[] { "g.pl", "m.pl" }, Array.Empty<string>(), @"use_module('$/lib.pl')",
            @"[m:t(_), lp(_)]", @"[[m:t(lib)], [lp(lib)]]", "m:t/1"),

        // A load imports it: a goal built at run time calls the import too.
        ["load_imports_a_name_over_a_global"] = new(
            new[] { "g.pl", @"
:- module(g).
:- public(lp/1).
lp(global).",
                "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"old(X) :- lp(X).",
                "extra.pl", @":- use_module('$/lib.pl')." },
            new[] { "g.pl", "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), lp(_)]", @"[[old(lib)], [lp(lib)]]", "user:old/1"),

        // A module reloaded with a new definition.
        ["module_reloaded"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(one).",
                "base.pl", @"
:- use_module('$/m.pl').
old(X) :- t(X)." },
            new[] { "base.pl" }, new[] { "m.pl", @"
:- module(m, [t/1]).
t(two)." },
            @"reconsult('$/m.pl')",
            @"[old(_), t(_), m:t(_)]", @"[[old(two)], [t(two)], [m:t(two)]]", "user:old/1"),

        // A module reloaded with a meta-predicate declaration: an importing
        // module's goal argument runs in that module.
        ["module_reloaded_with_a_meta_predicate"] = new(
            new[] { "m.pl", @"
:- module(m, [mp/1]).
mp(G) :- call(G).
g(m).",
                "c.pl", @"
:- module(c, [t/1]).
:- use_module('$/m.pl').
g(c).
t(X) :- mp(g(X)).",
                "base.pl", @":- use_module('$/c.pl')." },
            new[] { "base.pl" }, new[] { "m.pl", @"
:- module(m, [mp/1]).
:- meta_predicate mp(0).
mp(G) :- call(G).
g(m)." },
            @"reconsult('$/m.pl')",
            @"[t(_)]", @"[[t(c)]]", "c:t/1"),

        // The goal loads the importing module, then another file declares
        // the meta-predicate.
        ["meta_predicate_declared_after_a_caller_loaded_by_the_goal"] = new(
            new[] { "m.pl", @"
:- module(m, [mp/1]).
mp(G) :- call(G).
g(m).",
                "c.pl", @"
:- module(c, [t/1]).
:- use_module('$/m.pl').
g(c).
t(X) :- mp(g(X)).",
                "base.pl", @":- use_module('$/m.pl').",
                "d.pl", @":- meta_predicate m:mp(0)." },
            new[] { "base.pl" }, Array.Empty<string>(),
            @"use_module('$/c.pl'), consult('$/d.pl')",
            @"[c:t(_)]", @"[[c:t(c)]]", null),

        // A module reloaded without an export and without a local predicate.
        ["module_reloaded_without_predicates"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1, u/1]).
t(X) :- h(X).
h(1).
u(1).",
                "base.pl", @"
:- use_module('$/m.pl').
old(X) :- u(X)." },
            new[] { "base.pl" }, new[] { "m.pl", @"
:- module(m, [t/1]).
t(2)." },
            @"reconsult('$/m.pl')",
            @"[old(_), u(_), t(_), m:h(_)]",
            @"[err(existence_error(procedure, u/1)), err(existence_error(procedure, u/1)), [t(2)], err(existence_error(procedure, h/1))]",
            "user:old/1"),

        // User defines a name of a library, after code called the library's.
        ["user_defines_a_library_name"] = new(
            new[] { "base.pl", @"old(L) :- last([a, b], L).", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), last([a, b], _)]", @"[[old(mine)], [last([a, b], mine)]]", "user:old/1"),

        // User defines a name it imported, after code called the import.
        ["user_defines_an_imported_name"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
:- use_module('$/lib.pl').
old(X) :- lp(X).",
                "extra.pl", @"lp(mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), lp(_)]", @"[[old(mine)], [lp(mine)]]", "user:old/1"),

        // A module is given a name it imported, after its code called the import.
        ["module_given_an_imported_name"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "m.pl", @"
:- module(m, [t/1]).
:- use_module('$/lib.pl').
t(X) :- lp(X).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"m:lp(mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[t(_), m:lp(_)]", @"[[t(mine)], [m:lp(mine)]]", "m:t/1"),

        // Another module calls a library name that user then defines.
        ["module_calls_a_name_user_defines"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(L) :- last([a, b], L).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[t(_), last([a, b], _)]", @"[[t(b)], [last([a, b], mine)]]", "m:t/1"),

        // A file consulted into a module calls the module's own predicates.
        ["consult_into_a_module"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(X) :- p(X).
p(1).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"q(X) :- p(X)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"m:consult('$/extra.pl')",
            @"[t(_), m:q(_)]", @"[[t(1)], [m:q(1)]]", "m:t/1"),

        // A clause the goal asserts calls a name user defines.
        ["assert_calls_a_name_user_defines"] = new(
            new[] { "base.pl", @"
last(_, mine).
old(L) :- last([a, b], L)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"assertz((d2(L) :- last([a, b], L)))",
            @"[old(_), d2(_)]", @"[[old(mine)], [d2(mine)]]", "user:old/1"),

        // The same, asserted after the load that defines the name.
        ["assert_after_a_load_that_defines_the_name"] = new(
            new[] { "base.pl", @"old(L) :- last([a, b], L).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, Array.Empty<string>(),
            @"consult('$/extra.pl'), assertz((d2(L) :- last([a, b], L)))",
            @"[old(_), d2(_)]", @"[[old(mine)], [d2(mine)]]", "user:old/1"),

        // A dynamic predicate's rule calls a name user then defines.
        ["dynamic_rule_calls_a_name_user_defines"] = new(
            new[] { "base.pl", @"
:- dynamic(d/1).
d(L) :- last([a, b], L).
old(L) :- d(L).",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), d(_)]", @"[[old(mine)], [d(mine)]]", "user:old/1"),

        // A module's dynamic rule calls a name a load into the module defines.
        ["module_dynamic_rule_calls_a_name_the_module_defines"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
:- dynamic(d/1).
d(L) :- last([a, b], L).
t(L) :- d(L).",
                "base.pl", @":- use_module('$/m.pl').",
                "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"m:consult('$/extra.pl')",
            @"[t(_), m:d(_)]", @"[[t(mine)], [m:d(mine)]]", "m:t/1"),

        // A dynamic predicate's rule calls a name the load imports into user.
        ["dynamic_rule_calls_a_name_user_imports"] = new(
            new[] { "lib.pl", @"
:- module(lib, [lp/1]).
lp(lib).",
                "base.pl", @"
:- dynamic(d/1).
d(X) :- lp(X).
old(X) :- d(X).",
                "extra.pl", @":- use_module('$/lib.pl')." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_), d(_)]", @"[[old(lib)], [d(lib)]]", "user:old/1"),

        // A reload withdraws a library name a module file gave user.
        ["reload_withdraws_a_library_name_user_had"] = new(
            new[] { "base.pl", @"old(L) :- last([a, b], L).",
                "k.pl", @"
:- module(k, []).
user:last(_, k)." },
            new[] { "base.pl", "k.pl" }, new[] { "k.pl", @":- module(k, [])." }, @"reconsult('$/k.pl')",
            @"[old(_)]", @"[[old(b)]]", "user:old/1"),

        // A module reloaded without its own definition of a library name.
        ["module_reloaded_without_its_own_library_name"] = new(
            new[] { "m.pl", @"
:- module(m, [t/1]).
t(L) :- last([a, b], L).
last(_, m).",
                "base.pl", @":- use_module('$/m.pl')." },
            new[] { "base.pl" }, new[] { "m.pl", @"
:- module(m, [t/1]).
t(L) :- last([a, b], L)." }, @"reconsult('$/m.pl')",
            @"[t(_)]", @"[[t(b)]]", "m:t/1"),

        // A predicate the load gives user, called with nothing behind it by
        // a module without module/2: the module does not reach it. Tier-0
        // only: a Tier-1 compile of m:t/1 calls foo/1 by the bare name, which
        // the address map leads to user's predicate, with or without a load.
        ["a_predicate_of_user_is_not_another_modules"] = new(
            new[] { "m.pl", @"
:- module(m).
t(X) :- foo(X).",
                "extra.pl", @"foo(new)." },
            new[] { "m.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[m:t(_), foo(_)]", @"[err(existence_error(procedure, foo/1)), [foo(new)]]", null),

        // The same module loaded by the goal before the load that gives user
        // the predicate.
        ["a_predicate_of_user_is_not_a_module_the_goal_loads"] = new(
            new[] { "base.pl", @"u(1).",
                "m.pl", @"
:- module(m).
t(X) :- foo(X).",
                "extra.pl", @"foo(new)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/m.pl'), consult('$/extra.pl')",
            @"[u(_), m:t(_), foo(_)]", @"[[u(1)], err(existence_error(procedure, foo/1)), [foo(new)]]",
            null),

        // A cut after a predicate the load makes nondeterministic.
        ["cut_after_a_predicate_the_load_makes_nondeterministic"] = new(
            new[] { "base.pl", @"
p(1).
c(X) :- p(X), !.",
                "extra.pl", @"p(2)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[c(_), p(_)]", @"[[c(1)], [p(1), p(2)]]", "user:c/1"),

        // The file's clauses pass through a term_expansion/2 hook an earlier
        // file defined.
        ["term_expansion_of_an_earlier_file"] = new(
            new[] { "base.pl", @"
term_expansion(foo(X), bar(X)).
old(X) :- bar(X).",
                "extra.pl", @"
foo(1).
foo(2).
q(X) :- bar(X)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[bar(_), q(_), old(_), foo(_)]",
            @"[[bar(1), bar(2)], [q(1), q(2)], [old(1), old(2)], err(existence_error(procedure, foo/1))]",
            "user:old/1"),

        // Their bodies through a goal_expansion/2 hook an earlier file defined.
        ["goal_expansion_of_an_earlier_file"] = new(
            new[] { "base.pl", @"
goal_expansion(oldg(X), X = 1).
old(X) :- q(X).",
                "extra.pl", @"
q(X) :- oldg(X).
r(2)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[q(_), r(_), old(_)]", @"[[q(1)], [r(2)], [old(1)]]", "user:old/1"),

        // The hook is the file's own: it applies to the clauses after it.
        ["term_expansion_of_the_file_itself"] = new(
            new[] { "base.pl", @"old(X) :- bar(X).",
                "extra.pl", @"
term_expansion(foo(X), bar(X)).
foo(1).
foo(2).
q(X) :- bar(X)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[bar(_), q(_), old(_), foo(_)]",
            @"[[bar(1), bar(2)], [q(1), q(2)], [old(1), old(2)], err(existence_error(procedure, foo/1))]",
            "user:old/1"),

        // The file's own hook gives clauses to a predicate an earlier file
        // defined.
        ["term_expansion_of_the_file_extends_a_predicate"] = new(
            new[] { "base.pl", @"
bar(0).
old(X) :- bar(X).",
                "extra.pl", @"
term_expansion(foo(X), bar(X)).
foo(1)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[bar(_), old(_)]", @"[[bar(0), bar(1)], [old(0), old(1)]]", "user:old/1"),

        // The file's own hook defines a name user's code called a library's
        // predicate by.
        ["term_expansion_of_the_file_defines_a_library_name"] = new(
            new[] { "base.pl", @"old(L) :- last([a, b], L).",
                "extra.pl", @"
term_expansion(mylast(X), last(_, X)).
mylast(mine)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[old(_)]", @"[[old(mine)]]", "user:old/1"),

        // The file's own goal_expansion/2 hook.
        ["goal_expansion_of_the_file_itself"] = new(
            new[] { "base.pl", @"old(X) :- q(X).",
                "extra.pl", @"
goal_expansion(oldg(X), X = 1).
q(X) :- oldg(X).
r(2)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[q(_), r(_), old(_)]", @"[[q(1)], [r(2)], [old(1)]]", "user:old/1"),

        // The file's own hook gives a dynamic predicate a clause, at the
        // place its line holds.
        ["term_expansion_of_the_file_gives_a_dynamic_predicate_a_clause"] = new(
            new[] { "base.pl", @"old(X) :- d(X).",
                "extra.pl", @"
:- dynamic(d/1).
term_expansion(foo(X), d(X)).
d(0).
foo(1).
d(2)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[d(_), old(_)]", @"[[d(0), d(1), d(2)], [old(0), old(1), old(2)]]", "user:old/1"),

        // The file's own goal_expansion/2 hook in a dynamic predicate's rule.
        ["goal_expansion_of_the_file_in_a_dynamic_rule"] = new(
            new[] { "base.pl", @"old(X) :- d(X).",
                "extra.pl", @"
:- dynamic(d/1).
goal_expansion(oldg(X), X = 1).
d(X) :- oldg(X)." },
            new[] { "base.pl" }, Array.Empty<string>(), @"consult('$/extra.pl')",
            @"[d(_), old(_)]", @"[[d(1)], [old(1)]]", "user:old/1"),

        // A module file with its own hook, loaded again with other clauses.
        ["module_with_its_own_term_expansion_reloaded"] = new(
            new[] { "m.pl", @"
:- module(m, [q/1]).
term_expansion(foo(X), bar(X)).
foo(1).
q(X) :- bar(X).",
                "base.pl", @"
:- use_module('$/m.pl').
old(X) :- q(X)." },
            new[] { "base.pl" }, new[] { "m.pl", @"
:- module(m, [q/1]).
term_expansion(foo(X), bar(X)).
foo(2).
foo(3).
q(X) :- bar(X)." }, @"consult('$/m.pl')",
            @"[q(_), old(_), m:bar(_)]", @"[[q(2), q(3)], [old(2), old(3)], [m:bar(2), m:bar(3)]]",
            "user:old/1"),

        // A file of user with its own hook, reconsulted with other clauses.
        ["reconsult_of_a_file_with_its_own_term_expansion"] = new(
            new[] { "base.pl", @"old(X) :- bar(X).",
                "f.pl", @"
term_expansion(foo(X), bar(X)).
foo(1).
q(X) :- bar(X)." },
            new[] { "base.pl", "f.pl" }, new[] { "f.pl", @"
term_expansion(foo(X), bar(X)).
foo(2).
foo(3).
q(X) :- bar(X)." }, @"reconsult('$/f.pl')",
            @"[bar(_), q(_), old(_)]", @"[[bar(2), bar(3)], [q(2), q(3)], [old(2), old(3)]]",
            "user:old/1"),

        // The goal asserts after its load, on the buffer it kept: into a
        // predicate the assert creates.
        ["assert_after_the_load_creates_a_predicate"] = new(
            new[] { "base.pl", @"old(X) :- n(X).", "extra.pl", @"q(X) :- n(X)." },
            new[] { "base.pl" }, Array.Empty<string>(),
            @"consult('$/extra.pl'), assertz(n(1)), assertz(n(2))",
            @"[n(_), q(_), old(_)]", @"[[n(1), n(2)], [q(1), q(2)], [old(1), old(2)]]", "user:old/1"),

        // Into a dynamic predicate the file declares.
        ["assert_after_the_load_into_a_dynamic_predicate_of_the_file"] = new(
            new[] { "base.pl", @"old(X) :- d(X).", "extra.pl", @"
:- dynamic(d/1).
d(0).
q(X) :- d(X)." },
            new[] { "base.pl" }, Array.Empty<string>(),
            @"consult('$/extra.pl'), assertz(d(1)), retract(d(0)), assertz(d(2))",
            @"[d(_), q(_), old(_)]", @"[[d(1), d(2)], [q(1), q(2)], [old(1), old(2)]]", "user:old/1"),

        // Into a dynamic predicate an earlier file has.
        ["assert_after_the_load_into_a_dynamic_predicate_of_an_earlier_file"] = new(
            new[] { "base.pl", @"
:- dynamic(d/1).
d(0).
old(X) :- d(X).", "extra.pl", @"q(X) :- d(X)." },
            new[] { "base.pl" }, Array.Empty<string>(),
            @"consult('$/extra.pl'), assertz(d(1)), retract(d(0)), assertz(d(2))",
            @"[d(_), q(_), old(_)]", @"[[d(1), d(2)], [q(1), q(2)], [old(1), old(2)]]", "user:old/1"),
    };

    public static IEnumerable<object[]> All()
    {
        foreach (var kv in Cases)
        {
            yield return new object[] { kv.Key, false };
            if (kv.Value.Compiled is not null) yield return new object[] { kv.Key, true };
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void TheGoalAndTheNextQueryAnswerAsTheProgramIs(string name, bool tier1)
    {
        var c = Cases[name];
        Directory.CreateDirectory(CaseDir);
        WriteFiles(c.Files);
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        foreach (string f in c.Start)
            e.ConsultFile(Path.Combine(CaseDir, f));
        if (tier1)
        {
            Assert.True(e.Query($"warm({c.Probes}).").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(Fid(c.Compiled!)), $"{c.Compiled} did not promote");
        }
        WriteFiles(c.Rewrite);

        string expected = Answer(e, $"R = {c.Expected}");
        // On Tier-1 the goal also compiles its callers again after the load,
        // there and then, from its own view of the program.
        if (tier1) e.IlPromotion.BackgroundCompilation = false;
        string warmAgain = tier1 ? $", warm({c.Probes})" : "";
        // The probes run before the load too, so the meta-calls the goal
        // cached are there for the load to drop.
        string goal = Answer(e, $"outcomes({c.Probes}, _), {Expand(c.Load)}{warmAgain}, outcomes({c.Probes}, R)");
        string next = Answer(e, $"outcomes({c.Probes}, R)");
        Assert.True(goal == expected && next == expected,
            $"\nexpected {expected}\ngoal     {goal}\nnext     {next}");
    }
}
