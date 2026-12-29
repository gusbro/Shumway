using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Several queries set up on one engine before the first one starts:
/// each runs its own goal, in whatever order they are read.</summary>
public sealed class OverlappingQueriesTests
{
    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.ConsultString(":- dynamic r/1.\np(1). p(2).\nq(3). q(4).\nr(5).\nadd(X) :- assertz(r(X)).\n");
        return e;
    }

    private static string All(System.Collections.Generic.IEnumerable<Solution> answers, string name)
        => string.Join(",", answers.Select(s => s[name]!.ToString()));

    [Fact]
    public void AQuerySetUpFirst_RunsItsOwnGoal()
    {
        var e = Engine();
        var xs = e.QueryAll("p(X).");
        var ys = e.QueryAll("q(Y).");
        Assert.Equal("1,2", All(xs, "X"));
        Assert.Equal("3,4", All(ys, "Y"));
    }

    [Fact]
    public void TwoReadInTurns_EachGiveTheirOwn()
    {
        var e = Engine();
        var pairs = e.QueryAll("p(X).").Zip(e.QueryAll("q(X)."), (a, b) => a["X"] + "-" + b["X"]);
        Assert.Equal("1-3,2-4", string.Join(",", pairs));
    }

    // Between the setup and the start another query ends, a clause is added
    // where its code was, and the buffer grows or is replaced by a load.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatRunsBeforeItStarts_DoesNotMoveIt(bool load)
    {
        var e = Engine();
        var xs = e.QueryAll("p(X), \\+ X = 9.");
        Assert.Equal("3,4", All(e.QueryAll("q(X), \\+ X = 9."), "X"));
        for (int i = 0; i < 2000; i++) Assert.True(e.Query($"add({i}).").Success);
        if (load) e.ConsultString("extra(1).");
        Assert.Equal("3,4", All(e.QueryAll("q(X), \\+ X = 9."), "X"));
        Assert.Equal("1,2", All(xs, "X"));
    }
}
