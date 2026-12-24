using Shumway.Compiler.Ast;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>assertz of clauses whose first argument is a key the predicate did not
/// have: an atom, an integer, a structure.</summary>
public class Chunk155cTests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);
    private static int Fid(string n, int arity) =>
        FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, arity);

    [Fact]
    public void Assertz_NewAtomKey_InPlaceNoRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        e.Query("assertz(d(c)).");
        Assert.True(e.Query("d(c).").Success);
        Assert.Single(e.QueryAll("d(c).").ToList());
        Assert.True(e.Query("d(a).").Success);
        Assert.True(e.Query("d(b).").Success);
        var xs = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new Term[] { Atom("a"), Atom("b"), Atom("c") }, xs);
    }

    [Fact]
    public void Assertz_NewIntKey_InPlaceNoRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic n/1.");
        e.Query("assertz(n(1)).");
        e.Query("assertz(n(2)).");
        e.Query("n(1).");
        e.Query("n(2).");
        e.Query("assertz(n(99)).");
        Assert.True(e.Query("n(99).").Success);
        var xs = e.QueryAll("n(X).").Select(s => ((IntTerm)s["X"]!).Value).ToList();
        Assert.Equal(new long[] { 1, 2, 99 }, xs);
    }

    [Fact]
    public void Assertz_NewKey_PreservesVarArgClauses()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- dynamic p/2.
            p(X, generic) :- atom(X).
            """);
        e.Query("assertz(p(a, 1)).");
        e.Query("assertz(p(b, 2)).");
        e.Query("p(a, _).");
        e.Query("p(b, _).");
        e.Query("assertz(p(c, 3)).");
        Assert.True(e.Query("p(c, 3).").Success);
        Assert.True(e.Query("p(c, generic).").Success);
        var cSols = e.QueryAll("p(c, X).").Select(s => s["X"]).ToList();
        Assert.Contains(Int(3), cSols);
        Assert.Contains(Atom("generic"), cSols);
    }

    [Fact]
    public void Assertz_NewStructKey_InPlace()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic p/1.");
        e.Query("assertz(p(foo(1))).");
        e.Query("assertz(p(bar(2))).");
        e.Query("p(foo(_)).");
        e.Query("p(bar(_)).");
        e.Query("assertz(p(baz(3))).");
        Assert.True(e.Query("p(baz(3)).").Success);
        var all = e.QueryAll("p(X).").Count();
        Assert.Equal(3, all);
    }

    [Fact]
    public void Assertz_FirstIntegerToAtomOnlyPredicate_FallsBack()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic m/1.");
        e.Query("assertz(m(a)).");
        e.Query("assertz(m(b)).");
        e.Query("m(a).");
        e.Query("m(b).");
        e.Query("assertz(m(42)).");
        Assert.True(e.Query("m(42).").Success);
        Assert.True(e.Query("m(a).").Success);
        Assert.True(e.Query("m(b).").Success);
    }

    [Fact]
    public void Assertz_ManyNewKeys_AllInPlace()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(a)).");
        e.Query("assertz(d(b)).");
        e.Query("d(a).");
        e.Query("d(b).");
        for (int i = 0; i < 20; i++)
            e.Query($"assertz(d(k{i})).");
        for (int i = 0; i < 20; i++)
            Assert.True(e.Query($"d(k{i}).").Success, $"d(k{i}) missing");
        Assert.True(e.Query("d(a).").Success);
        Assert.True(e.Query("d(b).").Success);
        Assert.Equal(22, e.QueryAll("d(_).").Count());
    }
}
