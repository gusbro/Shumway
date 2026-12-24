using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>retract from a dynamic predicate with several keys and with clauses whose
/// first argument is a variable.</summary>
public class Chunk155dTests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);

    [Fact]
    public void RetractAfterPromotion_HidesClause_NoRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("assertz(d(3)).");
        e.Query("d(1).");
        e.Query("d(2).");
        Assert.True(e.Query("retract(d(2)).").Success);
        Assert.True(e.Query("d(1).").Success);
        Assert.False(e.Query("d(2).").Success);
        Assert.True(e.Query("d(3).").Success);
        var xs = e.QueryAll("d(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 3 }, xs);
    }

    [Fact]
    public void RetractAll_FromIndexedDynamic_LeavesEmpty()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        Assert.True(e.Query("retract(d(a)).").Success);
        Assert.True(e.Query("retract(d(b)).").Success);
        Assert.False(e.Query("d(_).").Success);
    }

    [Fact]
    public void Retract_PatchesBothBucketAndVarChain()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("retract(d(a)).");
        Assert.False(e.Query("d(a).").Success);
        var xs = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("b") }, xs);
    }

    [Fact]
    public void Retract_PreservesOtherKeysBucketChains()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/2.");
        e.Query("assertz(d(a, 1)).");
        e.Query("assertz(d(b, 2)).");
        e.Query("assertz(d(c, 3)).");
        e.Query("d(a, _).");
        e.Query("d(b, _).");
        e.Query("retract(d(b, 2)).");
        Assert.True(e.Query("d(a, 1).").Success);
        Assert.True(e.Query("d(c, 3).").Success);
        Assert.False(e.Query("d(b, _).").Success);
    }

    [Fact]
    public void RetractThenAssertz_SameKey_Works()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(k)).");
        e.Query("assertz(d(other)).");
        e.Query("d(k).");
        e.Query("d(other).");
        e.Query("retract(d(k)).");
        e.Query("assertz(d(k)).");
        Assert.True(e.Query("d(k).").Success);
    }

    [Fact]
    public void RetractThenAssertz_NewKey_Works()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("retract(d(a)).");
        e.Query("assertz(d(c)).");
        Assert.False(e.Query("d(a).").Success);
        Assert.True(e.Query("d(b).").Success);
        Assert.True(e.Query("d(c).").Success);
    }
}
