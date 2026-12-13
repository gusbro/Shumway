using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A query's address map takes an entry for each compiled predicate
/// a goal built at run time cannot reach by an address. The entries are read
/// from every compiled predicate's name once, and written again by the
/// queries that follow, until the compiled code or the program changes.</summary>
public sealed class CompiledCodeMarkerTests : LoadInAGoalBase
{
    private const string Program = @"q(X) :- between(1, 2, Y), X is Y * 10.
u(X) :- q(X).
";

    private PrologEngine Loaded()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "p.pl", Program, "plain.pl", "plain(1)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1_000_000;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultFile(Path.Combine(CaseDir, "p.pl"));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    [Fact]
    public void AQueryThatFollowsNoChange_WalksNoCompiledPredicate()
    {
        var e = Loaded();
        long walks = e.CompiledCodeMarkerWalks;
        Assert.True(walks > 0, "no setup walked the compiled predicates: the test would show nothing");
        Assert.True(e.Query("G = append([1], [2], L), call(G), L == [1, 2].").Success);
        Assert.True(e.Query("assertz(seen(1)), seen(_).").Success);
        Assert.True(e.Query("findall(X, u(X), [10, 20]).").Success);
        Assert.Equal(walks, e.CompiledCodeMarkerWalks);
    }

    [Fact]
    public void CodeCompiledInAQuery_IsWalkedOnce()
    {
        var e = Loaded();
        long walks = e.CompiledCodeMarkerWalks;
        e.IlPromotion.Threshold = 2;
        Assert.True(e.Query("forall(between(1, 200, _), q(_)).").Success);
        e.IlPromotion.Threshold = 1_000_000;
        Assert.True(e.IlPromotion.IsPromoted(Fid("user:q/1")), "q/1 was not compiled: the test would show nothing");
        Assert.True(e.Query("G = q(X), call(G), X == 10.").Success);
        long after = e.CompiledCodeMarkerWalks;
        Assert.True(after > walks, "no walk followed the compile");
        Assert.True(e.Query("G = u(X), call(G), X == 10.").Success);
        Assert.True(e.Query("true.").Success);
        Assert.Equal(after, e.CompiledCodeMarkerWalks);
    }
}
