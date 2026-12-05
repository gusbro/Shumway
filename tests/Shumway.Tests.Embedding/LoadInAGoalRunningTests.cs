using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Il;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Code running at a load (the goal's body, its callers' frames and
/// their choice points) goes on with the program as it is (ADR-049, points 13
/// to 17), on Tier-0, in regions and as one method per predicate. Exclusive:
/// the runs of one method per predicate switch the IL compiler's region
/// statics, which every engine in the process reads.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class LoadInAGoalRunningTests : LoadInAGoalBase
{
    private static Dictionary<string, LoadInAGoalRunningCases.Running> RunningCases
        => LoadInAGoalRunningCases.Cases;

    public static IEnumerable<object[]> AllRunning()
    {
        foreach (string name in RunningCases.Keys)
        {
            yield return new object[] { name, "tier0" };
            yield return new object[] { name, "regions" };
            yield return new object[] { name, "methods" };
        }
    }

    private PrologEngine Started(LoadInAGoalRunningCases.Running c, bool tier1)
    {
        var e = new PrologEngine();
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        foreach (string f in c.Start)
            e.ConsultFile(Path.Combine(CaseDir, f));
        return e;
    }

    [Theory]
    [MemberData(nameof(AllRunning))]
    public void CodeRunningAtTheLoadAnswersAsTheProgramIs(string name, string tier)
    {
        // "methods": each predicate a method of its own, whose choice points
        // are the compiled ones of the side stack.
        bool rc = IlPredicateCompiler.RegionCompile, one = IlPredicateCompiler.OneMemberRegions;
        if (tier == "methods")
        {
            IlPredicateCompiler.RegionCompile = false;
            IlPredicateCompiler.OneMemberRegions = false;
        }
        try
        {
            RunningAnswersAsTheProgramIs(RunningCases[name], tier != "tier0");
        }
        finally
        {
            foreach (var started in _engines) started.IlPromotion.WaitForPendingPromotions(60_000);
            _engines.Clear();
            IlPredicateCompiler.RegionCompile = rc;
            IlPredicateCompiler.OneMemberRegions = one;
        }
    }

    // The engines a case started: they finish their promotions before the
    // compiler's switches are put back.
    private readonly List<PrologEngine> _engines = new();

    private void RunningAnswersAsTheProgramIs(LoadInAGoalRunningCases.Running c, bool tier1)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(c.Files);

        var cold = Started(c, tier1);
        _engines.Add(cold);
        Assert.True(cold.Query(Expand(c.Load) + ".").Success);
        string expected = Answer(cold, c.Next);

        var e = Started(c, tier1);
        _engines.Add(e);
        if (tier1 && c.Compiled is not null)
        {
            Assert.True(e.Query($"warm([{c.Warm}]).").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(Fid(c.Compiled)), $"{c.Compiled} did not promote");
        }
        string goal = Answer(e, Expand(c.Goal));
        string next = Answer(e, c.Next);
        Assert.True(goal == expected && next == expected,
            $"\nexpected {expected}\ngoal     {goal}\nnext     {next}");
    }
}
