using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>With the wasm tier attached, a clause retracted from a dynamic
/// predicate gives its bytes back once no activation can run it, as without the
/// tier: no module is compiled from a clause's own bytecode.</summary>
public sealed class DroppedClausesOnTheTierTests
{
    static DroppedClausesOnTheTierTests()
        => BuiltinsRegistry.Register("$tier_code_length", 1, a =>
            a.UnifyRegisterWithCell(0, Cell.Int(a.ProgramLength)));

    private const string Corpus = """
        :- dynamic(q/1).
        :- dynamic(seen/2).
        turn(0) :- !.
        turn(N) :- assertz(q(N)), retract(q(N)), M is N - 1, turn(M).
        rules(0) :- !.
        rules(N) :- assertz((seen(k, Z) :- Z is N + 1)), seen(k, V), V =:= N + 1,
            retract((seen(k, _) :- _)), M is N - 1, rules(M).
        """;

    [Theory]
    [InlineData(@"turn(200), '$tier_code_length'(A), turn(20000), '$tier_code_length'(B), B - A < 20000")]
    [InlineData(@"rules(200), '$tier_code_length'(A), rules(5000), '$tier_code_length'(B), B - A < 20000")]
    public void TheCodeSpaceStaysBounded(string goal)
    {
        var (tiered, _) = TieredEngine.Build(Corpus);
        Assert.True(tiered.Query(goal + ".").Success);
    }

    // The clause that retracts itself goes on in its own bytecode, which the
    // asserts that follow must not reuse.
    [Fact]
    public void AClauseThatRetractsItselfRunsToItsEnd()
    {
        const string corpus = """
            :- dynamic(job/2).
            :- dynamic(junk/1).
            fill(0) :- !.
            fill(N) :- assertz(junk(N)), M is N - 1, fill(M).
            job(N, done(N, X)) :- retract((job(_, _) :- _)), fill(300), findall(J, junk(J), Js), length(Js, X).
            """;
        var (tiered, _) = TieredEngine.Build(corpus);
        Assert.True(tiered.Query("job(7, D), D == done(7, 300), \\+ job(_, _).").Success);
    }
}
