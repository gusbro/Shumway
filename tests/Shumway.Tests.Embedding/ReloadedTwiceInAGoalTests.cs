using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015: a goal that loads code sees the program the next setup
/// lays out, and so does the code compiled in that goal. A predicate loaded
/// again more than once has several versions in the query's code; a caller
/// takes the last one.</summary>
public sealed class ReloadedTwiceInAGoalTests : LoadInAGoalBase
{
    private PrologEngine Loaded()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] {
            "p.pl", "p(1).", "p2.pl", "p(2).", "p3.pl", "p(3).", "p4.pl", "p(4).",
            "caller.pl", @"callp(X) :- p(X).
spin(0) :- !.
spin(N) :- callp(_), N1 is N-1, spin(N1)." });
        var e = new PrologEngine();
        e.ConsultFile(Path.Combine(CaseDir, "p.pl"));
        e.ConsultFile(Path.Combine(CaseDir, "caller.pl"));
        return e;
    }

    // Loads the text of version n in place of the file's, as an editor would.
    private string Load(int n)
    {
        File.Copy(Path.Combine(CaseDir, $"p{n}.pl"), Path.Combine(CaseDir, "p.pl"), overwrite: true);
        return $"reconsult('{Dir}/p.pl')";
    }

    private static void Hot(PrologEngine e)
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.True(e.Query("spin(200).").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACallerCompiledInTheGoal_TakesTheLastVersion(bool wait)
    {
        var e = Loaded();
        Hot(e);
        for (int n = 2; n <= 4; n++)
        {
            Assert.True(e.Query($"{Load(n)}, callp(X), X == {n}, spin(200), callp(Y), Y == {n}, p(Z), Z == {n}.").Success);
            if (wait) Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
            for (int q = 0; q < 3; q++)
            {
                Assert.True(e.Query($"callp(X), X == {n}.").Success, $"version {n}, query {q}: the caller runs another version");
                Assert.True(e.Query($"p(X), X == {n}.").Success, $"version {n}, query {q}: the call runs another version");
            }
            Hot(e);
            Assert.True(e.Query($"callp(X), X == {n}, p(Y), Y == {n}.").Success);
        }
    }

    [Fact]
    public void SeveralLoadsInOneGoal_AreEachSeen()
    {
        var e = Loaded();
        Hot(e);
        string two = Load(2);
        Assert.True(e.Query($"{two}, spin(200), callp(X), X == 2.").Success);
        Assert.True(e.Query($"reconsult('{Dir}/p.pl'), spin(200), callp(X), X == 2.").Success);
        string four = Load(4);
        Assert.True(e.Query($"{four}, spin(200), callp(X), X == 4, reconsult('{Dir}/p.pl'), spin(200), callp(Y), Y == 4.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        Assert.True(e.Query("callp(X), X == 4, p(Y), Y == 4.").Success);
    }

    // A module's file defines all it has: loaded again without a predicate,
    // that predicate goes, and no version of it is reached.
    [Fact]
    public void AVersionThenNone_TheCallIsUndefined()
    {
        var e = Loaded();
        string Module(string text)
        {
            File.WriteAllText(Path.Combine(CaseDir, "m.pl"), ":- module(m).\n:- public q/1.\n" + text);
            return $"consult('{Dir}/m.pl')";
        }
        Module("q(1).\n:- public r/1.\nr(1).");
        e.ConsultFile(Path.Combine(CaseDir, "m.pl"));
        e.ConsultString(@"callq(X) :- q(X).
spinq(0) :- !.
spinq(N) :- callq(_), N1 is N-1, spinq(N1).");
        void Hot()
        {
            for (int i = 0; i < 3; i++)
            {
                Assert.True(e.Query("spinq(200).").Success);
                Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
            }
        }
        Hot();
        for (int n = 2; n <= 3; n++)
        {
            Assert.True(e.Query($"{Module($"q({n}).")}, spinq(200), callq(X), X == {n}.").Success);
            Hot();
        }
        const string undefined = "catch((callq(_), fail), error(existence_error(procedure, _), _), true)";
        Assert.True(e.Query($"{Module(":- public r/1.\nr(1).")}, {undefined}, {undefined}.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        for (int i = 0; i < 40; i++) Assert.True(e.Query($"{undefined}.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        Assert.True(e.Query($"{undefined}.").Success);
        // And back.
        Assert.True(e.Query($"{Module("q(5).")}, spinq(200), callq(X), X == 5.").Success);
        Hot();
        Assert.True(e.Query("callq(X), X == 5.").Success);
    }

    // A public predicate has its bare name in the program. A load of its
    // module that has none, or keeps it to itself, takes the name out: in the
    // goal, and in the queries after it.
    [Theory]
    [InlineData("r(1).", false)]
    [InlineData("r(1).", true)]
    [InlineData("q(7).\nr(X) :- q(X).", false)]
    [InlineData("q(7).\nr(X) :- q(X).", true)]
    public void APublicPredicateTheNextLoadDoesNotHave_IsGone(string text, bool compiled)
    {
        var e = Loaded();
        string file = Path.Combine(CaseDir, "m.pl");
        File.WriteAllText(file, ":- module(m).\n:- public q/1.\nq(1).");
        e.ConsultFile(file);
        e.ConsultString(@"callq(X) :- q(X).
spinq(0) :- !.
spinq(N) :- callq(_), N1 is N-1, spinq(N1).");
        Assert.True(e.Query("spinq(200).").Success);
        if (compiled)
        {
            Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
            Assert.True(e.Query("spinq(200).").Success);
        }
        const string gone = "G = q(_), catch((callq(_), fail), error(existence_error(_, _), _), true), "
            + "catch((call(G), fail), error(existence_error(_, _), _), true)";
        File.WriteAllText(file, ":- module(m).\n:- public r/1.\n" + text);
        Assert.True(e.Query($"consult('{Dir}/m.pl'), {gone}, r(_).").Success);
        Assert.True(e.Query($"{gone}, r(_).").Success);
        Assert.True(e.Query("catch((q(_), fail), error(existence_error(_, _), _), true).").Success);
        File.WriteAllText(file, ":- module(m).\n:- public q/1.\nq(5).");
        Assert.True(e.Query($"consult('{Dir}/m.pl'), callq(X), X == 5.").Success);
        Assert.True(e.Query("callq(X), X == 5, q(Y), Y == 5.").Success);
    }
}
