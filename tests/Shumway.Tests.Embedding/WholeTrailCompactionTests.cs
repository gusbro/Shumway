using System.IO;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-016: a safe point drops the trail entries nothing execution can go
/// back to would miss, so deterministic code that writes over the same place keeps
/// one entry between two choice points and not one per write. What backtracking, a
/// catch and a cut restore is the same as without it.</summary>
public sealed class WholeTrailCompactionTests
{
    static WholeTrailCompactionTests()
    {
        // The entries of both trails.
        BuiltinsRegistry.Register("$trail_entries", 1, a =>
            a.UnifyRegisterWithCell(0, Cell.Int(a.BindingTrailTop + a.ExtraTrailTop)));
        BuiltinsRegistry.Register("$trail_compactions", 1, a =>
            a.UnifyRegisterWithCell(0, Cell.Int(a.TrailCompactions)));
    }

    private const string Program = """
        :- use_module(library(coroutining)).
        lp(0) :- !.
        lp(N) :- b_setval(wtc_k, N), M is N - 1, lp(M).
        % A structure each time: the value replaced has to be collected.
        ls(0) :- !.
        ls(N) :- b_setval(wtc_k, f(N, N, N, N)), M is N - 1, ls(M).
        la(0, _) :- !.
        la(N, V) :- put_attr(V, wtc, N), M is N - 1, la(M, V).
        lr(0, _) :- !.
        lr(N, R) :- S is R + 1 rdiv 3, b_setval(wtc_r, S), M is N - 1, lr(M, S).
        """;

    private static PrologEngine Engine(bool tier1 = true)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        if (!tier1) e.IlPromotion.Threshold = 0;
        e.ConsultString(Program);
        return e;
    }

    [Theory]
    [InlineData(@"lp(200000)", true)]
    [InlineData(@"lp(200000)", false)]
    [InlineData(@"ls(200000)", true)]
    [InlineData(@"ls(200000)", false)]
    [InlineData(@"put_attr(V, wtc, 0), (true ; fail), la(200000, V)", true)]
    [InlineData(@"put_attr(V, wtc, 0), (true ; fail), la(200000, V)", false)]
    public void ALoopThatWritesOverOnePlaceKeepsFewEntries(string goal, bool tier1)
    {
        var e = Engine(tier1);
        Assert.True(e.Query(goal + ", '$trail_entries'(N), N < 20000, "
            + "'$trail_compactions'(C), C > 0.").Success, goal);
    }

    [Fact]
    public void ALoopOfStructuresKeepsTheHeapFlat()
        => Assert.True(Engine().Query(
            "ls(300000), '$heap_live'(Live, _, _), Live < 5000.").Success);

    // Each place is written before the choice point, in the loop after it and
    // after a second one. Going back gives what each had.
    [Theory]
    [InlineData(@"b_setval(wtc_k, a), ( lp(50000), b_setval(wtc_k, b), ( lp(50000), fail ; b_getval(wtc_k, X), X == b, fail ) ; b_getval(wtc_k, Y), Y == a )")]
    [InlineData(@"put_attr(V, wtc, a), ( la(50000, V), put_attr(V, wtc, b), ( la(50000, V), fail ; get_attr(V, wtc, X), X == b, fail ) ; get_attr(V, wtc, Y), Y == a )")]
    [InlineData(@"W is 1 rdiv 7, b_setval(wtc_r, W), ( lr(20000, 0), fail ; b_getval(wtc_r, X), X =:= 1 rdiv 7 )")]
    [InlineData(@"b_setval(wtc_k, a), catch(( lp(50000), throw(x) ), x, true), b_getval(wtc_k, X), X == a")]
    [InlineData(@"b_setval(wtc_k, a), catch(( member(_, [1, 2]), lp(50000), throw(x) ), x, true), b_getval(wtc_k, X), X == a")]
    [InlineData(@"b_setval(wtc_k, a), ( catch(( lp(50000), b_setval(wtc_k, c) ), _, true), b_getval(wtc_k, X), X == c, fail ; b_getval(wtc_k, Y), Y == a )")]
    [InlineData(@"b_setval(wtc_k, a), ( once(( member(Z, [1, 2]), lp(50000), Z >= 1 )), lp(50000), fail ; b_getval(wtc_k, Y), Y == a )")]
    [InlineData(@"A = f(P, Q, _), ( P = 1, lp(50000), Q = 2, fail ; var(P), var(Q), A = f(3, 4, 5) )")]
    // A variable older than the choice point bound in the loop's middle.
    [InlineData(@"length(L, 9), ( lp(50000), L = [1|_], lp(50000), fail ; L = [H|_], var(H) )")]
    [InlineData(@"freeze(V, b_setval(wtc_k, woke)), b_setval(wtc_k, a), ( lp(50000), V = 1, b_getval(wtc_k, W), W == woke, fail ; frozen(V, G), G \== true, b_getval(wtc_k, X), X == a )")]
    public void GoingBackRestoresWhatWasThere(string goal)
    {
        foreach (bool tier1 in new[] { true, false })
            Assert.True(Engine(tier1).Query(goal + ", '$trail_compactions'(C), C > 0.").Success,
                $"tier1={tier1}: {goal}");
    }

    // A choice point under each write: every entry counts, and going back
    // through all of them gives each value in turn.
    [Fact]
    public void EveryChoicePointKeepsItsOwnEntry()
    {
        var e = Engine();
        e.ConsultString("""
            up(I, N) :- I < N, ( b_setval(wtc_k, I), J is I + 1, up(J, N) ; b_getval(wtc_k, V), V =:= I - 1, nb_getval(wtc_n, C), D is C + 1, nb_setval(wtc_n, D), fail ).
            """);
        Assert.True(e.Query("nb_setval(wtc_n, 0), b_setval(wtc_k, -1), \\+ up(0, 20000), "
            + "nb_getval(wtc_n, C), C =:= 20000, '$trail_compactions'(T), T > 0.").Success);
    }
}
