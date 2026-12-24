using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>asserta on a dynamic predicate with several keys: the new clause answers
/// first, for its key and for a call with a variable.</summary>
public class Chunk155fTests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);

    [Fact]
    public void Asserta_SameKey_AfterPromotion_PrependedToBucketAndVarChains()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("asserta(d(a)).");
        Assert.Equal(2, e.QueryAll("d(a).").Count());
        var xs = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("a"), Atom("a"), Atom("b") }, xs);
    }

    [Fact]
    public void Asserta_NewKey_AfterPromotion_NewBucketCreated()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("asserta(d(c)).");
        Assert.True(e.Query("d(c).").Success);
        var xs = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("c"), Atom("a"), Atom("b") }, xs);
    }

    [Fact]
    public void Asserta_VarArg_PrependedToEveryBucket()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/2.");
        e.Query("assertz(d(a, 1)).");
        e.Query("assertz(d(b, 2)).");
        e.Query("d(a, _).");
        e.Query("d(b, _).");
        e.Query("asserta(d(_, generic)).");
        var aSols = e.QueryAll("d(a, X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("generic"), Int(1) }, aSols);
        var bSols = e.QueryAll("d(b, X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("generic"), Int(2) }, bSols);
    }

    [Fact]
    public void Asserta_ThenAssertz_SameKey_Ordering()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("d(1).");
        e.Query("d(1).");
        e.Query("asserta(d(0)).");
        e.Query("assertz(d(2)).");
        var xs = e.QueryAll("d(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 0, 1, 2 }, xs);
    }

    [Fact]
    public void Asserta_MultipleSameKey_Stacks()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(99)).");
        e.Query("d(1).");
        e.Query("d(99).");
        for (int i = 2; i <= 4; i++)
            e.Query($"asserta(d({i})).");
        var xs = e.QueryAll("d(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 4, 3, 2, 1, 99 }, xs);
    }

    [Fact]
    public void AssertaThenRetract_OnIndexed_Works()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(z)).");
        e.Query("d(a).");
        e.Query("d(z).");
        e.Query("asserta(d(b)).");
        e.Query("retract(d(a)).");
        Assert.False(e.Query("d(a).").Success);
        Assert.True(e.Query("d(b).").Success);
        Assert.True(e.Query("d(z).").Success);
    }
}
