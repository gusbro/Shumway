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
}
