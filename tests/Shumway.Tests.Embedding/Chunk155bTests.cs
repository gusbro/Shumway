using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>assertz on a dynamic predicate that was called many times, of a clause
/// whose first argument is a key the predicate has or a new one.</summary>
public class Chunk155bTests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);

    [Fact]
    public void Assertz_SameKey_AfterPromotion_VisibleWithoutRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("assertz(d(a)).");
        var aSols = e.QueryAll("d(a).").Count();
        Assert.Equal(2, aSols);
        var allSols = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("a"), Atom("b"), Atom("a") }, allSols);
    }

    [Fact]
    public void Assertz_SameKey_MultiplePer_ExtensibleChain()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(k)).");
        e.Query("assertz(d(other)).");  // makes 2 buckets
        e.Query("d(k).");
        e.Query("d(other).");
        e.Query("assertz(d(k)).");
        e.Query("assertz(d(k)).");
        e.Query("assertz(d(k)).");
        Assert.Equal(4, e.QueryAll("d(k).").Count());
        Assert.Single(e.QueryAll("d(other).").ToList());
    }

    [Fact]
    public void Assertz_IntegerKey_SameKeyExtension()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic n/1.");
        e.Query("assertz(n(1)).");
        e.Query("assertz(n(2)).");
        e.Query("n(1).");
        e.Query("n(2).");
        e.Query("assertz(n(1)).");
        Assert.Equal(2, e.QueryAll("n(1).").Count());
        Assert.Single(e.QueryAll("n(2).").ToList());
        var all = e.QueryAll("n(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 2, 1 }, all);
    }

    [Fact]
    public void Assertz_NewKey_FallsBackToRebuild_AndStillCorrect()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("assertz(d(c)).");
        Assert.True(e.Query("d(c).").Success);
        Assert.True(e.Query("d(a).").Success);
        Assert.True(e.Query("d(b).").Success);
    }

    [Fact]
    public void Assertz_WithinQuery_NewClauseVisible_ForSameKey()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(k)).");
        e.Query("d(k).");
        e.Query("d(k).");
        Assert.True(e.Query("assertz(d(k)), d(k), d(k).").Success);
    }

    [Fact]
    public void Retract_OnHotIndexed_StillCorrect_ViaRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("assertz(d(3)).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("retract(d(2)).");
        var xs = e.QueryAll("d(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 3 }, xs);
    }

    [Fact]
    public void ColdDynamic_StillUsesIncrementalChainExtension()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        Assert.True(e.Query(
            "assertz(d(1)), d(1), assertz(d(2)), d(2), assertz(d(3)), d(3).").Success);
    }
}
