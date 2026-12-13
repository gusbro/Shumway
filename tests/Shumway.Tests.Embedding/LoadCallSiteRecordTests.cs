using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, clause selection amendment: a setup records, by place,
/// the calls it will link to compiled code once their callee is compiled. A
/// load in a goal keeps that record as a walk of the whole program builds it:
/// the sites of the code it replaced are gone from it and the sites of the
/// code it linked are in it. The query that runs has the record a later one
/// would build, and the setup after the load walks nothing.</summary>
public sealed class LoadCallSiteRecordTests : LoadInAGoalBase
{
    private const string Base = @"q(X) :- between(1, 2, Y), X is Y * 10.
r(1).
r(2).
";

    // q/1 compiled, r/1 not, and nothing compiled from here on: only a load
    // changes what a setup links.
    private PrologEngine Settled(params string[] files)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 2;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Probe);
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        Assert.True(e.Query("forall(between(1, 200, _), q(_)).").Success);
        Assert.True(e.IlPromotion.IsPromoted(Fid("user:q/1")), "q/1 was not compiled: the test would show nothing");
        e.IlPromotion.Threshold = 1_000_000;
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    // Tier-0 alone: every call is linked as one of code that stays bytecode,
    // and the record is empty.
    private PrologEngine Interpreted(params string[] files)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    private static byte[] Code(PrologEngine e)
        => e._persistentProgram!.AsSpan(0, e._persistentLength).ToArray();

    // What the goal's load left is what the setup after it finds, with no
    // walk, and what a walk of the whole program then builds, with no byte
    // of the code changed by it.
    private static void SameAsAWalk(PrologEngine e, long walksBefore, string? callee)
    {
        var left = e.RecordedCallSites();
        if (callee is not null) Assert.Contains(left, site => site.Callee == Fid(callee));
        else Assert.Empty(left);
        Assert.True(e.Query("true.").Success);
        Assert.Equal(walksBefore, e.CallSiteWalks);
        Assert.Equal(left, e.RecordedCallSites());
        byte[] code = Code(e);
        // A tracer set and cleared: the next setup links every call again.
        e.IlPromotion.KeepCallsInterpreted(true);
        e.IlPromotion.KeepCallsInterpreted(false);
        Assert.True(e.Query("true.").Success);
        Assert.Equal(walksBefore + 1, e.CallSiteWalks);
        Assert.Equal(left, e.RecordedCallSites());
        Assert.Equal(code, Code(e));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewCode_HasItsCallsRecordedAndLinked(bool tier1)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "new.pl", @"a(X) :- q(X), r(X).
b(X) :- r(X).
c(X) :- b(X), a(_)." });
        var e = tier1 ? Settled("base.pl") : Interpreted("base.pl");
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;
        Assert.Equal("[1,2]", Answer(e, $"consult('{Dir}/new.pl'), findall(X, b(X), R)"));
        SameAsAWalk(e, walks, tier1 ? "user:r/1" : null);
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void ALoadThatGrowsTheBuffer_KeepsTheRecord()
    {
        Directory.CreateDirectory(CaseDir);
        var big = new System.Text.StringBuilder();
        for (int i = 0; i < 6000; i++) big.Append("g_").Append(i).AppendLine("(X) :- r(X), q(_).");
        WriteFiles(new[] { "base.pl", Base, "big.pl", big.ToString() });
        var e = Settled("base.pl");
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;
        byte[] buffer = e._persistentProgram!;
        Assert.Equal("[1,1,2,2]", Answer(e, $"consult('{Dir}/big.pl'), findall(X, g_7(X), R)"));
        Assert.False(ReferenceEquals(buffer, e._persistentProgram), "the load did not grow the buffer: the test would show nothing");
        SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void AReplacedPredicate_LeavesTheRecordToItsVersion()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "p.pl", @"p(X) :- r(X).
u(X) :- p(X), q(X)." });
        var e = Settled("base.pl", "p.pl");
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;
        WriteFiles(new[] { "p.pl", @"p(X) :- q(Y), r(Z), X is Y + Z.
u(X) :- p(X), q(X)." });
        Assert.Equal("[11,12,21,22]", Answer(e, $"reconsult('{Dir}/p.pl'), findall(X, p(X), R)"));
        SameAsAWalk(e, walks, "user:r/1");
        walks = e.CallSiteWalks;
        WriteFiles(new[] { "p.pl", @"p(X) :- r(X).
u(X) :- r(X), p(X), q(X)." });
        Assert.Equal("[1,2]", Answer(e, $"reconsult('{Dir}/p.pl'), findall(X, p(X), R)"));
        SameAsAWalk(e, walks, "user:r/1");
        // The program has one p/1: the version the first load linked left it.
        int versions = 0;
        foreach (var (_, pred) in e.LinkedStatics())
            if (pred.FunctorId == Fid("user:p/1")) versions++;
        Assert.Equal(1, versions);
        Assert.Equal(2, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void AWithdrawnPredicate_LeavesTheRecord()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "w.pl", @":- module(w, [p/1, k/1]).
p(X) :- user:r(X).
k(X) :- user:r(X)." });
        var e = Settled("base.pl", "w.pl");
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;
        WriteFiles(new[] { "w.pl", @":- module(w, [k/1]).
k(X) :- user:r(X)." });
        Assert.Equal("[1,2]", Answer(e, $"consult('{Dir}/w.pl'), findall(X, w:k(X), R)"));
        SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void APredicateTurnedDynamic_LeavesTheRecord()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "p.pl", @"p(X) :- r(X).
k(X) :- r(X).", "extra.pl", @":- dynamic(p/1).
p(new)." });
        var e = Settled("base.pl", "p.pl");
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;
        Assert.Equal("[1,2,new]", Answer(e, $"consult('{Dir}/extra.pl'), findall(X, p(X), R)"));
        SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal(1, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
    }
}
