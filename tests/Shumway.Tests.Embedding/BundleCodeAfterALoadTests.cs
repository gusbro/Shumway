using Shumway.Embedding;

namespace Shumway.Tests.Embedding;

/// <summary>A module-less program shipped as a bundle entry is that entry's
/// module, in every shape the entry takes, as the bundle compiles it and as it
/// loads. Its compiled code calls the helpers of its control constructs
/// (catch/3's) by the names the loaded program gives them. It calls what user
/// imports and not what user defines (ADR-038, fifth amendment), after a load
/// from the top level and in the goal that loads, which answers as the next
/// query (ADR-015, amendment of 2026-12-03).</summary>
public sealed class BundleCodeAfterALoadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-bcal-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    public enum Shape { Source, Bytecode, BytecodeAndIl }

    private const string Lib = @"
:- module(lib, [lp/1]).
lp(lib).";

    private const string Base = @"
:- public run/2.
run(R, Load) :- load(Load), catch(lp(R), error(E, _), R = err(E)).
load(yes) :- consult('$/extra.pl').
load(no).";

    // Another module-less entry whose lp/1 is global.
    private const string Global = @"
:- public lp/1.
lp(global).";

    private const string NoLp = "err(existence_error(procedure,lp/1))";

    [Theory]
    [InlineData(Shape.Source)]
    [InlineData(Shape.Bytecode)]
    [InlineData(Shape.BytecodeAndIl)]
    public void ACatchHelperIsTheOneTheLoadedProgramDefines(Shape shape)
    {
        Write("lp(extra).");
        var e = FromBundle(shape);
        Assert.Equal(NoLp, Answer(e, "run(R, no)"));
    }

    [Theory]
    [InlineData(Shape.Source)]
    [InlineData(Shape.Bytecode)]
    [InlineData(Shape.BytecodeAndIl)]
    public void ThePredicatesStayTheEntrysOwn(Shape shape)
    {
        Write("lp(extra).");
        var e = FromBundle(shape);
        var ex = Assert.Throws<ShumwayPrologException>(() => e.Query("load(no)."));
        Assert.Contains("existence_error", ex.Message);
    }

    [Theory]
    [InlineData(Shape.Source, true)]
    [InlineData(Shape.Bytecode, true)]
    [InlineData(Shape.BytecodeAndIl, true)]
    [InlineData(Shape.Source, false)]
    [InlineData(Shape.Bytecode, false)]
    [InlineData(Shape.BytecodeAndIl, false)]
    public void TheEntryCallsWhatUserImports(Shape shape, bool fromTheTopLevel)
    {
        Write(":- use_module('$/lib.pl').");
        var e = FromBundle(shape);
        Load(e, fromTheTopLevel, "lib");
        Assert.Equal("lib", Answer(e, "run(R, no)"));
        Assert.Equal("lib", Answer(e, "M = base, M:lp(R)"));
        Assert.Equal("lib", Answer(e, "base:lp(R)"));
    }

    [Theory]
    [InlineData(Shape.Source, true)]
    [InlineData(Shape.Bytecode, true)]
    [InlineData(Shape.BytecodeAndIl, true)]
    [InlineData(Shape.Source, false)]
    [InlineData(Shape.Bytecode, false)]
    public void TheEntryCallsWhatUserImportsOverAGlobal(Shape shape, bool fromTheTopLevel)
    {
        Write(":- use_module('$/lib.pl').");
        var e = FromBundle(shape, withGlobal: true);
        Assert.Equal("global", Answer(e, "run(R, no)"));
        Load(e, fromTheTopLevel, "lib");
        Assert.Equal("lib", Answer(e, "run(R, no)"));
    }

    // The goal's frame runs the entry's persisted IL, and the load changes
    // what that code calls: a frame no interpreter can take over (ADR-049,
    // point 17).
    [Fact]
    public void PersistedIlThatGoesOnAfterTheLoadChangesItsCallRaisesAnError()
    {
        Write(":- use_module('$/lib.pl').");
        var e = FromBundle(Shape.BytecodeAndIl, withGlobal: true);
        var ex = Assert.Throws<ShumwayPrologException>(() => e.Query("run(R, yes)."));
        Assert.Contains("system_error", ex.Message);
        Assert.Equal("lib", Answer(e, "run(R, no)"));
    }

    [Theory]
    [InlineData(Shape.Source, true)]
    [InlineData(Shape.Bytecode, true)]
    [InlineData(Shape.BytecodeAndIl, true)]
    [InlineData(Shape.Source, false)]
    [InlineData(Shape.Bytecode, false)]
    [InlineData(Shape.BytecodeAndIl, false)]
    public void TheEntryDoesNotCallWhatUserDefines(Shape shape, bool fromTheTopLevel)
    {
        Write("lp(extra).");
        var e = FromBundle(shape);
        Load(e, fromTheTopLevel, NoLp);
        Assert.Equal(NoLp, Answer(e, "run(R, no)"));
        Assert.Equal("extra", Answer(e, "lp(R)"));
    }

    [Theory]
    [InlineData(Shape.Source)]
    [InlineData(Shape.Bytecode)]
    public void UserCallsWhatTheGoalDefinesInUser(Shape shape)
    {
        Write("lp(extra).");
        var e = FromBundle(shape, entry: "user");
        Assert.Equal("extra", Answer(e, "run(R, yes)"));
        Assert.Equal("extra", Answer(e, "run(R, no)"));
    }

    [Fact]
    public void UserCodeCompiledToTierOneCallsWhatTheGoalDefines()
    {
        Write("lp(extra).");
        var e = new PrologEngine();
        e.ConsultString(Expand(@"
run(R, Load) :- load(Load), q(R).
q(R) :- catch(lp(R), error(E, _), R = err(E)).
load(yes) :- consult('$/extra.pl').
load(no).
warm :- forall(between(1, 3000, _), q(_))."));
        Assert.True(e.Query("warm.").Success);
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        Assert.True(e.IlPromotion.IsPromoted(Shumway.Core.ModuleQualify.Mangle(
            Shumway.Core.AtomTable.Intern("user", permanent: true).Id,
            Shumway.Core.AtomTable.Intern("q", permanent: true).Id, 1)), "q/1 did not promote");
        Assert.Equal(NoLp, Answer(e, "run(R, no)"));
        Assert.Equal("extra", Answer(e, "run(R, yes)"));
        Assert.Equal("extra", Answer(e, "run(R, no)"));
    }

    // Loads extra.pl from the top level, or in the entry's own goal, which
    // answers what is expected of it.
    private void Load(PrologEngine e, bool fromTheTopLevel, string inTheGoal)
    {
        if (fromTheTopLevel)
            Assert.True(e.Query($"consult('{PathOf("extra.pl")}').").Success);
        else
            Assert.Equal(inTheGoal, Answer(e, "run(R, yes)"));
    }

    private void Write(string extra)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "lib.pl"), Lib + "\n");
        File.WriteAllText(Path.Combine(_dir, "extra.pl"), Expand(extra) + "\n");
    }

    private PrologEngine FromBundle(Shape shape, string entry = "base", bool withGlobal = false)
    {
        var entries = new List<BundleEntry>();
        if (withGlobal) entries.Add(new BundleEntry("global", Global));
        entries.Add(new BundleEntry(entry, Expand(Base)));
        byte[] bytes = BundleWriter.ToBytes(new Bundle(entries.ToArray()),
            includeCompiledBytecode: shape != Shape.Source,
            includeCompiledIl: shape == Shape.BytecodeAndIl);
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(bytes));
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        return e;
    }

    private string PathOf(string file) => Path.Combine(_dir, file).Replace('\\', '/');

    private string Expand(string text) => text.Replace("$/", _dir.Replace('\\', '/') + "/");

    private static string Answer(PrologEngine e, string query)
    {
        var r = e.Query(query + ", term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }
}
