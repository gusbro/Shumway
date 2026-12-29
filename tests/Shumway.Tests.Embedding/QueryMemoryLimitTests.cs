using System;
using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><see cref="PrologEngine.QueryMemoryLimit"/>: what a query takes
/// for its terms, stack, trails and collected solutions stays within it, and
/// past it the query gets an error the engine survives.</summary>
public class QueryMemoryLimitTests
{
    private const long Mega = 1024 * 1024;

    private const string Program = @"
        grow(L) :- grow([x|L]).
        deep(N) :- M is N + 1, deep(M), d(_).
        down(0) :- !.
        down(N) :- M is N - 1, down(M), d(_).
        keep(L) :- L = [_|T], keep(T).
        bind([]).
        bind([a|T]) :- bind(T).
        points :- points.
        points.
        churn(0) :- !.
        churn(N) :- numlist(1, 100, L), length(L, 100), M is N - 1, churn(M).
        mix(0, L, L) :- !.
        mix(N, A, L) :- M is N - 1, mix(M, [N|A], L), d(_).
        pair(G, K, X) :- between(1, G, Y), between(1, K, Z), X = p(Y, Z).
        % Every level leaves the groups after its first one to be asked for.
        pend(N) :- bagof(Z, X^(pair(20, 100, X), X = p(Y, Z)), _), M is N + 1, pend(M), d(Y).
        first(L) :- setof(Z, X^(pair(50, 200, X), X = p(_, Z)), L), !.
        every(N) :- findall(Y, (setof(Z, X^(pair(50, 200, X), X = p(Y, Z)), L), length(L, 200)), Ys), length(Ys, N).
        broken :- setof(Z, X^(pair(50, 200, X), X = p(Y, Z)), _), Y > 3, throw(enough).
        fractions(L, D) :- E is D * 2^4000 + 1, R is 1 rdiv E, fractions([R|L], E).
        fraction_loop(0, _) :- !.
        fraction_loop(N, R) :- S is R + 1 rdiv 3^500 - 1 rdiv 3^500, M is N - 1, fraction_loop(M, S).
        :- dynamic(d/1).
        d(1).
    ";

    private static PrologEngine Engine(long limit, int ilThreshold = 0)
    {
        var e = new PrologEngine { Out = new StringWriter(), Warnings = new StringWriter() };
        e.IlPromotion.Threshold = ilThreshold;
        e.ConsultString(Program);
        e.QueryMemoryLimit = limit;
        return e;
    }

    [Theory]
    [InlineData("grow([])")]
    [InlineData("deep(0)")]
    [InlineData("points")]
    [InlineData("keep(_)")]
    [InlineData("findall(X, repeat, _)")]
    [InlineData("findall(f(X, g(Y)), repeat, _)")]
    [InlineData("bagof(X-Y, repeat, _)")]
    [InlineData("setof(X, Y^(repeat, X = Y), _)")]
    [InlineData("findall(X, (repeat, findall(Y, member(Y, [1,2,3]), X)), _)")]
    [InlineData("pend(0)")]
    [InlineData("findall(X, (repeat, X is 2^100000), _)")]
    [InlineData("findall(X, (repeat, X is 1 rdiv 3^50000), _)")]
    [InlineData("fractions([], 1)")]
    [InlineData("length(L, 100000000)")]
    [InlineData("numlist(1, 100000000, L), length(L, _)")]
    [InlineData("functor(_, f, 10000000)")]
    public void AQueryPastTheLimit_GetsTheError_AndTheEngineGoesOn(string goal)
    {
        const long limit = 4 * Mega;
        foreach (int threshold in new[] { 0, 20 })
        {
            var e = Engine(limit, threshold);
            long highest = 0;
            for (int i = 0; i < 2; i++)
            {
                var ex = Assert.Throws<ShumwayPrologException>(() => e.Query(goal + "."));
                Assert.Contains("resource_error(memory)", ex.Message);
                // Caught, the same query goes on and has room.
                Assert.True(e.Query($"catch(({goal}), error(resource_error(memory), _), true), "
                    + "down(1000), numlist(1, 5000, L), length(L, 5000), findall(X, member(X, L), M), M == L.").Success);
                foreach (var live in e.ChainPatcher.LiveActivations()) highest = Math.Max(highest, live.MemoryInUse);
                Assert.True(e.Query("d(X), X == 1.").Success);
            }
            Assert.True(highest <= limit, $"{highest} bytes in use");
        }
    }

    // What the query lets go of is not counted: the heap is collected before
    // it reaches the limit, also a limit below the first collection's usual
    // place, and with a stack that takes part of the room.
    [Theory]
    [InlineData("churn(8000)", 1)]
    [InlineData("churn(8000)", 4)]
    [InlineData("down(20000), churn(8000)", 8)]
    [InlineData("forall(between(1, 300, _), (numlist(1, 5000, L), findall(X, member(X, L), M), M == L))", 4)]
    [InlineData("mix(30000, [], L), churn(8000), length(L, 30000)", 8)]
    // The solutions of bagof/3 and setof/3 count while there are groups to give,
    // and no longer: after a cut, after the last group, after an error.
    [InlineData("forall(between(1, 60, _), first([1|_]))", 2)]
    [InlineData("forall(between(1, 60, _), every(50))", 2)]
    [InlineData("forall(between(1, 60, _), catch(broken, enough, true))", 2)]
    [InlineData("fraction_loop(20000, 1 rdiv 7)", 2)]
    public void AQueryWithinTheLimit_Answers(string goal, int megas)
    {
        foreach (int threshold in new[] { 0, 20 })
            Assert.True(Engine(megas * Mega, threshold).Query(goal + ".").Success);
    }

    // A buffer the last query left does not take the next one's room.
    [Fact]
    public void EachQueryHasTheWholeLimit()
    {
        var e = Engine(16 * Mega);
        for (int i = 0; i < 2; i++)
        {
            Assert.Throws<ShumwayPrologException>(() => e.Query("grow([])."));
            Assert.True(e.Query("down(100000).").Success);
            Assert.Throws<ShumwayPrologException>(() => e.Query("deep(0)."));
            Assert.True(e.Query("numlist(1, 500000, L), length(L, 500000).").Success);
        }
    }

    [Fact]
    public void WithNoLimit_AndWithOneTakenAway_TheSameQueryAnswers()
    {
        const string goal = "numlist(1, 1000000, L), length(L, 1000000).";
        var e = Engine(0);
        Assert.Equal(0, e.QueryMemoryLimit);
        Assert.True(e.Query(goal).Success);
        e.QueryMemoryLimit = 4 * Mega;
        Assert.Throws<ShumwayPrologException>(() => e.Query(goal));
        e.QueryMemoryLimit = 0;
        Assert.True(e.Query(goal).Success);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(PrologEngine.MinQueryMemoryLimit - 1)]
    public void ALimitAQueryCannotStartIn_IsRefused(long limit)
    {
        var e = Engine(0);
        Assert.Throws<ArgumentOutOfRangeException>(() => e.QueryMemoryLimit = limit);
        Assert.Equal(0, e.QueryMemoryLimit);
    }

    [Fact]
    public void AnEngineOfAPool_KeepsTheLimitItsFactorySet()
    {
        using var pool = new EnginePool(() => Engine(8 * Mega), maxSize: 1);
        for (int i = 0; i < 2; i++)
        {
            using var lease = pool.Rent();
            Assert.Throws<ShumwayPrologException>(() => lease.Activation.Query("grow([])."));
        }
    }
}
