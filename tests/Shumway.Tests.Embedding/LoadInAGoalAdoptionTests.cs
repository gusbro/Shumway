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
    /// goal.</summary>
    private sealed record Adoption(
        string[] Files, string[] Start, string[] Loaded, string Probe, string Warm, string[] Then,
        bool Adopted = true);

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
            List<string> expected = After(cold, c);

            var e = Started(c, tier1, withLoaded: false);
            Assert.True(e.Query("true.").Success);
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
