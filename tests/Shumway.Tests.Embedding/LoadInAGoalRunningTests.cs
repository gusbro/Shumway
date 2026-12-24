using System.Collections.Generic;
using System.IO;
using System.Text;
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

    // The cases of APredicateCompiledInParts_WaitingInTheLoad_GoesOnWithTheProgramAsItIs that take seconds each.
    [Theory]
    [Trait("Category", "Slow")]
    [Trait("Area", "dynamic")]
    [Trait("Area", "il")]
    [InlineData(true, 0)]
    [InlineData(true, 850)]
    public void APredicateCompiledInParts_WaitingInTheLoad_GoesOnWithTheProgramAsItIs_Slow(bool choicePoint, int loadAt)
        => APredicateCompiledInParts_WaitingInTheLoad_GoesOnWithTheProgramAsItIs(choicePoint, loadAt);

    /// <summary>A predicate too large for one method is compiled as a head and
    /// parts, and a resume marker of a part carries the head's form of the
    /// part's cursor. One of its clauses waits in the load, which changes a
    /// name the clause calls next: the frame is found by that cursor and goes
    /// on at the clause's bytecode. Called with no clause chosen, the call
    /// also leaves a choice point in the part, which goes on at the next
    /// clause's instruction. A choice point of a part names the part and a
    /// cursor of its own: past the first part, that cursor is another
    /// clause's in the predicate as one method.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 850)]
    public void APredicateCompiledInParts_WaitingInTheLoad_GoesOnWithTheProgramAsItIs(bool choicePoint, int loadAt)
    {
        const int clauses = 900;
        var src = new StringBuilder(":- public big/3.\n")
            .Append("far(X, I) :- integer(X), ( X =:= I -> true ; X > 100000 -> fail ; X =:= I ).\n");
        for (int i = 0; i < clauses; i++)
            if (i == loadAt) src.Append("big(k").Append(i).Append(", Load, R) :- load(Load), last([a, b], R).\n");
            else
                src.Append("big(k").Append(i).Append(", X, Y) :- far(X, ").Append(i)
                    .Append("), Y = r(").Append(i).Append(").\n");
        src.Append("big(_, _, tail).\n")
            .Append("load(yes) :- ").Append(LoadInAGoalRunningCases.LoadExtra).Append(".\nload(no).\n")
            .Append(choicePoint
                ? "run(R, Load) :- findall(A, big(_, Load, A), R).\n"
                : "run(R, Load) :- big(k" + loadAt + ", Load, R), !.\n");
        var c = new LoadInAGoalRunningCases.Running(
            new[] { "base.pl", src.ToString(), "extra.pl", "last(_, mine)." },
            new[] { "base.pl" }, LoadInAGoalRunningCases.LoadExtra, "run(R, yes)", "run(R, no)",
            "run(_, no)", "big/3");
        bool parts = IlPredicateCompiler.CompileInParts;
        IlPredicateCompiler.CompileInParts = true;
        IlPredicateCompiler.LastPartCount = 0;
        try
        {
            RunningAnswersAsTheProgramIs(c, tier1: true);
            Assert.True(IlPredicateCompiler.LastPartCount >= 2, "big/3 was not cut in parts");
        }
        finally
        {
            foreach (var started in _engines) started.IlPromotion.WaitForPendingPromotions(120_000);
            _engines.Clear();
            IlPredicateCompiler.CompileInParts = parts;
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
