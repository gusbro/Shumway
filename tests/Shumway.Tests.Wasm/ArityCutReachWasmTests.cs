using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-040: how far a <c>!</c> reaches under <c>arity_compat</c>, on
/// the wasm tier. A called goal's own constructs go to the engine, which finds
/// the cut in them.</summary>
public sealed class ArityCutReachWasmTests
{
    private const string Corpus = """
        m(1). m(2). m(3).
        t(snip) :- m(X), write(X), once(!), fail.
        t(snip) :- write(next).
        t(not) :- m(X), write(X), not((!, fail)), fail.
        t(not) :- write(next).
        t(cond) :- m(X), write(X), ( (!, fail) -> write(y) ; write(n) ), fail.
        t(cond) :- write(next).
        t(built) :- m(X), write(X), G =.. [not, (!, fail)], call(G), write(y), fail.
        t(built) :- write(next).
        t(construct) :- m(X), write(X), G = (not((!, fail)), write(y)), call(G), fail.
        t(construct) :- write(next).
        t(closure) :- m(X), write(X), call(not, (!, fail)), write(y), fail.
        t(closure) :- write(next).
        t(findall) :- findall(X, (m(X), once(!)), L), write(L).
        go(N) :- t(N), !.
        go(_) :- write(' no').
        """;

    [Theory]
    [InlineData("snip", "1 no", "123next")]
    [InlineData("not", "1 no", "123next")]
    [InlineData("cond", "1 no", "1n2n3nnext")]
    [InlineData("built", "123next", "1y2y3ynext")]
    [InlineData("construct", "123next", "1y2y3ynext")]
    [InlineData("closure", "123next", "1y2y3ynext")]
    [InlineData("findall", "[1]", "[1,2,3]")]
    public void ACut_ReachesTheClause_OrTheCalledGoal(string name, string arity, string standard)
    {
        foreach (bool mode in new[] { true, false })
        {
            string flag = mode ? ":- set_prolog_flag(arity_compat, true).\n" : "";
            var (tier, _, _) = TieredEngine.BuildWithWorld(flag + Corpus, wasmThreshold: 1);
            Assert.Equal(mode, tier.Query("current_prolog_flag(arity_compat, true).").Success);
            // Twice: the second call runs the module the first one promoted.
            for (int round = 0; round < 2; round++)
            {
                var output = new StringWriter();
                tier.Out = output;
                Assert.True(tier.Query($"go({name}).").Success);
                Assert.Equal(mode ? arity : standard, output.ToString());
            }
        }
    }
}
