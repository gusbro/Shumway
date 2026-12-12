using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-011, amendments of 2026-12-06 and 2026-12-07. While a load
/// reads its text no predicate is promoted, and the dispatch of one with no
/// compiled code is decided once by address: an expansion hook runs there.
/// The goals the load runs once its clauses are in place promote as any
/// other goal, and the load leaves the suspension as it found it.</summary>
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

    // The hook runs while the file that holds run(N) is read.
    private const string Hook = @"
        :- dynamic(d/1).
        d(1).
        many(0) :- !.
        many(N) :- d(_), N1 is N - 1, many(N1).
        term_expansion(run(N), []) :- loop(N).
        term_expansion(run_many(N), []) :- many(N).
        term_expansion(run_then_load(N, File), []) :- loop(N), consult(File).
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

    private static PrologEngine Engine(string program = Program)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = 32;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(program);
        return e;
    }

    private static void Load(PrologEngine e, string path, bool fromAGoal)
    {
        if (fromAGoal) Assert.True(e.Query($"consult('{path}').").Success);
        else e.ConsultFile(path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoopAnExpansionHookRuns_AsksTheStoreOncePerPredicate(bool fromAGoal)
    {
        var e = Engine(Program + Hook);
        string path = File("main.pl", $"run({Calls}).\n");
        long before = e.IlPromotion.SuspendedRecords;
        Load(e, path, fromAGoal);
        long asked = e.IlPromotion.SuspendedRecords - before;
        // The loop ran under the suspension, or the count below says nothing.
        Assert.True(asked >= 1, "no dispatch found promotions suspended");
        Assert.True(asked < 200, $"{asked} dispatches of {2 * Calls} reached the store's count");
        Assert.Null(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    // The hook calls the program's predicates under the suspension, and the
    // file it then loads calls them again from its goal, in the same query.
    [Fact]
    public void AGoalOfALoad_PromotesWhatWasCalledUnderTheSuspension()
    {
        var e = Engine(Program + Hook);
        string other = File("other.pl", $":- initialization(loop({Calls})).\n");
        string path = File("main.pl", $"run_then_load(100, '{other}').\n");
        long before = e.IlPromotion.SuspendedRecords;
        e.ConsultFile(path);
        Assert.True(e.IlPromotion.SuspendedRecords > before, "the hook did not run under the suspension");
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    [Fact]
    public void ADynamicPredicateCalledUnderTheSuspension_IsCountedForItsIndex()
    {
        var e = Engine(Program + Hook);
        int before = e.JitIndexing.CallCountFor(Fid("d", 1));
        e.ConsultFile(File("main.pl", "run_many(500).\n"));
        int counted = e.JitIndexing.CallCountFor(Fid("d", 1)) - before;
        Assert.True(counted >= 500, $"{counted} calls of d/1 counted of 500");
    }

    [Theory]
    [InlineData(":- initialization(loop(2000)).", false)]
    [InlineData(":- initialization(loop(2000)).", true)]
    [InlineData(":- loop(2000).", false)]
    [InlineData(":- loop(2000).", true)]
    public void AGoalTheLoadRuns_PromotesWhatItCalls(string goal, bool fromAGoal)
    {
        var e = Engine("");
        Load(e, File("main.pl", Program + goal + "\n"), fromAGoal);
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("p", 1)));
    }

    // The module is loaded while main.pl is read, and its goal lifts the
    // suspension: the hook that expands the next term runs under it again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoadWithinALoad_LeavesTheSuspensionAsItFoundIt(bool fromAGoal)
    {
        var e = Engine(Program + Hook);
        string inner = File("inner.pl", @"
            :- module(inner, [i/0]).
            i.
            :- initialization(i).
            ");
        string path = File("main.pl", $":- use_module('{inner}').\nrun(2000).\n");
        long before = e.IlPromotion.SuspendedRecords;
        Load(e, path, fromAGoal);
        Assert.True(e.IlPromotion.SuspendedRecords > before, "the hook did not run under the suspension");
        Assert.Null(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }

    // The rest of the goal that loads runs as it would without the load.
    [Fact]
    public void AfterALoadItsGoalMade_AGoalOfTheLoadGoesOnPromoting()
    {
        var e = Engine("");
        string other = File("other.pl", "o.\n");
        e.ConsultFile(File("main.pl", Program + $":- initialization((consult('{other}'), loop(2000))).\n"));
        Assert.NotNull(e.IlPromotion.TryGet(UserFid("loop", 1)));
    }
}
