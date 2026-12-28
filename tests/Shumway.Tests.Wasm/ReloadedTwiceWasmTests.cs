using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-015 on the wasm tier: a predicate loaded again more than once
/// runs its last version, for a caller compiled between the loads too, and
/// one the next load does not have is undefined
/// (<c>ReloadedTwiceInAGoalTests</c> on Tier-1).</summary>
public sealed class ReloadedTwiceWasmTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-rtw-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TheCallerRunsTheLastVersion_AndOneThatIsGoneIsUndefined()
    {
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, "m.pl");
        string load = $"consult('{file.Replace('\\', '/')}')";
        void Write(string text) => File.WriteAllText(file, ":- module(m).\n:- public r/1.\nr(1).\n" + text);
        Write(":- public q/1.\nq(1).");
        var (e, _, _) = TieredEngine.BuildWithWorld(@"callq(X) :- q(X).
spinq(0) :- !.
spinq(N) :- callq(_), N1 is N-1, spinq(N1).");
        e.ConsultFile(file);
        void Hot()
        {
            for (int i = 0; i < 4; i++) Assert.True(e.Query("spinq(300).").Success);
            int caller = FunctorTable.Intern(AtomTable.Intern("user$callq", permanent: true).Id, 1);
            Assert.True(e.IlPromotion.Wasm!.Covers(caller), "the caller is not on the tier");
        }
        Hot();
        for (int n = 2; n <= 4; n++)
        {
            Write($":- public q/1.\nq({n}).");
            Assert.True(e.Query($"{load}, callq(X), X == {n}, spinq(300), callq(Y), Y == {n}.").Success);
            Assert.True(e.Query($"callq(X), X == {n}, q(Y), Y == {n}.").Success);
            Hot();
            Assert.True(e.Query($"callq(X), X == {n}, q(Y), Y == {n}.").Success);
        }
        const string gone = "catch((callq(_), fail), error(existence_error(_, _), _), true)";
        Write("");
        Assert.True(e.Query($"{load}, {gone}, r(_).").Success);
        for (int i = 0; i < 40; i++) Assert.True(e.Query($"{gone}, r(_).").Success);
        Write(":- public q/1.\nq(9).");
        Assert.True(e.Query($"{load}, callq(X), X == 9.").Success);
        Hot();
        Assert.True(e.Query("callq(X), X == 9.").Success);
    }
}
