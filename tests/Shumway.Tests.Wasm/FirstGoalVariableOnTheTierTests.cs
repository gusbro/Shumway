using Shumway.Compiler.Wasm;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Wasm;

/// <summary>A variable that is the first goal of an argument compiled in
/// place (ISO 7.6.2), with every predicate a wasm module: a goal that is a
/// predicate is called inside the module, as <c>call/1</c>'s is, and one that
/// does not convert leaves it for the host, which raises the error of the
/// whole argument.</summary>
public sealed class FirstGoalVariableOnTheTierTests(ITestOutputHelper o)
{
    private const string Corpus = """
        own(1). own(2).
        first(X) :- \+ (X, own(3)).
        all(X, L) :- findall(Y, (X, own(Y)), L).
        two(X, Y) :- \+ (X, Y, fail).
        t(G, W) :- catch(( G -> W = yes ; W = no ), error(type_error(callable, C), _),
                         W = culprit(C)).
        loop(0, _) :- !.
        loop(N, G) :- first(G), N1 is N - 1, loop(N1, G).
        """;

    [Theory]
    [InlineData("t(first(1), W), W == culprit((1, own(3)))")]
    [InlineData("t(first((1, true)), W), W == culprit(((1, true), own(3)))")]
    [InlineData("t(first(own(_)), W), W == yes")]
    [InlineData("t(first(!), W), W == yes")]
    [InlineData("t(first((own(_), !)), W), W == yes")]
    [InlineData("t(all(1, _), W), W =@= culprit((1, own(_)))")]
    [InlineData("t(all(own(_), L), W), W == yes, L == [1,2,1,2]")]
    [InlineData("t(all((own(_), !), L), W), W == yes, L == [1,2]")]
    [InlineData("t(two(1, true), W), W == culprit((1, true, fail))")]
    [InlineData("t(two(own(_), !), W), W == yes")]
    public void TheAnswerIsTheStandards(string goal)
    {
        var (engine, members) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 3; round++)
            Assert.True(engine.Query(goal + ".").Success, $"{goal}, round {round}");
        Assert.NotEmpty(members);
    }

    [Fact]
    public void AGoalThatIsAPredicate_IsCalledInsideTheModule()
    {
        var (engine, members) = TieredEngine.Build(Corpus);
        Assert.True(engine.Query("loop(50, own(_)).").Success);      // warm: promote
        Assert.NotEmpty(members);
        WasmTierDelegate.ResetDiag();
        Assert.True(engine.Query("loop(2000, own(_)).").Success);
        o.WriteLine($"deopts={WasmTierDelegate.DiagDeopts}");
        Assert.True(WasmTierDelegate.DiagDeopts < 20, $"{WasmTierDelegate.DiagDeopts} exits in 2000 calls");
    }
}
