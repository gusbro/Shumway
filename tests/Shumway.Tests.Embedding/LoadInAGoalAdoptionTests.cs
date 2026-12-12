using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Il;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015 (clause selection amendment, step 2): the query after a goal
/// whose loads add or extend static predicates keeps what the goal linked, and
/// lays nothing out. It answers as an engine that consulted the same files
/// before any query, on Tier-0, in regions and as one method per predicate,
/// and so do the queries after it, through a later layout too. Exclusive: the
/// runs of one method per predicate switch the IL compiler's region statics,
/// which every engine in the process reads.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class LoadInAGoalAdoptionTests : LoadInAGoalBase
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
    /// runs them after its files.</summary>
    private sealed record Adoption(
        string[] Files, string[] Start, string[] Loaded, string Probe, string Warm, string[] Then,
        bool Adopted = true, string[]? Before = null);

    private static readonly Dictionary<string, Adoption> Cases = new()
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

        // A module the goal loads, whose exports user imports.
        ["a_module_user_imports"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @":- module(shapes, [side/2]).
side(square, 4).
side(triangle, 3).
inner(X) :- side(X, _)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"findall(S-N, side(S, N), R)", @"side(_, _)",
            System.Array.Empty<string>(), Adopted: false),

        // The module's exports called by code linked before the load.
        ["a_module_whose_export_code_linked_before_calls"] = new(
            new[] { "base.pl", @"sides(R) :- findall(N, side(_, N), R).", "extra.pl", @":- module(shapes2, [side/2]).
side(square, 4).
side(triangle, 3)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"sides(R)", @"sides(_)",
            System.Array.Empty<string>(), Adopted: false),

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
            System.Array.Empty<string>(), Adopted: false),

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
            new[] { @"assertz(seen(3)), R = ok", @"all_seen(R)" }, Adopted: false),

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
            System.Array.Empty<string>(), Adopted: false),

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
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"uses(_)" }),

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
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"all(_)" }),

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
            System.Array.Empty<string>(), Adopted: false, Before: new[] { @"uses(_)" }),

        // ---- a static predicate turned dynamic ----

        // Its callers compiled before the load.
        ["a_static_predicate_declared_dynamic_callers_compiled"] = new(
            new[] { "base.pl", @"seen(1).
all_seen(R) :- findall(X, seen(X), R).", "extra.pl", @":- dynamic seen/1.
seen(2)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_seen(R)", @"all_seen(_)",
            new[] { @"retract(seen(1)), R = ok", @"all_seen(R)", @"assertz(seen(9)), R = ok", @"all_seen(R)" },
            Adopted: false, Before: new[] { @"all_seen(_)", @"seen(_)" }),

        // Declared dynamic with no clause added.
        ["a_static_predicate_declared_dynamic_and_no_clause"] = new(
            new[] { "base.pl", @"seen(1).
seen(2).
all_seen(R) :- findall(X, seen(X), R).", "extra.pl", @":- dynamic seen/1.
other(1)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"all_seen(R)", @"all_seen(_)",
            new[] { @"retract(seen(1)), R = ok", @"all_seen(R)" },
            Adopted: false, Before: new[] { @"all_seen(_)" }),

        // ---- a dynamic predicate's view compiled again ----

        // The rule was asserted by a query, and has run.
        ["an_asserted_rule_whose_callee_the_load_defines"] = new(
            new[] { "base.pl", @"x.", "extra.pl", @"last(_, mine)." },
            new[] { "base.pl" }, new[] { "extra.pl" }, @"pick(R)", @"pick(_)",
            new[] { @"assertz((pick(R) :- last([c, d], R0), R = again(R0))), R = ok", @"findall(X, pick(X), R)" },
            Adopted: false, Before: new[] { @"assertz((pick(R) :- last([a, b], R)))", @"pick(_)" }),
    };

    public static IEnumerable<object[]> All()
    {
        foreach (string name in Cases.Keys)
        {
            yield return new object[] { name, "tier0" };
            yield return new object[] { name, "regions" };
            yield return new object[] { name, "methods" };
        }
    }

    private readonly List<PrologEngine> _engines = new();

    private PrologEngine Started(Adoption c, bool tier1, bool withLoaded)
    {
        var e = new PrologEngine();
        _engines.Add(e);
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        foreach (string f in c.Start) e.ConsultFile(Path.Combine(CaseDir, f));
        if (withLoaded)
            foreach (string f in c.Loaded) e.ConsultFile(Path.Combine(CaseDir, f));
        return e;
    }

    private string LoadGoal(Adoption c)
    {
        var goal = new System.Text.StringBuilder();
        foreach (string f in c.Loaded) goal.Append($"consult('{Dir}/{f}'), ");
        return goal.ToString();
    }

    // The answers of the queries after the load: the probe, each later query,
    // and the probe once the warm-up promoted what it could.
    private static List<string> After(PrologEngine e, Adoption c)
    {
        var answers = new List<string> { Answer(e, c.Probe) };
        foreach (string q in c.Then) answers.Add(Answer(e, q));
        Assert.True(e.Query($"warm([{c.Warm}]).").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        answers.Add(Answer(e, c.Probe));
        return answers;
    }

    [Theory]
    [MemberData(nameof(All))]
    public void TheQueryAfterTheGoal_KeepsWhatTheGoalLinked(string name, string tier)
    {
        bool rc = IlPredicateCompiler.RegionCompile, one = IlPredicateCompiler.OneMemberRegions;
        if (tier == "methods")
        {
            IlPredicateCompiler.RegionCompile = false;
            IlPredicateCompiler.OneMemberRegions = false;
        }
        try
        {
            var c = Cases[name];
            Directory.CreateDirectory(CaseDir);
            WriteFiles(c.Files);
            bool tier1 = tier != "tier0";

            var cold = Started(c, tier1, withLoaded: true);
            foreach (string q in c.Before ?? System.Array.Empty<string>())
                Assert.True(cold.Query($"warm([{q}]).").Success);
            List<string> expected = After(cold, c);

            var e = Started(c, tier1, withLoaded: false);
            Assert.True(e.Query("true.").Success);
            foreach (string q in c.Before ?? System.Array.Empty<string>())
            {
                Assert.True(e.Query($"warm([{q}]).").Success);
                Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            }
            string goal = Answer(e, LoadGoal(c) + c.Probe);
            long adopted = e.LoadsAdopted, builds = e.ProgramProductBuilds, layouts = e.PersistentInvalidations;
            List<string> after = After(e, c);
            Assert.True(goal == expected[0], $"\nexpected {expected[0]}\ngoal     {goal}");
            for (int i = 0; i < expected.Count; i++)
                Assert.True(after[i] == expected[i], $"\nquery {i} after the goal\nexpected {expected[i]}\nanswered {after[i]}");
            Assert.Equal(adopted + (c.Adopted ? 1 : 0), e.LoadsAdopted);
            if (c.Adopted && c.Then.Length == 0)
            {
                Assert.Equal(builds, e.ProgramProductBuilds);
                Assert.Equal(layouts, e.PersistentInvalidations);
            }
        }
        finally
        {
            foreach (var started in _engines) started.IlPromotion.WaitForPendingPromotions(60_000);
            _engines.Clear();
            IlPredicateCompiler.RegionCompile = rc;
            IlPredicateCompiler.OneMemberRegions = one;
        }
    }

    /// <summary>The switch tables of code the host adopts go past a gap after
    /// the dynamic region's: a dynamic predicate that turns hot after the
    /// adoption is laid out indexed in place, its tables after the region's.</summary>
    [Fact]
    public void ADynamicPredicateTurningHotAfterTheAdoption_IsLaidOutInPlace()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @":- dynamic(d/1).
p(X) :- d(X).", "extra.pl", @"k(a, 1).
k(b, 2).
k(c, 3).
k(d, 4)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.JitIndexing.Threshold = 3;
        e.ConsultFile(Path.Combine(CaseDir, "base.pl"));
        Assert.True(e.Query("assertz(d(a)), assertz(d(b)), assertz(d(c)).").Success);
        Assert.True(e.Query($"consult('{Dir}/extra.pl'), k(c, 3).").Success);
        Assert.True(e.Query("k(b, V), V == 2.").Success);
        Assert.Equal(1, e.LoadsAdopted);
        for (int i = 0; i < 3; i++) Assert.True(e.Query("d(a).").Success);
        long layouts = e.PersistentInvalidations, builds = e.ProgramProductBuilds;
        Assert.True(e.Query("d(c), k(d, 4).").Success);
        Assert.Equal(1, e.HotnessFlipsInPlace);
        Assert.Equal(layouts, e.PersistentInvalidations);
        Assert.Equal(builds, e.ProgramProductBuilds);
    }

    /// <summary>A build of the product after the adoption transforms the
    /// loaded file again and links the static region with its code: the
    /// program is laid out with it, both links. A dynamic region kept would
    /// read its switch tables at the old region's count.</summary>
    [Fact]
    public void ANewProductAfterTheAdoption_LaysOutBothLinks()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @":- dynamic(d/1).
p(X) :- d(X).", "extra.pl", @"k(a, 1).
k(b, 2).
k(c, 3).
k(d, 4)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.JitIndexing.Threshold = 3;
        e.ConsultFile(Path.Combine(CaseDir, "base.pl"));
        Assert.True(e.Query("assertz(d(a)), assertz(d(b)), assertz(d(c)).").Success);
        for (int i = 0; i < 3; i++) Assert.True(e.Query("d(a).").Success);
        Assert.True(e.Query("d(c).").Success);
        Assert.Equal(1, e.HotnessFlipsInPlace);
        Assert.True(e.Query($"consult('{Dir}/extra.pl'), k(c, 3).").Success);
        Assert.True(e.Query("k(b, V), V == 2.").Success);
        Assert.Equal(1, e.LoadsAdopted);
        long builds = e.ProgramProductBuilds;
        Assert.True(e.Query("assertz((h(X) :- catch(d(X), _, fail))).").Success);
        Assert.Equal("[a,b,c]/[b,c]/2",
            Answer(e, "findall(X, h(X), A), findall(X, (member(X, [b,c,e]), d(X)), B), k(b, V), R = A/B/V"));
        Assert.True(e.ProgramProductBuilds > builds, "no product was built");
    }

    public static class NestedHost
    {
        [PrologPredicate("adoption_query_from_host/0")]
        public static bool QueryFromHost(Activation engine)
            => ((PrologEngine)engine.Host!).Query("r(1).").Success;
    }

    /// <summary>A directive of the file runs once the load's link is complete:
    /// a query the host starts for it adopts the load at its setup, and finds
    /// what the load defined.</summary>
    [Fact]
    public void AQueryADirectiveStartsFromTheHost_AdoptsTheLoad()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"x.", "extra.pl", @"r(1).
:- ( adoption_query_from_host -> assertz(seen(yes)) ; assertz(seen(no)) )." });
        var e = new PrologEngine();
        e.RegisterPredicates(typeof(NestedHost));
        e.ConsultFile(Path.Combine(CaseDir, "base.pl"));
        Assert.True(e.Query("x.").Success);
        Assert.Equal("yes", Answer(e, $"consult('{Dir}/extra.pl'), r(1), seen(R)"));
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal("yes", Answer(e, "r(1), seen(R)"));
        Assert.Equal(1, e.LoadsAdopted);
    }

    /// <summary>A load that extends a predicate puts its new version behind
    /// the predicate's entry. The linked program lists the version where its
    /// code is, once: a tier compiles a predicate against that address.</summary>
    [Fact]
    public void AnExtendedPredicate_IsListedOnceWhereItsCodeIs()
    {
        var c = Cases["clauses_added_to_a_predicate_of_another_file"];
        Directory.CreateDirectory(CaseDir);
        WriteFiles(c.Files);
        var e = Started(c, tier1: false, withLoaded: false);
        Assert.True(e.Query("p(_).").Success);
        int q = Fid("user:q/1");
        int before = -1;
        foreach (var (addr, pred) in e.LinkedStatics())
            if (pred.FunctorId == q) before = addr;
        Assert.True(before >= 0, "q/1 is not linked");

        Assert.True(e.Query(LoadGoal(c) + "true.").Success);
        Assert.Equal("[1,2]", Answer(e, c.Probe));
        Assert.Equal(1, e.LoadsAdopted);
        int listed = 0, at = -1;
        foreach (var (addr, pred) in e.LinkedStatics())
            if (pred.FunctorId == q) { listed++; at = addr; }
        Assert.Equal(1, listed);
        Assert.NotEqual(before, at);
    }
}
