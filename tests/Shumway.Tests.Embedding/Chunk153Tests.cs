using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A dynamic predicate that was called many times sees the changes made to
/// it afterwards: the next query finds a clause added and does not find one
/// retracted.</summary>
public class Chunk153Tests
{
    private static AtomTerm Atom(string n) => new(n);
    private static IntTerm Int(long v) => new(v);

    [Fact]
    public void IndexedDynamic_RetractAfterPromotion_HidesClause()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic color/1.");
        e.Query("assertz(color(red)).");
        e.Query("assertz(color(green)).");
        e.Query("assertz(color(blue)).");
        Assert.True(e.Query("color(red).").Success);
        Assert.True(e.Query("color(green).").Success);
        Assert.True(e.Query("retract(color(green)).").Success);
        Assert.True(e.Query("color(red).").Success);
        Assert.False(e.Query("color(green).").Success);
        Assert.True(e.Query("color(blue).").Success);
    }

    [Fact]
    public void IndexedDynamic_AssertzAfterPromotion_NewClauseVisible()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic d/1.");
        e.Query("assertz(d(1)).");
        e.Query("assertz(d(2)).");
        e.Query("d(1).");
        e.Query("d(2).");
        e.Query("assertz(d(3)).");
        Assert.True(e.Query("d(3).").Success);
        var xs = e.QueryAll("d(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new[] { Int(1), Int(2), Int(3) }, xs);
    }

    [Fact]
    public void ColdToHot_TriggersPersistentRebuild()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic v/1.");
        e.Query("assertz(v(a)).");
        e.Query("assertz(v(b)).");
        e.Query("assertz(v(c)).");
        Assert.True(e.Query("v(a).").Success);
        Assert.True(e.Query("v(b).").Success);
        Assert.True(e.Query("v(c).").Success);
        var xs = e.QueryAll("v(X).").Select(s => s["X"]).ToList();
        Assert.Equal(new[] { Atom("a"), Atom("b"), Atom("c") }, xs);
    }
}
