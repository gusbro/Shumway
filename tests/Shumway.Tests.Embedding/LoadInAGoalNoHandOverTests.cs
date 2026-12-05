using Shumway.Compiler.Il;
using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-049 (point 17): compiled code a load retires while the goal
/// runs it, where no bytecode or point lets the interpreter take it over (a
/// bundle's persisted IL, code compiled for the debugger), raises a system
/// error; it never goes on as the program no longer is. Exclusive: a case
/// switches the IL compiler's debug mode, which every engine in the process
/// reads.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class LoadInAGoalNoHandOverTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-lign-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // The load redefines the predicate whose clause runs it, and the clause
    // goes on after the load, in the same method.
    private const string RunsTheLoad = @"
run(R, yes) :- consult('$/extra.pl'), p(R).
run(R, no) :- p(R).
p(old).";

    private const string Redefines = @"
run(R, _) :- p(R).
p(new).";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BundleCodeThatGoesOnAfterTheLoadRaisesAnError(bool forTheDebugger)
    {
        var e = FromBundle(RunsTheLoad, Redefines, forTheDebugger);
        Assert.Equal("old", Answer(e, "run(R, no)"));
        AssertSystemError(e, "run(R, yes)");
    }

    [Fact]
    public void BundleCodeWhoseLastGoalIsTheLoadAnswers()
    {
        var e = FromBundle(@"
run(yes) :- consult('$/extra.pl').
run(no).", @"
run(_).");
        Assert.True(e.Query("run(yes).").Success);
        Assert.True(e.Query("run(no).").Success);
    }

    [Fact]
    public void BundleFrameWaitingInAPredicateTheLoadRedefinesRaisesAnError()
    {
        var e = FromBundle(@"
run(R, Load) :- load(Load), p(R).
load(yes) :- consult('$/extra.pl').
load(no).
p(old).", Redefines);
        Assert.Equal("old", Answer(e, "run(R, no)"));
        AssertSystemError(e, "run(R, yes)");
    }

    [Fact]
    public void CodeCompiledForTheDebuggerThatRunsTheLoadRaisesAnError()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "base.pl"), Expand(@"
run(R, Load) :- ( Load == yes -> consult('$/extra.pl') ; true ), last([a, b], R).
warm :- forall(between(1, 3000, _), run(_, no)).") + "\n");
        File.WriteAllText(Path.Combine(_dir, "extra.pl"), "last(_, mine).\n");
        bool was = IlPredicateCompiler.DebugMode;
        IlPredicateCompiler.DebugMode = true;
        try
        {
            var e = new PrologEngine();
            e.ConsultFile(Path.Combine(_dir, "base.pl"));
            Assert.True(e.Query("warm.").Success);
            Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
            Assert.True(e.IlPromotion.IsPromoted(UserFid("run", 2)), "run/2 did not promote");
            AssertSystemError(e, "run(R, yes)");
        }
        finally
        {
            IlPredicateCompiler.DebugMode = was;
        }
    }

    private PrologEngine FromBundle(string program, string extra, bool forTheDebugger = false)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "extra.pl"), Expand(extra) + "\n");
        bool was = IlPredicateCompiler.DebugMode;
        IlPredicateCompiler.DebugMode = forTheDebugger;
        byte[] bytes;
        try
        {
            // An entry named user is the program a top level consults: the
            // load the clause runs redefines that program's predicates.
            bytes = BundleWriter.ToBytes(new Bundle(new[] { new BundleEntry("user", Expand(program)) }),
                includeCompiledBytecode: true, includeCompiledIl: true);
        }
        finally
        {
            IlPredicateCompiler.DebugMode = was;
        }
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(bytes));
        // The clause that runs the load is the bundle's compiled code.
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(UserFid("run", 2)) || e.IlPromotion.IsPromoted(UserFid("run", 1)),
            "the bundle's run is not compiled");
        return e;
    }

    private static int UserFid(string name, int arity)
        => ModuleQualify.Mangle(AtomTable.Intern("user", permanent: true).Id,
            AtomTable.Intern(name, permanent: true).Id, arity);

    private string Expand(string text) => text.Replace("$/", _dir.Replace(Path.DirectorySeparatorChar, '/') + "/");

    private static string Answer(PrologEngine e, string query)
    {
        var r = e.Query(query + ", term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }

    private static void AssertSystemError(PrologEngine e, string query)
    {
        var ex = Assert.Throws<ShumwayPrologException>(() => e.Query(query + "."));
        Assert.Contains("system_error", ex.Message);
    }
}
