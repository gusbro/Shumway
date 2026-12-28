using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-038: a goal built at run time resolves an imported name
/// through a map of every module's imports. The map is kept while the import
/// tables are as they were: a load that changes none builds nothing, in the
/// goal and at the setup after it, and a load that imports adds its imports
/// to the map there is.
/// A goal that loads a module is given the addresses of the names user
/// imports from that module, not of every import of user.</summary>
public sealed class RuntimeImportMapTests : LoadInAGoalBase
{
    private PrologEngine Loaded()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] {
            "m1.pl", @":- module(m1, [m1_a/1, m1_b/1]).
m1_a(1).
m1_b(2).",
            "m2.pl", @":- module(m2, [m2_a/1, m2_b/1]).
m2_a(3).
m2_b(4).",
            "plain.pl", @"plain(1).",
            "f.pl", @":- module(m4).
:- public f_calls/1.
f_calls(X) :- G = m1_a(X), call(G)." });
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultFile(Path.Combine(CaseDir, "m1.pl"));
        Assert.True(e.Query("G = m1_a(X), call(G), X == 1.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    [Fact]
    public void ALoadThatChangesNoImport_BuildsNoMap()
    {
        var e = Loaded();
        long builds = e.RuntimeImportMapBuilds;
        Assert.True(builds > 0, "the map was never built: the test would show nothing");
        Assert.True(e.Query($"consult('{Dir}/plain.pl'), plain(_), G = m1_b(X), call(G), X == 2.").Success);
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("G = m1_a(X), call(G), X == 1.").Success);
        Assert.Equal(builds, e.RuntimeImportMapBuilds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoadThatImports_AddsItsImportsToTheMap_AndItsNamesResolve(bool byAGoal)
    {
        var e = Loaded();
        long builds = e.RuntimeImportMapBuilds, linked = e.ImportsLinkedLive;
        if (byAGoal)
        {
            // The goal's own call of a name its load imported, and a goal it builds.
            Assert.True(e.Query($"consult('{Dir}/m2.pl'), m2_a(X), X == 3, G = m2_b(Y), call(G), Y == 4.").Success);
            // The names user imports from the module loaded, and no other.
            Assert.Equal(linked + 2, e.ImportsLinkedLive);
        }
        else e.ConsultFile(Path.Combine(CaseDir, "m2.pl"));
        Assert.True(e.Query("G = m2_a(X), call(G), X == 3.").Success);
        Assert.True(e.Query("G = m1_a(X), call(G), X == 1.").Success);
        Assert.Equal(builds, e.RuntimeImportMapBuilds);
    }

    // Text without a module directive given a module calls what user imports.
    [Fact]
    public void AModuleThatComesInAGoal_SeesWhatUserImports()
    {
        var e = Loaded();
        Assert.True(e.Query($"consult('{Dir}/f.pl'), f_calls(X), X == 1.").Success);
        Assert.True(e.Query("f_calls(X), X == 1.").Success);
    }

    // A module that exists only because a file gave it a clause sees them too.
    [Fact]
    public void AModuleAFileGivesAClause_SeesWhatUserImports()
    {
        var e = Loaded();
        WriteFiles(new[] { "g.pl", @"given:g_calls(X) :- G = m1_b(X), call(G)." });
        Assert.True(e.Query($"consult('{Dir}/g.pl'), given:g_calls(X), X == 2.").Success);
        Assert.True(e.Query("given:g_calls(X), X == 2.").Success);
    }

    // A module loaded again takes its new imports and loses the ones it had.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModuleLoadedAgain_ImportsWhatItsNewTextImports(bool byAGoal)
    {
        var e = Loaded();
        const string calls = @"
m5_calls(X) :- G = m1_a(X), call(G).";
        WriteFiles(new[] { "m5.pl", @":- module(m5, [m5_calls/1]).
:- use_module(m1)." + calls });
        void Load()
        {
            if (byAGoal) Assert.True(e.Query($"consult('{Dir}/m5.pl').").Success);
            else e.ConsultFile(Path.Combine(CaseDir, "m5.pl"));
        }
        Load();
        Assert.True(e.Query("m5_calls(X), X == 1.").Success);
        long builds = e.RuntimeImportMapBuilds;

        WriteFiles(new[] { "m5.pl", @":- module(m5, [m5_calls/1])." + calls });
        Load();
        Assert.True(e.Query("catch(m5_calls(X), error(existence_error(_, _), _), X = undefined), X == undefined.").Success);

        WriteFiles(new[] { "m5.pl", @":- module(m5, [m5_calls/1]).
:- use_module(m1)." + calls });
        Load();
        Assert.True(e.Query("m5_calls(X), X == 1.").Success);
        Assert.Equal(builds, e.RuntimeImportMapBuilds);
    }

    // A module that sees user's imports sees the ones a later load gives user.
    [Fact]
    public void AModuleThatSeesUsersImports_SeesTheOnesALaterLoadAdds()
    {
        var e = Loaded();
        WriteFiles(new[] { "f2.pl", @":- module(m6).
:- public f2_calls/1.
f2_calls(X) :- G = m2_a(X), call(G)." });
        Assert.True(e.Query($"consult('{Dir}/f2.pl').").Success);
        Assert.True(e.Query("catch(f2_calls(X), error(existence_error(_, _), _), X = none), X == none.").Success);
        long builds = e.RuntimeImportMapBuilds;
        Assert.True(e.Query($"consult('{Dir}/m2.pl'), f2_calls(X), X == 3.").Success);
        Assert.True(e.Query("f2_calls(X), X == 3.").Success);
        Assert.Equal(builds, e.RuntimeImportMapBuilds);
    }

    // The table holds each import once. A file without a module directive
    // reads user's, and has no copy of them.
    [Fact]
    public void AModuleThatSeesUsersImports_HasNoCopyOfThem()
    {
        var e = Loaded();
        int size = e.RuntimeImportMapSize;
        Assert.True(size > 0, "no import: the test would show nothing");
        for (int i = 0; i < 5; i++)
        {
            WriteFiles(new[] { $"n{i}.pl", $":- module(n{i}).\n:- public n{i}_calls/1.\nn{i}_calls(X) :- G = m1_a(X), call(G)." });
            e.ConsultFile(Path.Combine(CaseDir, $"n{i}.pl"));
        }
        Assert.True(e.Query("n0_calls(X), n4_calls(X), X == 1.").Success);
        Assert.Equal(size, e.RuntimeImportMapSize);
        // abolish/1 has the table built again: it is as small.
        Assert.True(e.Query("assertz(scratch(1)), abolish(scratch/1).").Success);
        Assert.True(e.Query("n0_calls(X), n4_calls(X), X == 1.").Success);
        Assert.Equal(size, e.RuntimeImportMapSize);
    }

    // What the module imports itself comes before what user imports.
    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void AModulesOwnImport_ComesBeforeUsers(int threshold)
    {
        var e = Loaded();
        e.IlPromotion.Threshold = threshold;
        WriteFiles(new[] {
            "other.pl", @":- module(other, [m1_a/1]).
m1_a(other).",
            "own.pl", @":- module(own).
:- use_module(other).
:- public own_calls/2.
own_calls(X, Y) :- G = m1_a(X), call(G), H = m1_b(Y), call(H)." });
        e.ConsultFile(Path.Combine(CaseDir, "own.pl"));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(e.Query("own_calls(X, Y), X == other, Y == 2.").Success);
            Assert.True(e.Query("G = m1_a(X), call(G), X == 1.").Success);
        }
    }
}
