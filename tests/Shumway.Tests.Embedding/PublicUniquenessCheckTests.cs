using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-008: a public predicate is unique across the engine, checked
/// at a query's setup. The check reads the declarations of every module, so
/// it runs at the first setup after a change of them: a query that follows
/// no load checks nothing, and a duplicate a later load declares is still
/// refused at the next query.</summary>
public sealed class PublicUniquenessCheckTests : LoadInAGoalBase
{
    private const string A = @":- module(a).
:- public shared/1, only_a/1.
shared(from_a).
only_a(1).
";

    private const string B = @":- module(b).
:- public only_b/1.
only_b(2).
";

    private const string Clash = @":- module(c).
:- public shared/1.
shared(from_c).
";

    private PrologEngine Loaded()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "clash.pl", Clash, "plain.pl", "plain(1)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(A);
        e.ConsultString(B);
        e.ConsultString(@":- dynamic(counter/1).
counter(0).");
        Assert.True(e.Query("shared(X), X == from_a.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    [Fact]
    public void AQueryThatFollowsNoLoad_ChecksNothing()
    {
        var e = Loaded();
        long checks = e.PublicUniquenessChecks;
        Assert.True(checks > 0, "the first query checked nothing: the test would show nothing");
        Assert.True(e.Query("only_b(X), X == 2.").Success);
        Assert.Equal(checks, e.PublicUniquenessChecks);
        Assert.True(e.Query("assertz(counter(1)), retract(counter(0)).").Success);
        Assert.True(e.Query("true.").Success);
        Assert.Equal(checks, e.PublicUniquenessChecks);
    }

    [Fact]
    public void AQueryAfterALoad_ChecksOnce()
    {
        var e = Loaded();
        long checks = e.PublicUniquenessChecks;
        Assert.True(e.Query($"consult('{Dir}/plain.pl'), plain(_).").Success);
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        Assert.True(e.PublicUniquenessChecks > checks, "no check followed the load");
        long after = e.PublicUniquenessChecks;
        Assert.True(e.Query("true.").Success);
        Assert.Equal(after, e.PublicUniquenessChecks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADuplicateALaterLoadDeclares_IsRefusedAtTheNextQuery(bool loadedByAGoal)
    {
        var e = Loaded();
        Assert.True(e.Query("true.").Success);
        if (loadedByAGoal)
        {
            // The goal may be refused itself, when a setup runs inside the load.
            try { e.Query($"consult('{Dir}/clash.pl')."); }
            catch (InvalidOperationException) { }
        }
        else e.ConsultString(Clash);
        var ex = Assert.Throws<InvalidOperationException>(() => e.Query("true."));
        Assert.Contains("shared/1", ex.Message);
        // And at each query until the program is put right.
        Assert.Throws<InvalidOperationException>(() => e.Query("true."));
    }
}
