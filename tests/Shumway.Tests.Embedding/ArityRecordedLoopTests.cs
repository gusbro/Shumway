using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a retry of <c>recorded/3</c> reads the chain as it
/// is then: a loop that records under the key it reads goes on to what it
/// added (ADR-015). Without the mode a retry reads what was there at the
/// first one.</summary>
public sealed class ArityRecordedLoopTests
{
    private const string Program = @"
        :- public run/5.
        seed([]).
        seed([X|Xs]) :- recordz(todo, X, _), seed(Xs).
        loop(Step, Limit, Erase) :-
            recorded(todo, X, R), write(X),
            ( Erase == yes -> erase(R) ; true ),
            X < Limit, Y is X + Step, recordz(todo, Y, _), fail.
        loop(_, _, _).
        run(Start, Step, Limit, Erase, Text) :-
            eraseall(todo), seed(Start),
            with_output_to(atom(Text), loop(Step, Limit, Erase)).
        ";

    private static string Run(bool arity, string goal)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString((arity ? ":- set_prolog_flag(arity_compat, true).\n" : "") + Program);
        var r = e.Query(goal + ".");
        Assert.True(r.Success, goal);
        return r["T"]!.ToString()!.Trim('\'');
    }

    [Theory]
    [InlineData("run([1], 1, 4, no, T)", "1234")]
    [InlineData("run([1, 2], 2, 6, no, T)", "1234567")]
    [InlineData("run([1, 2, 3], 3, 7, no, T)", "123456789")]
    // Each record erased when it is read: the retry goes on from the one
    // that followed it.
    [InlineData("run([1, 2], 2, 6, yes, T)", "1234567")]
    // Erased as the last one, before the next is recorded: nothing follows.
    [InlineData("run([1], 1, 4, yes, T)", "1")]
    public void ALoopThatRecordsUnderItsKey_ReadsWhatItAdds(string goal, string written)
        => Assert.Equal(written, Run(arity: true, goal));

    [Fact]
    public void ARetryOfAnotherCall_StartsFromTheFirstRecord()
    {
        var e = new PrologEngine();
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n");
        Assert.True(e.Query("recordz(k, a, _), recordz(k, b, _), findall(X, recorded(k, X, _), L1), L1 == [a, b], "
            + "recorded(k, b, R), erase(R), recorda(k, z, _), findall(X, recorded(k, X, _), L2), L2 == [z, a].").Success);
    }

    [Fact]
    public void WithoutTheMode_ARetryReadsWhatWasThere()
        => Assert.Equal("1", Run(arity: false, "run([1], 1, 4, no, T)"));
}
