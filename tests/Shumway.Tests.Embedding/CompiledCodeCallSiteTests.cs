using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What the checks of a kept call-site record share: the state a
/// query leaves is the one the setup after it finds, with no walk of the
/// program, and the one a walk of the whole program then builds.</summary>
internal static class CallSiteRecord
{
    /// <summary>For a case that says nothing of what the record holds.</summary>
    internal const string Whatever = "*";

    internal static byte[] Code(PrologEngine e)
        => e._persistentProgram!.AsSpan(0, e._persistentLength).ToArray();

    // The record holds a call of callee, or nothing when callee is null. The
    // next setup walks nothing and changes nothing; a walk of the whole
    // program then leaves the same record, the same table of compiled code
    // and every byte of the code as it was.
    internal static void SameAsAWalk(PrologEngine e, long walksBefore, string? callee)
    {
        var left = e.RecordedCallSites();
        if (callee is null) Assert.Empty(left);
        else if (callee != Whatever) Assert.Contains(left, site => site.Callee == Fid(callee));
        Assert.True(e.Query("true.").Success);
        Assert.Equal(walksBefore, e.CallSiteWalks);
        Assert.Equal(left, e.RecordedCallSites());
        byte[] code = Code(e);
        var compiled = e.CompiledCodeSlots();
        // A tracer set and cleared: the next setup links every call again.
        e.IlPromotion.KeepCallsInterpreted(true);
        e.IlPromotion.KeepCallsInterpreted(false);
        Assert.True(e.Query("true.").Success);
        Assert.Equal(walksBefore + 1, e.CallSiteWalks);
        Assert.Equal(left, e.RecordedCallSites());
        Assert.Equal(compiled, e.CompiledCodeSlots());
        Assert.Equal(code, Code(e));
    }

    private static int Fid(string spec)
    {
        int colon = spec.IndexOf(':'), slash = spec.LastIndexOf('/');
        int name = Shumway.Core.AtomTable.Intern(spec.Substring(colon + 1, slash - colon - 1), permanent: true).Id;
        int arity = int.Parse(spec.Substring(slash + 1));
        if (colon < 0) return Shumway.Core.FunctorTable.Intern(name, arity);
        int module = Shumway.Core.AtomTable.Intern(spec.Substring(0, colon), permanent: true).Id;
        return Shumway.Core.ModuleQualify.Mangle(module, name, arity);
    }
}

/// <summary>ADR-011, clause selection amendment: compiled code that comes or
/// goes while a query runs, and a predicate refused for good, leave the
/// call sites and the table of compiled code as a walk of the whole program
/// would. The query that runs is linked at once, and the setup after it
/// walks nothing.</summary>
public sealed class CompiledCodeCallSiteTests : LoadInAGoalBase
{
    private const string Base = @"r(1).
r(2).
t(X) :- r(X).
u(X) :- q(X).
";

    private const string Q = @"q(X) :- between(1, 2, Y), X is Y * 10.
";

    // Linked, with nothing compiled, and nothing compiling until a test
    // lowers the threshold.
    private PrologEngine Linked(params string[] files)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1_000_000;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Probe);
        foreach (string f in files) e.ConsultFile(Path.Combine(CaseDir, f));
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    private static bool InTheTable(PrologEngine e, string predicate)
        => e.CompiledCodeSlots().Exists(slot => slot.Fid == Fid(predicate));

    private static void Compile(PrologEngine e, string goal, string compiled)
    {
        e.IlPromotion.Threshold = 2;
        Assert.True(e.Query($"forall(between(1, 200, _), {goal}).").Success);
        e.IlPromotion.Threshold = 1_000_000;
        Assert.True(e.IlPromotion.IsPromoted(Fid(compiled)), compiled + " was not compiled: the test would show nothing");
    }

    [Fact]
    public void CodeCompiledInAQuery_IsLinkedWithNoWalkAfter()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        long walks = e.CallSiteWalks;
        Assert.False(InTheTable(e, "user:q/1"));
        Compile(e, "q(_)", "user:q/1");
        Assert.True(InTheTable(e, "user:q/1"));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
    }

    [Fact]
    public void ACompiledPredicateLoadedAgain_LeavesTheTableAndItsCallsAreRecordedAgain()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        Compile(e, "q(_)", "user:q/1");
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
        long walks = e.CallSiteWalks, layouts = e.PersistentInvalidations;

        WriteFiles(new[] { "q.pl", @"q(X) :- between(1, 3, Y), X is Y * 100." });
        Assert.Equal("[100,200,300]", Answer(e, $"reconsult('{Dir}/q.pl'), findall(X, u(X), R)"));
        Assert.False(e.IlPromotion.IsPromoted(Fid("user:q/1")), "the load left q/1 compiled: the test would show nothing");
        Assert.False(InTheTable(e, "user:q/1"));
        // The call of q/1 in u/1 was linked to the code that went.
        CallSiteRecord.SameAsAWalk(e, walks, "user:q/1");
        Assert.Equal("[100,200,300]", Answer(e, "findall(X, u(X), R)"));
        Assert.Equal(layouts, e.PersistentInvalidations);

        // Compiled again, the recorded call is linked to the new code.
        walks = e.CallSiteWalks;
        Compile(e, "q(_)", "user:q/1");
        Assert.DoesNotContain(e.RecordedCallSites(), site => site.Callee == Fid("user:q/1"));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal("[100,200,300]", Answer(e, "findall(X, u(X), R)"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACallLinkedToCodeThatWent_ReachesEachLaterVersion(bool runsInTheGoal)
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        Compile(e, "q(_)", "user:q/1");
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
        long layouts = e.PersistentInvalidations;

        // The call of q/1 in u/1 goes back to a plain call in the goal that
        // loads, or in the query after it.
        WriteFiles(new[] { "q.pl", @"q(X) :- between(1, 3, Y), X is Y * 100." });
        if (runsInTheGoal)
            Assert.Equal("[100,200,300]", Answer(e, $"reconsult('{Dir}/q.pl'), findall(X, u(X), R)"));
        else
            Assert.True(e.Query($"reconsult('{Dir}/q.pl').").Success);
        Assert.Equal("[100,200,300]", Answer(e, "findall(X, u(X), R)"));

        WriteFiles(new[] { "q.pl", @"q(7)." });
        if (runsInTheGoal)
            Assert.Equal("[7]", Answer(e, $"reconsult('{Dir}/q.pl'), findall(X, u(X), R)"));
        else
            Assert.True(e.Query($"reconsult('{Dir}/q.pl').").Success);
        Assert.Equal("[7]", Answer(e, "findall(X, u(X), R)"));

        WriteFiles(new[] { "q.pl", @"q(8).
q(9)." });
        Assert.Equal("[8,9]", Answer(e, $"reconsult('{Dir}/q.pl'), findall(X, u(X), R)"));
        Assert.Equal("[8,9]", Answer(e, "findall(X, u(X), R)"));
        Assert.Equal(layouts, e.PersistentInvalidations);
    }

    [Fact]
    public void ACompiledDynamicPredicateMutated_LeavesTheTableWithNoWalkAfter()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q, "d.pl", @":- dynamic(d/1).
d(1).
d(2).
w(X) :- d(X)." });
        var e = Linked("base.pl", "q.pl", "d.pl");
        // The snapshot of a predicate of facts is the subject: with the fact
        // tables on, its dispatch answers from the table and compiles none.
        e.FactTables = false;
        Compile(e, "w(_)", "d/1");
        long walks = e.CallSiteWalks;
        Assert.True(InTheTable(e, "d/1"));
        Assert.Equal("[1,2,3]", Answer(e, "assertz(d(3)), findall(X, w(X), R)"));
        Assert.False(InTheTable(e, "d/1"));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal("[1,2,3]", Answer(e, "findall(X, w(X), R)"));
    }

    [Fact]
    public void APredicateRefusedForGood_HasItsCallsMadeBytecodeOnly()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q, "x.pl", @"x(X) :- no_such_predicate(X), r(X).
y(X) :- x(X)." });
        var e = Linked("base.pl", "q.pl", "x.pl");
        long walks = e.CallSiteWalks;
        Assert.Contains(e.RecordedCallSites(), site => site.Callee == Fid("user:x/1"));
        e.IlPromotion.Threshold = 2;
        Assert.True(e.Query("forall(between(1, 20, _), catch(y(_), _, true)).").Success);
        e.IlPromotion.Threshold = 1_000_000;
        Assert.True(e.IlPromotion.IsUnpromotable(Fid("user:x/1")), "x/1 was not refused: the test would show nothing");
        Assert.DoesNotContain(e.RecordedCallSites(), site => site.Callee == Fid("user:x/1"));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
    }

    [Fact]
    public void ACallOfTheQueryItself_IsNotRecordedWhenItsCalleeGoes()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        Compile(e, "q(_)", "user:q/1");
        long walks = e.CallSiteWalks;
        WriteFiles(new[] { "q.pl", @"q(X) :- between(1, 3, Y), X is Y * 100." });
        // The query's own call of q/1 was linked to the compiled code at its
        // setup, and runs after the load took that code away.
        Assert.True(e.Query($"reconsult('{Dir}/q.pl'), q(X), X =:= 300.").Success);
        Assert.False(e.IlPromotion.IsPromoted(Fid("user:q/1")), "the load left q/1 compiled: the test would show nothing");
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
    }

    [Fact]
    public void CodeBoundByHand_IsLinkedWithNoWalkAfter()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        long walks = e.CallSiteWalks;
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
        e.IlPromotion.RegisterBoundDelegate(Fid("user:q/1"), (_, _) => false, wakes: true);
        Assert.True(InTheTable(e, "user:q/1"));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
        // The call of q/1 in u/1 runs the bound code, which fails.
        Assert.Equal("[]", Answer(e, "findall(X, u(X), R)"));
    }

    [Fact]
    public void CodeBoundByHandWithContinuationMethodsOffered_IsWhatTheNextQueryStartsWith()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        long walks = e.CallSiteWalks;
        Shumway.Compiler.Il.PredicateDelegate bound = (_, _) => false;
        e.IlPromotion.RegisterBoundDelegate(Fid("user:q/1"), bound, wakes: true);
        var before = e.CompiledCodeSlots().Find(slot => slot.Fid == Fid("user:q/1"));
        // The entry counts the calls that pay for the methods from here on.
        e.IlPromotion.OfferBoundCps(Fid("user:q/1"), bound, () => null, cost: 1_000_000);
        Assert.NotEqual(before, e.CompiledCodeSlots().Find(slot => slot.Fid == Fid("user:q/1")));
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
        Assert.Equal("[]", Answer(e, "findall(X, u(X), R)"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOptimisedFormSwappedIn_IsWhatTheNextQueryStartsWith(bool onTheWorker)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1;
        e.IlPromotion.BackgroundCompilation = onTheWorker;
        e.IlPromotion.PgoSampleThreshold = 4;
        e.ConsultString(@":- public color/1.
color(red).
color(green).
color(blue).
color(yellow).
pick(X) :- color(X), X \== none.
r(1).
t(X) :- r(X).
");
        // The worker's form is swapped in by the setup that finds it ready.
        for (int i = 0; i < (onTheWorker ? 2000 : 8) && !e.IlPromotion.IsPgoOptimized(Fid("color/1")); i++)
        {
            Assert.True(e.Query("color(blue).").Success);
            if (onTheWorker && i >= 8) System.Threading.Thread.Sleep(5);
        }
        Assert.True(e.IlPromotion.IsPgoOptimized(Fid("color/1")), "color/1 was not optimised: the test would show nothing");
        e.IlPromotion.Threshold = 1_000_000;
        CallSiteRecord.SameAsAWalk(e, e.CallSiteWalks, "user:r/1");
    }

    [Fact]
    public void AQueryWhoseCodeGrowsTheBuffer_KeepsTheRecord()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "base.pl", Base, "q.pl", Q });
        var e = Linked("base.pl", "q.pl");
        Compile(e, "q(_)", "user:q/1");
        long walks = e.CallSiteWalks;
        byte[] buffer = e._persistentProgram!;
        int room = buffer.Length - e._persistentLength;
        var big = new System.Text.StringBuilder("X = [a");
        for (int i = 0; i < room / 4; i++) big.Append(",a");
        big.Append("].");
        Assert.True(e.Query(big.ToString()).Success);
        Assert.False(ReferenceEquals(buffer, e._persistentProgram), "the query did not grow the buffer: the test would show nothing");
        CallSiteRecord.SameAsAWalk(e, walks, "user:r/1");
    }
}
