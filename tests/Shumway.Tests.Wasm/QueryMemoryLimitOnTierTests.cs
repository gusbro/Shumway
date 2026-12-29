using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary><see cref="PrologEngine.QueryMemoryLimit"/> holds for compiled
/// modules: what they need beyond the heap and the stack they are given they
/// ask the host for, and it refuses past the limit.</summary>
public sealed class QueryMemoryLimitOnTierTests
{
    private const string Program = """
        grow(L) :- grow([x|L]).
        deep(N) :- M is N + 1, deep(M), d(_).
        points :- points.
        points.
        rep.
        rep :- rep.
        all(L) :- findall(X, (rep, X = f(a)), L).
        down(0) :- !.
        down(N) :- M is N - 1, down(M), d(_).
        list(0, []) :- !.
        list(N, [N|T]) :- M is N - 1, list(M, T).
        churn(0) :- !.
        churn(N) :- list(5000, L), last(L, 1), M is N - 1, churn(M).
        after :- down(1000), list(5000, L), findall(X, member(X, L), M), M == L.
        d(1).
        """;

    [Theory]
    [InlineData("grow([])")]
    [InlineData("deep(0)")]
    [InlineData("points")]
    [InlineData("all(_)")]
    public void AQueryPastTheLimit_GetsTheError_AndTheEngineGoesOn(string goal)
    {
        const long limit = 16L << 20;
        var (e, _) = TieredEngine.Build(Program);
        Assert.True(e.Query("after, churn(10).").Success);
        e.QueryMemoryLimit = limit;
        for (int i = 0; i < 2; i++)
        {
            var ex = Assert.Throws<ShumwayPrologException>(() => e.Query(goal + "."));
            Assert.Contains("resource_error(memory)", ex.Message);
            foreach (var _ in e.QueryAll($"catch(({goal}), error(resource_error(memory), _), true), after."))
            {
                Assert.True(Assert.Single(e.ChainPatcher.LiveActivations()).MemoryInUse <= limit);
                break;
            }
            Assert.True(e.Query("churn(300).").Success);
        }
    }
}
