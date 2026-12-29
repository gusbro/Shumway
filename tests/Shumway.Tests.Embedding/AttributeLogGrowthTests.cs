using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The log of attribute changes in a goal that runs for long: a cut
/// that drops a change's trail entry leaves its record dead, and dead records
/// do not pile up, whether the goal is driven by failure or by recursion. What
/// a later unwind needs stays.</summary>
public sealed class AttributeLogGrowthTests
{
    private static PrologEngine Engine(int threshold)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = threshold;
        e.ConsultString("""
            :- use_module(library(clpfd)).
            :- use_module(library(coroutining)).
            cut_after :- put_attr(X, m, 1), ( true ; fail ), put_attr(X, m, 2), put_attr(X, n, 3), !.
            fd :- X in 1..100, Y in 1..100, X #< Y, X #> 50, Y #< 60, !.
            wait :- dif(X, a), when(nonvar(Y), true), ( true ; fail ), X = b, Y = 1, !.
            by_failure(G, N) :- ( between(1, N, _), call(G), fail ; true ).
            by_recursion(_, 0) :- !.
            by_recursion(G, N) :- call(G), M is N - 1, by_recursion(G, M).
            """);
        return e;
    }

    [Theory]
    [InlineData("by_failure", "cut_after")]
    [InlineData("by_failure", "fd")]
    [InlineData("by_failure", "wait")]
    [InlineData("by_recursion", "cut_after")]
    [InlineData("by_recursion", "fd")]
    [InlineData("by_recursion", "wait")]
    public void DeadRecordsDoNotPileUp(string driver, string goal)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = Engine(threshold);
            Assert.True(e.Query($"{driver}({goal}, 50).").Success);
            e.IlPromotion.WaitForPendingPromotions(60_000);
            using var open = e.QueryAll($"{driver}({goal}, 2000), ( true ; true ).").GetEnumerator();
            Assert.True(open.MoveNext());
            // Each has a trail entry that a backtrack would restore; a heap
            // collection takes both.
            int records = e.LiveActivation!.AttrLogCount, entries = e.LiveActivation!.WasmExtraTrailTop;
            Assert.True(records <= entries, $"{records} records for {entries} trail entries after 2,000 rounds of {goal}, threshold {threshold}");
        }
    }

    // Live records under dead ones, and dead under live: each unwind restores
    // what was there, through a cut, a catch and a second cut.
    [Theory]
    [InlineData("put_attr(X, m, 0), ( put_attr(X, m, 1), ( true ; true ), put_attr(X, m, 2), put_attr(Y, m, 9), !, fail ; get_attr(X, m, V) )", null)]
    [InlineData("t1(V)", "0")]
    [InlineData("t2(V)", "0-1")]
    [InlineData("t3(V)", "0-9")]
    public void WhatAnUnwindNeeds_IsRestored(string goal, string? value)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = new PrologEngine { Out = new StringWriter() };
            e.IlPromotion.Threshold = threshold;
            e.ConsultString("""
                change(X, N) :- put_attr(X, m, N), put_attr(_, m, N), ( true ; true ), put_attr(X, m, N), put_attr(_, k, N), !.
                t1(V) :- put_attr(X, m, 0), ( change(X, 1), change(X, 2), fail ; get_attr(X, m, V) ).
                t2(A-B) :- put_attr(X, m, 0),
                    ( change(X, 1), ( change(X, 2), change(X, 3), fail ; get_attr(X, m, B0), nb_setval(b, B0) ), fail
                    ; get_attr(X, m, A), nb_getval(b, B) ).
                t3(A-B) :- put_attr(X, m, 0), put_attr(Y, m, 9),
                    catch(( change(X, 1), change(Y, 2), change(X, 3), throw(e) ), e, true),
                    get_attr(X, m, A), get_attr(Y, m, B).
                """);
            for (int i = 0; i < 5; i++)
            {
                var s = e.Query(goal + ".");
                if (value is null) { Assert.False(s.Success); continue; }
                Assert.True(s.Success, goal);
                Assert.True(e.Query($"{goal}, V = {value}.").Success, $"{s["V"]}");
                e.IlPromotion.WaitForPendingPromotions(60_000);
            }
        }
    }
}
