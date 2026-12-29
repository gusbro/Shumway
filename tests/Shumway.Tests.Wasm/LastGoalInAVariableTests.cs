using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>A clause whose last goal is a variable returns to its caller through
/// the goal: a module pops the clause's frame, or builds none, before it jumps, so a
/// loop written that way runs in constant stack.</summary>
public sealed class LastGoalInAVariableTests
{
    private static PrologEngine Tiered(string last)
        => TieredEngine.Build(
            "dummy(_).\n"
            + "run(G) :- call(G).\n"
            + "down(0) :- !, '$stack_top'(T), nb_setval(deepest, T).\n"
            + $"down(N) :- M is N - 1, dummy(M), {last}.\n").Engine;

    [Theory]
    [InlineData("G = down(M), call(G)")]
    [InlineData("G = down, call(G, M)")]
    [InlineData("G = (true, down(M)), call(G)")]
    [InlineData("run(down(M))")]
    [InlineData("( M > -1 -> true ; dummy(M) ), G = down(M), call(G)")]
    public void ALoopRunsInConstantStack(string last)
    {
        var e = Tiered(last);
        for (int i = 0; i < 3; i++)
            Assert.True(e.Query("down(20000), nb_getval(deepest, T), T < 2000.").Success, last);
    }

    [Fact]
    public void BacktrackingFindsTheFrameItNeeds()
    {
        const string corpus =
            "one(1). one(2).\n"
            + "two(X, Y) :- one(X), one(_), G = one(Y), call(G).\n"
            + "bi(X, Y) :- one(X), one(_), G = append(Y, _, [a]), call(G).\n"
            + "plain(G) :- call(G).\n"
            + "back(X, Z) :- plain(one(X)), plain(one(Z)).\n";
        var (e, _) = TieredEngine.Build(corpus);
        for (int i = 0; i < 3; i++)
            Assert.True(e.Query(
                "findall(X-Y, two(X, Y), L), L == [1-1, 1-2, 1-1, 1-2, 2-1, 2-2, 2-1, 2-2], "
                + "findall(X-Y, bi(X, Y), M), length(M, 8), nth1(2, M, 1-[a]), "
                + "findall(X-Z, back(X, Z), B), B == [1-1, 1-2, 2-1, 2-2].").Success);
    }
}
