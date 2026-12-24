using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>assertz of a clause whose first argument is a variable: a call with any
/// key finds it, in clause order.</summary>
public class Chunk155eTests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);

    [Fact]
    public void Assertz_VarArg_AfterPromotion_VisibleInEveryBucket()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/2.");
        e.Query("assertz(d(a, 1)).");
        e.Query("assertz(d(b, 2)).");
        e.Query("d(a, _).");
        e.Query("d(b, _).");
        e.Query("assertz(d(_, generic)).");
        var aSols = e.QueryAll("d(a, X).").Select(s => s["X"]).ToList();
        Assert.Contains(Int(1), aSols);
        Assert.Contains(Atom("generic"), aSols);
        var bSols = e.QueryAll("d(b, X).").Select(s => s["X"]).ToList();
        Assert.Contains(Int(2), bSols);
        Assert.Contains(Atom("generic"), bSols);
    }

    [Fact]
    public void Assertz_VarArgClause_AddedToEveryBucket()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/1.");
        e.Query("assertz(p(a)).");
        e.Query("assertz(p(b)).");
        e.Query("assertz(p(c)).");
        e.Query("p(a).");
        e.Query("p(b).");
        e.Query("assertz(p(_)).");
        Assert.Equal(2, e.QueryAll("p(a).").Count());
        Assert.Equal(2, e.QueryAll("p(b).").Count());
        Assert.Equal(2, e.QueryAll("p(c).").Count());
        Assert.Equal(4, e.QueryAll("p(X).").Count());
    }

    [Fact]
    public void Assertz_VarArg_MixedWithIntegerBuckets()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(1)).");
        e.Query("d(a).");
        e.Query("d(1).");
        e.Query("assertz(d(_)).");
        Assert.Equal(2, e.QueryAll("d(a).").Count());
        Assert.Equal(2, e.QueryAll("d(1).").Count());
    }

    [Fact]
    public void Assertz_MultipleVarArgs_StackedInEveryChain()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("d(a).");
        e.Query("d(a).");
        for (int i = 0; i < 3; i++) e.Query("assertz(d(_)).");
        Assert.Equal(4, e.QueryAll("d(a).").Count());
        Assert.Equal(4, e.QueryAll("d(X).").Count());
    }
}
