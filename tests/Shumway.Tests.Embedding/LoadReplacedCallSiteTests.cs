using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, clause selection amendment: the static region's link
/// lists the calls it left unresolved, and what defines their callee later
/// writes its address at each. A predicate a goal's load replaced, withdrew
/// or turned dynamic has no call at those places any more: its entry is a
/// jump, and the rest of its bytes may hold other code. The program the
/// queries after the goal run is the one an engine that loaded the files
/// first runs.</summary>
public sealed class LoadReplacedCallSiteTests : LoadInAGoalBase
{
    private PrologEngine Started(params string[] files)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.JitIndexing.Threshold = 3;
        e.ConsultString(Probe);
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        return e;
    }

    // d/1 crosses the threshold and is laid out indexed in place.
    private static void TurnHot(PrologEngine e)
    {
        long flips = e.HotnessFlipsInPlace;
        for (int i = 0; i < 4; i++) Assert.True(e.Query("d(a).").Success);
        Assert.Equal(flips + 1, e.HotnessFlipsInPlace);
    }

    [Fact]
    public void AReplacedCaller_KeepsItsNewClauses_WhenItsCalleeTurnsHot()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @":- dynamic(d/1).
p(X) :- d(X).", "two.pl", @"p(X) :- d(Y), X = got(Y)." });
        var e = Started("base.pl");
        Assert.True(e.Query("assertz(d(a)), assertz(d(b)), assertz(d(c)).").Success);
        Assert.Equal("[got(a),got(b),got(c)]", Answer(e, $"reconsult('{Dir}/two.pl'), findall(X, p(X), R)"));
        Assert.Equal("[got(a),got(b),got(c)]", Answer(e, "findall(X, p(X), R)"));
        Assert.Equal(1, e.LoadsAdopted);
        long layouts = e.PersistentInvalidations;
        TurnHot(e);
        Assert.Equal("[got(a),got(b),got(c)]", Answer(e, "findall(X, p(X), R)"));
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void AReplacedCaller_KeepsItsNewClauses_WhenALaterLoadDefinesItsCallee()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @":- module(m, [p/1]).
p(X) :- foo(X).", "extra.pl", @"m:foo(theirs)." });
        var e = Started("base.pl");
        Assert.True(e.Query("true.").Success);
        WriteFiles(new[] { "base.pl", @":- module(m, [p/1]).
p(mine)." });
        Assert.Equal("[mine]", Answer(e, $"consult('{Dir}/base.pl'), findall(X, p(X), R)"));
        Assert.Equal("[mine]", Answer(e, "findall(X, p(X), R)"));
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal("[mine]/[theirs]",
            Answer(e, $"consult('{Dir}/extra.pl'), findall(X, p(X), A), findall(X, m:foo(X), B), R = A/B"));
        Assert.Equal("[mine]/[theirs]", Answer(e, "findall(X, p(X), A), findall(X, m:foo(X), B), R = A/B"));
        Assert.Equal(2, e.LoadsAdopted);
    }

    [Fact]
    public void AReplacedCaller_KeepsItsNewClauses_WhenALaterGoalAssertsItsCallee()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"p(X) :- foo(X).", "two.pl", @"p(mine)." });
        var e = Started("base.pl");
        Assert.True(e.Query("true.").Success);
        Assert.Equal("[mine]", Answer(e, $"reconsult('{Dir}/two.pl'), findall(X, p(X), R)"));
        Assert.Equal("[mine]", Answer(e, "findall(X, p(X), R)"));
        Assert.Equal(1, e.LoadsAdopted);
        long adopted = e.GoalTrampolinesAdopted;
        Assert.True(e.Query("assertz(foo(theirs)).").Success);
        Assert.Equal("[mine]/[theirs]", Answer(e, "findall(X, p(X), A), findall(X, foo(X), B), R = A/B"));
        Assert.Equal(adopted + 1, e.GoalTrampolinesAdopted);
    }

    [Fact]
    public void AWithdrawnCaller_StaysUndefined_WhenItsCalleeTurnsHot()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "decl.pl", @":- dynamic(d/1).", "base.pl", @":- module(w, [p/1, q/1]).
p(X) :- user:d(X).
q(1)." });
        var e = Started("decl.pl", "base.pl");
        Assert.True(e.Query("assertz(d(a)), assertz(d(b)), assertz(d(c)).").Success);
        Assert.Equal("found", Answer(e, Called));
        WriteFiles(new[] { "base.pl", @":- module(w, [q/1]).
q(1)." });
        Assert.Equal("gone", Answer(e, $"consult('{Dir}/base.pl'), {Called}"));
        Assert.Equal("gone", Answer(e, Called));
        Assert.Equal(1, e.LoadsAdopted);
        long layouts = e.PersistentInvalidations;
        TurnHot(e);
        Assert.Equal("gone", Answer(e, Called));
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    private const string Called =
        @"catch((w:p(_) -> R = found ; R = none), error(existence_error(_, _), _), R = gone)";

    [Fact]
    public void ACallerTurnedDynamic_KeepsItsClauses_WhenItsCalleeTurnsHot()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "decl.pl", @":- dynamic(d/1).", "base.pl", @"p(X) :- d(X).
uses_p(R) :- findall(X, p(X), R).", "extra.pl", @":- dynamic(p/1).
p(new)." });
        var e = Started("decl.pl", "base.pl");
        Assert.True(e.Query("assertz(d(a)), assertz(d(b)), assertz(d(c)).").Success);
        Assert.Equal("[a,b,c,new]", Answer(e, $"consult('{Dir}/extra.pl'), uses_p(R)"));
        Assert.Equal("[a,b,c,new]", Answer(e, "uses_p(R)"));
        Assert.Equal(1, e.LoadsAdopted);
        long layouts = e.PersistentInvalidations;
        TurnHot(e);
        Assert.Equal("[a,b,c,new]", Answer(e, "uses_p(R)"));
        Assert.Equal(layouts, e.PersistentInvalidations);
    }
}
