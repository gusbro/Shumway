using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Il;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;
using Adoption = Shumway.Tests.Embedding.LoadInAGoalAdoptionCases.Adoption;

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
    private static Dictionary<string, Adoption> Cases => LoadInAGoalAdoptionCases.Cases;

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
        if (withLoaded && c.Load is not null) e.ConsultString($":- {Expand(c.Load)}.");
        else if (withLoaded)
            foreach (string f in c.Loaded) e.ConsultFile(Path.Combine(CaseDir, f));
        return e;
    }

    private string LoadGoal(Adoption c)
    {
        if (c.Load is not null) return Expand(c.Load) + ", ";
        var goal = new System.Text.StringBuilder();
        foreach (string f in c.Loaded) goal.Append($"consult('{Dir}/{f}'), ");
        return goal.ToString();
    }

    // The answers of the queries after the load: the probe, each later query,
    // and the probe once the warm-up promoted what it could.
    private static List<string> After(PrologEngine e, Adoption c, out (long Adopted, long Builds, long Layouts) atFirst)
    {
        var answers = new List<string> { Answer(e, c.Probe) };
        // Read here: a predicate the warm-up makes hot is laid out again.
        atFirst = (e.LoadsAdopted, e.ProgramProductBuilds, e.PersistentInvalidations);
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
            List<string> expected = After(cold, c, out _);

            var e = Started(c, tier1, withLoaded: false);
            Assert.True(e.Query("true.").Success);
            foreach (string q in c.Before ?? System.Array.Empty<string>())
            {
                Assert.True(e.Query($"warm([{q}]).").Success);
                Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            }
            string goal = Answer(e, LoadGoal(c) + c.Probe);
            long adopted = e.LoadsAdopted, builds = e.ProgramProductBuilds, layouts = e.PersistentInvalidations;
            List<string> after = After(e, c, out var atFirst);
            Assert.True(goal == expected[0], $"\nexpected {expected[0]}\ngoal     {goal}");
            for (int i = 0; i < expected.Count; i++)
                Assert.True(after[i] == expected[i], $"\nquery {i} after the goal\nexpected {expected[i]}\nanswered {after[i]}");
            // A case not adopted can depend on how hot a predicate was by the
            // load, which code compiled in the background changes with its
            // timing: Tier-0 alone says it lays the program out.
            if (c.Adopted || !tier1)
                Assert.Equal(adopted + (c.Adopted ? 1 : 0), atFirst.Adopted);
            if (c.Adopted)
            {
                Assert.Equal(builds, atFirst.Builds);
                Assert.Equal(layouts, atFirst.Layouts);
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

    // The cases a host can load: the files in order with ConsultFile, or one
    // file with ReconsultFile.
    private static bool HostLoads(Adoption c, out string? reconsulted)
    {
        reconsulted = null;
        if (c.Load is null) return true;
        const string head = "reconsult('$/", tail = "')";
        if (!c.Load.StartsWith(head, System.StringComparison.Ordinal)
            || !c.Load.EndsWith(tail, System.StringComparison.Ordinal))
            return false;
        reconsulted = c.Load.Substring(head.Length, c.Load.Length - head.Length - tail.Length);
        return !reconsulted.Contains("'");
    }

    public static IEnumerable<object[]> FromTheHost()
    {
        foreach (var (name, c) in Cases)
        {
            if (!HostLoads(c, out _)) continue;
            yield return new object[] { name, "tier0" };
            yield return new object[] { name, "regions" };
        }
    }

    /// <summary>The host loads the files itself, between two queries, with the
    /// program linked: each load runs as a goal on the host's buffer, and the
    /// queries after it answer as an engine that loaded the files first. A
    /// case a goal's load adopts lays nothing out here either.</summary>
    [Theory]
    [MemberData(nameof(FromTheHost))]
    public void TheQueryAfterAHostLoad_KeepsWhatTheLoadLinked(string name, string tier)
    {
        try
        {
            var c = Cases[name];
            Assert.True(HostLoads(c, out string? reconsulted));
            Directory.CreateDirectory(CaseDir);
            WriteFiles(c.Files);
            bool tier1 = tier != "tier0";

            var cold = Started(c, tier1, withLoaded: true);
            foreach (string q in c.Before ?? System.Array.Empty<string>())
                Assert.True(cold.Query($"warm([{q}]).").Success);
            List<string> expected = After(cold, c, out _);

            var e = Started(c, tier1, withLoaded: false);
            Assert.True(e.Query("true.").Success);
            foreach (string q in c.Before ?? System.Array.Empty<string>())
            {
                Assert.True(e.Query($"warm([{q}]).").Success);
                Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            }
            // Read once the first load has run: its setup builds what the
            // queries before it left stale, and nothing after it does.
            long asGoals = e.HostLoadsAsGoals, builds = 0, layouts = 0;
            int loads = reconsulted is not null ? 1 : c.Loaded.Length;
            for (int i = 0; i < loads; i++)
            {
                if (reconsulted is not null) e.ReconsultFile(Path.Combine(CaseDir, reconsulted));
                else e.ConsultFile(Path.Combine(CaseDir, c.Loaded[i]));
                if (i == 0) (builds, layouts) = (e.ProgramProductBuilds, e.PersistentInvalidations);
            }
            List<string> after = After(e, c, out var atFirst);
            for (int i = 0; i < expected.Count; i++)
                Assert.True(after[i] == expected[i],
                    $"query {i} after the load: expected {expected[i]}, answered {after[i]}");
            if (c.Adopted)
            {
                Assert.Equal(asGoals + loads, e.HostLoadsAsGoals);
                Assert.Equal(builds, atFirst.Builds);
                Assert.Equal(layouts, atFirst.Layouts);
            }
        }
        finally
        {
            foreach (var started in _engines) started.IlPromotion.WaitForPendingPromotions(60_000);
            _engines.Clear();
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
