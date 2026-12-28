using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>What a clause's code does to registers and frames that are not
/// its own, on both tiers.</summary>
public sealed class ClauseRegistersTests
{
    private const string Program = @"
:- public pairs/1, same/1, foo/1, step/2, deep/3, late/3, warm/1.
q(1). q(2).
% A clause with no frame and a unification the compiler leaves to the builtin.
free :- _ = _, q(_).
bound :- f(_A) = f(_B), q(_).
pairs(R) :- q(A), q(B), free, R = A-B.
same(R) :- q(A), q(B), bound, R = A-B.

% X goes in the register that held s(N), which the head has twice.
foo(_).
step(s(N), wrap(X, s(N))) :- foo(X).
deep(s(N), k(1, m(X, s(N))), s(N)) :- foo(X).
late(g(a, N), wrap(X, g(a, N), g(a, N)), t(g(a, N))) :- foo(X).

warm(0) :- !.
warm(N) :-
    findall(R, pairs(R), _), findall(R, same(R), _),
    step(s(1), wrap(a, s(1))), deep(s(1), k(1, m(a, s(1))), s(1)),
    late(g(a, 1), wrap(b, g(a, 1), g(a, 1)), t(g(a, 1))),
    N1 is N - 1, warm(N1).
warm(_).
";

    private static PrologEngine Engine(bool compiled)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = compiled ? 1 : 0;
        e.ConsultString(Program);
        if (compiled) Assert.True(e.Query("warm(3000).").Success);
        return e;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClauseWithNoFrame_LeavesItsCallersVariables(bool compiled)
    {
        var e = Engine(compiled);
        foreach (string p in new[] { "pairs", "same" })
            Assert.True(e.Query($"findall(R, {p}(R), L), L == [1-1, 1-1, 1-2, 1-2, 2-1, 2-1, 2-2, 2-2].").Success, p);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedHeadTerm_IsMatchedAgainstTheFirst(bool compiled)
    {
        var e = Engine(compiled);
        Assert.True(e.Query("step(s(1), wrap(a, s(1))).").Success);
        Assert.False(e.Query("step(s(1), wrap(a, s(2))).").Success);
        Assert.True(e.Query("step(s(1), wrap(A, B)), var(A), B == s(1).").Success);
        Assert.True(e.Query("step(S, wrap(a, s(3))), S == s(3).").Success);
        Assert.True(e.Query("deep(s(1), k(1, m(a, s(1))), s(1)).").Success);
        Assert.True(e.Query("deep(s(1), k(1, m(A, B)), C), var(A), B == s(1), C == s(1).").Success);
        Assert.True(e.Query("late(g(a, 1), wrap(b, g(a, 1), g(a, 1)), t(g(a, 1))).").Success);
        Assert.True(e.Query("late(g(a, 1), W, T), W = wrap(X, G, H), var(X), G == g(a, 1), H == G, T == t(G).").Success);
        Assert.False(e.Query("late(g(a, 1), wrap(b, g(a, 1), g(a, 2)), _).").Success);
    }

    // The limit used to double at each crossing met by the woken goal, and
    // the loop never collected.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoopWhoseConditionWakesAGoal_IsCollected(bool compiled)
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = compiled ? 100 : 0;
        e.ConsultString(@"
:- use_module(library(coroutining)).
wake(I) :- freeze(X, true), X = I.
loop(0) :- !.
loop(N) :- ( wake(N) -> true ; true ), N1 is N - 1, loop(N1).
");
        long before = e.GcRunsTotal;
        Assert.True(e.Query("loop(300000).").Success);
        // Eleven, and two when the limit moved.
        Assert.True(e.GcRunsTotal - before >= 8);
    }
}
