using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-011, amendment of 2026-12-06: while a load suspends
/// promotions, the dispatch of a predicate with no compiled code is decided
/// once by address. The store's tally says how many dispatches came as far as
/// its count, and a promotion after the load says the answer was let go.</summary>
public sealed class SuspendedPromotionDispatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-suspended-{Guid.NewGuid():N}");

    public SuspendedPromotionDispatchTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private const int Calls = 20000;

    private const string Program = @"
        p(_).
        loop(0) :- !.
        loop(N) :- p(N), N1 is N - 1, loop(N1).
        ";

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // A static predicate of user's is linked under its module's name.
    private static int UserFid(string name, int arity)
        => ModuleQualify.Mangle(AtomTable.Intern("user", permanent: true).Id,
            AtomTable.Intern(name, permanent: true).Id, arity);

    private string File(string name, string text)
    {
        string path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, text);
        return path.Replace('\\', '/');
    }

    private static PrologEngine Engine()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = 32;
        e.IlPromotion.BackgroundCompilation = false;
        return e;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoopAnInitializationGoalRuns_AsksTheStoreOncePerPredicate(bool fromAGoal)
    {
        string path = File("main.pl", Program + $":- initialization(loop({Calls})).\n");
        var e = Engine();
        long before = e.IlPromotion.SuspendedRecords;
        if (fromAGoal) Assert.True(e.Query($"consult('{path}').").Success);
        else e.ConsultFile(path);
        long asked = e.IlPromotion.SuspendedRecords - before;
        // The loop ran under the suspension, or the count below says nothing.
        Assert.True(asked >= 1, "no dispatch found promotions suspended");
        Assert.True(asked < 200, $"{asked} dispatches of {2 * Calls} reached the store's count");
    }

    // The load's goal calls the program's predicates, and the query calls
    // them again after it.
    [Fact]
    public void AfterTheLoad_TheSameQueryPromotesWhatItCalledUnderIt()
    {
        var e = Engine();
        e.ConsultString(Program);
        string path = File("other.pl", ":- initialization(loop(100)).\n");
        Assert.True(e.Query($"consult('{path}'), loop({Calls}).").Success);
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    [Fact]
    public void ADynamicPredicateCalledUnderTheLoad_IsCountedForItsIndex()
    {
        string path = File("main.pl", @"
            :- dynamic(d/1).
            d(1).
            many(0) :- !.
            many(N) :- d(_), N1 is N - 1, many(N1).
            :- initialization(many(500)).
            ");
        var e = Engine();
        e.ConsultFile(path);
        Assert.True(e.JitIndexing.CallCountFor(Fid("d", 1)) >= 500,
            $"{e.JitIndexing.CallCountFor(Fid("d", 1))} calls of d/1 counted of 500");
    }
}
