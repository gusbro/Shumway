using System.Linq;
using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary><c>ifthen/2</c> and <c>ifthenelse/3</c> are control constructs:
/// a cut in Then or Else cuts the clause, also when the goal is built at run
/// time and reaches <c>'$call'/2</c> inside a module. The prelude still has
/// predicates of those names, which a baked prelude puts in the world, and
/// the module would jump to them by their marker: the cut stayed in them.
/// The host hands the goal to the construct's helper with the barrier, and
/// the module leaves it to the host.</summary>
public sealed class IfThenCutTests
{
    private const string Corpus = """
        item(1). item(2). item(3).
        by_then(X) :- item(X), ifthen(X >= 2, !).
        built(L) :- G = (item(X), ifthen(X >= 2, !)), findall(X, G, L).
        built_else(L) :- G = (item(X), ifthenelse(X < 2, true, !)), findall(X, G, L).
        """;

    private static string NameOf(int functorId)
    {
        var (atom, arity) = FunctorTable.Lookup(functorId);
        return AtomTable.GetById(atom)?.Name + "/" + arity;
    }

    [Fact]
    public void AGoalBuiltAtRunTime_CutsTheClauseInTheModule()
    {
        var (engine, members, world) = TieredEngine.BuildWithWorld(Corpus);
        Assert.True(engine.Query("built(L).").Success);
        // The prelude's predicates of the names, in the world as a baked
        // prelude has them.
        var env = new EngineWasmCompileEnv();
        int installed = 0;
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(engine))
        {
            if (NameOf(pred.FunctorId) is not ("ifthen/2" or "ifthenelse/3")) continue;
            var member = new WasmGroupMember(pred, addr, null);
            TieredEngine.InstallOne(world, member, env, engine.IlPromotion);
            members.Add(member);
            installed++;
        }
        Assert.Equal(2, installed);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(engine.Query("findall(X, by_then(X), L), L == [1, 2].").Success, $"by_then, run {i}");
            Assert.True(engine.Query("built(L), L == [1, 2].").Success, $"built, run {i}");
            Assert.True(engine.Query("built_else(L), L == [1, 2].").Success, $"built_else, run {i}");
        }
        // Where the module would have jumped from is in the world too.
        Assert.Contains("$call_conj/3", members.Select(m => NameOf(m.Predicate.FunctorId)));
    }
}
