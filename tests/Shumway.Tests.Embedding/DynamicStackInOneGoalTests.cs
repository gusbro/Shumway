using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A dynamic predicate used as a stack or as a list of work, in one
/// goal that runs for long: the code the clauses take is used again, and what
/// a retract costs does not grow with the clauses there are.</summary>
public sealed class DynamicStackInOneGoalTests
{
    private static PrologEngine Engine()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString("""
            :- dynamic st/1, d/2.
            push_pop(N) :- ( between(1, N, I), asserta(st(I)), retract(st(_)), fail ; true ).
            deep(N) :- ( between(1, N, I), asserta(st(I)), asserta(st(x)), retract(st(x)), retract(st(I)), fail ; true ).
            push_one(N) :- ( between(1, N, I), asserta(st(I)), retract(st(I)), fail ; true ).
            queue(N) :- ( between(1, N, I), assertz(st(I)), retract(st(_)), fail ; true ).
            fill(N) :- ( between(1, N, I), assertz(d(I, I)), fail ; true ).
            work :- ( d(I, _), retract(d(I, _)), fail ; true ).
            """);
        return e;
    }

    // The bytes the program has grown by while the goal is open: its end gives
    // back what it took past the other clauses.
    private static int Growth(PrologEngine e, string goal, int n)
    {
        Assert.True(e.Query($"{goal}(100).").Success);
        int before = e._persistentLength;
        using var open = e.QueryAll($"{goal}({n}), \\+ st(_), ( true ; true ).").GetEnumerator();
        Assert.True(open.MoveNext());
        return e._persistentLength - before;
    }

    [Theory]
    [InlineData("push_pop")]
    [InlineData("push_one")]
    [InlineData("deep")]
    [InlineData("queue")]
    public void ItsCodeIsUsedAgain(string goal)
    {
        int growth = Growth(Engine(), goal, 10_000);
        Assert.True(growth < 2_000, $"{growth} bytes for 10,000 rounds");
    }

    // A stack that is never empty, and one whose elements are read back.
    [Fact]
    public void WhatIsOnTheStack_StaysAsItIsPushedOver()
    {
        var e = Engine();
        Assert.True(e.Query("asserta(st(a)), asserta(st(b)), asserta(st(c)).").Success);
        Assert.True(e.Query("between(1, 1000, I), asserta(st(I)), retract(st(I)), fail ; true.").Success);
        Assert.True(e.Query("findall(X, st(X), [c, b, a]).").Success);
        Assert.True(e.Query("retract(st(c)), retract(st(b)), retract(st(a)), \\+ st(_), asserta(st(d)), findall(X, st(X), [d]).").Success);
    }

    // A goal that is reading the dead head when others are pushed over it.
    [Fact]
    public void AnOpenEnumeration_KeepsWhatItBeganWith()
    {
        var e = Engine();
        Assert.True(e.Query("asserta(st(b)), asserta(st(a)).").Success);
        Assert.True(e.Query("findall(X, ( st(X), ( X == a -> retract(st(a)), push_one(200) ; true ) ), [a, b]).").Success);
        Assert.True(e.Query("findall(X, st(X), [b]).").Success);
    }

    [Fact]
    public void RetractingWhatAGoalEnumerates_IsLinear()
    {
        long Sets(int n)
        {
            var e = Engine();
            Assert.True(e.Query($"fill({n}).").Success);
            Assert.True(e.Query("work.").Success);
            Assert.False(e.Query("d(_, _).").Success);
            return e.ChainAddressSetsBuilt;
        }
        long small = Sets(2_000), large = Sets(8_000);
        // Each builds a set of every clause: as many for four times the clauses.
        Assert.True(large <= small + 100, $"{small} sets for 2,000 clauses, {large} for 8,000");
        Assert.True(large > 0, "nothing was enumerated while it was retracted");
    }
}
