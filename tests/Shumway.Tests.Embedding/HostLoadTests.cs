using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, clause selection amendment: a load the host asks for once
/// the program is linked (<c>ConsultFile</c>, <c>ConsultString</c> and their
/// reconsult forms) runs as a goal on the host's buffer, and the next setup
/// adopts it. The host sees what it saw from a load before the first query:
/// the same program, the same exceptions. Before the first query, with a
/// query open, and from inside a running goal, the load only marks the
/// program stale.</summary>
public sealed class HostLoadTests : LoadInAGoalBase
{
    private PrologEngine Linked(params string[] files)
    {
        var e = Fresh(files);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    private PrologEngine Fresh(params string[] files)
    {
        Directory.CreateDirectory(CaseDir);
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;
        e.ConsultString(Probe);
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        return e;
    }

    private string At(string file) => Path.Combine(CaseDir, file);

    [Fact]
    public void BeforeTheFirstQuery_ALoadOnlyMarksTheProgram()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1)." });
        var e = Fresh("base.pl");
        e.ConsultString("q(2).");
        Assert.Equal(0, e.HostLoadsAsGoals);
        Assert.Equal("[1,2]", Answer(e, "findall(X, q(X), R)"));
    }

    [Fact]
    public void TextTheHostLoads_IsAdopted()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1).
p(X) :- q(X)." });
        var e = Linked("base.pl");
        Assert.Equal("[1]", Answer(e, "findall(X, p(X), R)"));
        long layouts = e.PersistentInvalidations, builds = e.ProgramProductBuilds, adopted = e.LoadsAdopted;
        e.ConsultString("q(2).\nr(a).");
        Assert.Equal(1, e.HostLoadsAsGoals);
        Assert.Equal("[1,2]/[a]", Answer(e, "findall(X, p(X), A), findall(X, r(X), B), R = A/B"));
        e.ReconsultString("q(3).");
        Assert.Equal(2, e.HostLoadsAsGoals);
        Assert.Equal("[3]/[a]", Answer(e, "findall(X, p(X), A), findall(X, r(X), B), R = A/B"));
        Assert.Equal(adopted + 2, e.LoadsAdopted);
        Assert.Equal(layouts, e.PersistentInvalidations);
        Assert.Equal(builds, e.ProgramProductBuilds);
    }

    [Fact]
    public void TheGoalsOfAFileTheHostLoads_RunOnce_AndSeeTheFile()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @":- dynamic(seen/1).", "extra.pl", @"r(1).
r(2).
:- findall(X, r(X), L), assertz(seen(L)).
:- initialization(assertz(seen(started)))." });
        var e = Linked("base.pl");
        e.ConsultFile(At("extra.pl"));
        Assert.Equal(1, e.HostLoadsAsGoals);
        Assert.Equal("[[1,2],started]", Answer(e, "findall(X, seen(X), R)"));
    }

    public static class Hosted
    {
        internal static string? File;

        [PrologPredicate("host_load_from_a_goal/0")]
        public static bool LoadFromAGoal(Activation engine)
        {
            ((PrologEngine)engine.Host!).ConsultFile(File!);
            return true;
        }
    }

    [Fact]
    public void FromInsideARunningGoal_ALoadOnlyMarksTheProgram()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1).", "extra.pl", @"r(1)." });
        var e = Fresh("base.pl");
        e.RegisterPredicates(typeof(Hosted));
        Assert.True(e.Query("true.").Success);
        Hosted.File = At("extra.pl");
        Assert.True(e.Query("host_load_from_a_goal, q(1).").Success);
        Assert.Equal(0, e.HostLoadsAsGoals);
        Assert.Equal("[1]", Answer(e, "findall(X, r(X), R)"));
    }

    [Fact]
    public void WithAQueryOpen_ALoadOnlyMarksTheProgram()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1).
q(2).
q(3).", "extra.pl", @"r(1)." });
        var e = Linked("base.pl");
        var seen = new List<string>();
        foreach (var solution in e.QueryAll("q(X)."))
        {
            seen.Add(solution.Bindings["X"].ToString()!);
            if (seen.Count == 1) e.ConsultFile(At("extra.pl"));
        }
        Assert.Equal(new[] { "1", "2", "3" }, seen);
        Assert.Equal(0, e.HostLoadsAsGoals);
        Assert.Equal("[1]", Answer(e, "findall(X, r(X), R)"));
    }

    [Fact]
    public void UnderDebugCode_ALoadOnlyMarksTheProgram()
    {
        Directory.CreateDirectory(CaseDir);
        var e = new PrologEngine();
        e.ConsultString(Probe);
        e.ConsultString(":- set_prolog_flag(compile_mode, debug).\nq(1).");
        Assert.True(e.Query("q(1).").Success);
        e.ConsultString("r(1).");
        Assert.Equal(0, e.HostLoadsAsGoals);
        Assert.Equal("[1]", Answer(e, "findall(X, r(X), R)"));
    }

    // The library's file is loaded by the load that imports it, not by a
    // goal of its own.
    [Fact]
    public void ALibraryAHostLoadImports_IsLoadedByThatLoad()
    {
        Directory.CreateDirectory(Path.Combine(CaseDir, "lib"));
        WriteFiles(new[] { "base.pl", @"q(1).", "lib/hostlib.pl", @":- module(hostlib, [hl/1]).
hl(1).
hl(2)." });
        var e = Linked("base.pl");
        e.ConsultString($":- assertz(library_directory('{Dir}/lib')).");
        e.ConsultString(":- use_module(library(hostlib)).\np(X) :- hl(X).");
        Assert.Equal(2, e.HostLoadsAsGoals);
        Assert.Equal("[1,2]", Answer(e, "findall(X, p(X), R)"));
    }

    // What the host gets from a load that does not go through, by the kind of
    // exception and its message, and the program the engine is left with.
    private (string Thrown, string After) Outcome(bool linked, Action<PrologEngine> load, string probe)
    {
        var e = Fresh("base.pl");
        if (linked) Assert.True(e.Query("true.").Success);
        string thrown = "none";
        try { load(e); }
        catch (Exception ex) { thrown = ex.GetType().Name + ": " + ex.Message; }
        if (linked) Assert.Equal(1, e.HostLoadsAsGoals);
        else Assert.Equal(0, e.HostLoadsAsGoals);
        return (thrown, Answer(e, probe));
    }

    public static IEnumerable<object[]> Refused()
    {
        yield return new object[] { "missing", "" };
        yield return new object[] { "not_contiguous", @"a(1).
b(1).
a(2)." };
        yield return new object[] { "a_goal_that_halts", @"r(1).
:- halt(3).
r(2)." };
        yield return new object[] { "a_goal_that_throws", @"r(1).
:- throw(stop).
r(2)." };
        yield return new object[] { "a_goal_that_fails", @"r(1).
:- fail.
r(2)." };
        yield return new object[] { "a_syntax_error", @"r(1).
r(2 :- .
r(3)." };
        yield return new object[] { "an_unknown_directive", @"r(1).
:- dynamic(3).
r(2)." };
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void ALoadThatDoesNotGoThrough_ReachesTheHostAsBeforeTheFirstQuery(string name, string text)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1)." });
        if (name != "missing") WriteFiles(new[] { name + ".pl", text });
        const string probe = @"outcomes([q(_), r(_), a(_), b(_)], R)";
        var before = Outcome(linked: false, e => e.ConsultFile(At(name + ".pl")), probe);
        var after = Outcome(linked: true, e => e.ConsultFile(At(name + ".pl")), probe);
        Assert.Equal(before.Thrown, after.Thrown);
        Assert.Equal(before.After, after.After);
    }

    [Fact]
    public void AHaltingGoalOfAFile_LeavesItsCode()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", @"q(1).", "stop.pl", @":- halt(3)." });
        var e = Linked("base.pl");
        var halt = Assert.Throws<PrologHaltException>(() => e.ConsultFile(At("stop.pl")));
        Assert.Equal(3, halt.ExitCode);
        Assert.Equal(3, e.LastHaltExitCode);
        Assert.Equal(1, e.HostLoadsAsGoals);
    }
}
