using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-054, fact tables amendment: a module answers a call of a
/// dynamic predicate with no snapshot from the host's table of its facts,
/// when its rows are ground, of atoms, integers, floats and terms of them,
/// and goes on to the call's next rows from it. Every answer is checked
/// against Tier-0, and the calls and the rows the modules took are counted.</summary>
public sealed class FactTableModuleTests
{
    // t/3 holds a thousand facts, past what a snapshot takes, so a call of
    // it from a module finds no module to enter. Its rows are t(N, N mod 50,
    // v), the largest N first.
    private const string Corpus = """
        :- use_module(library(lists)).
        :- use_module(library(coroutining)).
        :- dynamic(t/3).
        fill(0) :- !.
        fill(N) :- K is N mod 50, assertz(t(N, K, v)), N1 is N - 1, fill(N1).
        look(0, S, S) :- !.
        look(N, S0, S) :- t(N, K, v), S1 is S0 + K, N1 is N - 1, look(N1, S1, S).
        in_last(N, K) :- t(N, K, _).
        mid(N, K, V) :- t(N, K, V0), V = V0.
        by_second(K, L) :- findall(N, t(N, K, _), L).
        first_of(K, N) :- t(N, K, _), !.
        twice(N, X) :- t(N, X, X).
        undone(N, K) :- ( t(N, K, _), K == none ; true ).
        frozen(N, K, W) :- freeze(K, W = woken), t(N, K, _).
        through(K) :- length(L, 1), L = [N], N = 57, t(N, K, _).
        added(N) :- assertz(t(N, 1, v)), t(N, K, _), K == 1.
        trailed(0, [], []) :- !.
        trailed(N, [K|Ks], [V|Vs]) :- t(N, K, V), N1 is N - 1, trailed(N1, Ks, Vs).
        all_bound([]).
        all_bound([X|T]) :- nonvar(X), all_bound(T).
        all_free([]).
        all_free([X|T]) :- var(X), all_free(T).
        fills_the_trail(N) :- length(Ks, N), length(Vs, N),
            ( \+ ( trailed(N, Ks, Vs), all_bound(Ks), all_bound(Vs) ) -> fail ; all_free(Ks), all_free(Vs) ).
        :- dynamic(u/2).
        fill_u(0) :- !.
        fill_u(N) :- assertz(u(N, f(N))), N1 is N - 1, fill_u(N1).
        look_u(0) :- !.
        look_u(N) :- u(N, f(M)), M == N, N1 is N - 1, look_u(N1).
        :- dynamic(m/2).
        :- mode m(+, -) is det.
        fill_m(0) :- !.
        fill_m(N) :- assertz(m(N, N)), N1 is N - 1, fill_m(N1).
        look_m(0) :- !.
        look_m(N) :- m(N, K), K == N, N1 is N - 1, look_m(N1).
        pick(K, N, Max) :- t(N, K, _), N < Max, !.
        none_of(K) :- \+ ( t(N, K, _), N < 0 ).
        none_in_last(K) :- \+ ( in_last(N, K), N < 0 ).
        scan(N, Max) :- t(N, _, _), N =< Max, !.
        pair(N, K, V) :- t(N, K, V), V == b.
        grow(K) :- t(N, K, _), N < 20000, M is N + 10000, assertz(t(M, K, w)), fail.
        grow(_).
        shrink(K, L) :- findall(N, ( t(N, K, _), retractall(t(_, K, _)) ), L).
        host_step(K, L) :- findall(N, ( t(N, K, _), number_codes(N, [_, _]), N > 0 ), L).
        :- dynamic(done/0).
        look_from(N, N) :- !.
        look_from(N, To) :- t(N, _, v), N1 is N - 1, look_from(N1, To).
        drop_from(0) :- !.
        drop_from(N) :- retract(t(N, _, _)), N1 is N - 1, drop_from(N1).
        add_from(N, N, _) :- !.
        add_from(N, To, K) :- assertz(t(N, K, w)), N1 is N + 1, add_from(N1, To, K).
        churn :- done, !.
        churn :- assertz(done), drop_from(519), add_from(7000, 7010, 7), look_from(1000, 520), first_of(8, _).
        replaced(L) :- findall(N, ( t(N, 7, _), churn ), L).
        widen :- done, !.
        widen :- assertz(done), add_from(10000, 11100, 9).
        rehashed(L) :- findall(N, ( t(N, 7, _), widen ), L).
        deep(0) :- !.
        deep(N) :- t(_, 7, _), N1 is N - 1, deep(N1).
        stacked(N) :- deep(N), !.
        k_and_one(k, 1).
        pend(A) :- put_attr(V, m, 1), Z = 0, ( t(_, 7, _), k_and_one(V, Z) ; get_attr(V, m, A) ).
        extra(X) :- b_setval(g, 0), ( t(N, 7, _), b_setval(g, N), N < 0 ; true ), b_getval(g, X).
        younger(L) :- findall(N, ( t(N, 7, _), W = N ), L0), W = none, L = L0.
        older(L) :- findall(N, ( N0 = N, member(K, [7, 8]), t(N, K, _), N < 10, N0 == N ), L).
        both(K, V, L) :- findall(N, t(N, K, V), L).
        same(L) :- findall(N, t(N, X, X), L).
        rebound(N) :- T = f(Y), t(N, 7, _), Y = N, N < 10, T == f(7).
        after_last(D) :- T = f(Y), t(N, 7, _), N < 10, statistics(trail_stack, [U0|_]), Y = a,
            statistics(trail_stack, [U1|_]), D is U1 - U0, T == f(a).
        nest(0) :- !.
        nest(I) :- t(N, 7, _), N < 10, I1 is I - 1, nest(I1), I1 >= 0.
        :- dynamic(s/3).
        fill_s(0) :- !.
        fill_s(N) :- K is N mod 50, W is N * 0.5, assertz(s(N, p(K, q(N)), W)), N1 is N - 1, fill_s(N1).
        look_s(0, S, S) :- !.
        look_s(N, S0, S) :- s(N, T, W), T = p(K, q(M)), M == N, S1 is S0 + K + W, N1 is N - 1, look_s(N1, S1, S).
        term_of(N, T, W) :- s(N, T, W).
        all_s(L) :- findall(T-W, s(_, T, W), L).
        with_term(N, T) :- s(N, T, _).
        with_float(N, W) :- s(N, _, W).
        same_s(N, X) :- s(N, X, X).
        by_term(T, N) :- s(N, T, _).
        two_terms(N, X) :- s(N, k(X), k(X)).
        frozen_in(N, K, W) :- freeze(K, W = woken), s(N, p(K, _), _).
        nested(0, p) :- !.
        nested(D, p(T)) :- D1 is D - 1, nested(D1, T).
        by_nested(D, N) :- nested(D, T), s(N, T, _).
        last_of_p(0) :- !.
        last_of_p(I) :- s(N, p(7, q(X)), _), X =< 7, N == 7, I1 is I - 1, last_of_p(I1).
        nested_list(0, []) :- !.
        nested_list(D, [T]) :- D1 is D - 1, nested_list(D1, T).
        by_nested_list(D, N) :- nested_list(D, T), s(N, T, _).
        ground_loop(0) :- !.
        ground_loop(I) :- K is I mod 50, s(I, p(K, q(I)), _), I1 is I - 1, ground_loop(I1).
        heap_kept(D) :- statistics(global_stack, [A|_]), ground_loop(200), statistics(global_stack, [B|_]), D is B - A.
        heap_whole(D) :- statistics(global_stack, [A|_]), term_of(400, _, _), statistics(global_stack, [B|_]), D is B - A.
        terms_of(T, L) :- findall(N, s(N, T, _), L).
        by_float(W, L) :- findall(N, s(N, _, W), L).
        pairs_of(K, L) :- findall(N-X, s(N, p(K, q(X)), _), L).
        :- dynamic(wide/2).
        fill_wide :- ints(1500, L), assertz(wide(1, L)), assertz(wide(2, [a])).
        open_wide(K, L) :- length(L, 1500), wide(K, L).
        open_old(K, L) :- length(L, 1500), ( wide(K, L) ; true ).
        trail_kept(D) :- statistics(trail_stack, [A|_]), look_u(1000), statistics(trail_stack, [B|_]), D is B - A.
        :- dynamic(s2/3).
        fill_s2(0) :- !.
        fill_s2(N) :- K is N mod 50, assertz(s2(N, K, k(N))), N1 is N - 1, fill_s2(N1).
        two_keys(N, K, T) :- s2(N, K, T).
        by_k(K, L) :- findall(N-T, s2(N, K, T), L).
        fill_from(N, N) :- !.
        fill_from(I, N) :- I1 is I + 1, K is I1 mod 50, W is I1 * 0.5, assertz(s(I1, p(K, q(I1)), W)), fill_from(I1, N).
        look_s2(0) :- !.
        look_s2(N) :- K is N mod 50, two_keys(N, K, T), T == k(N), N1 is N - 1, look_s2(N1).
        ints(0, []) :- !.
        ints(K, [K|T]) :- K1 is K - 1, ints(K1, T).
        sums([], S, S).
        sums([L|Ls], S0, S) :- sum_list(L, X), S1 is S0 + X, sums(Ls, S1, S).
        :- dynamic(big/2).
        fill_big(0) :- !.
        fill_big(N) :- ints(30, L), assertz(big(N, [N|L])), N1 is N - 1, fill_big(N1).
        hog(0, []) :- !.
        hog(N, [L|Acc]) :- K is N mod 20 + 1, big(K, L), N1 is N - 1, hog(N1, Acc).
        :- dynamic(zr/2).
        fill_zr(N, N) :- !.
        fill_zr(I, N) :- I1 is I + 1, K is 4 * I1, ints(K, L), assertz(zr(I1, L)), fill_zr(I1, N).
        scan_zr(0, []) :- !.
        scan_zr(N, [L|Acc]) :- zr(I, L), I >= 40, !, N1 is N - 1, scan_zr(N1, Acc).
        terms_in :- done, !.
        terms_in :- assertz(done), assertz(t(9001, k(1), k(1))).
        same_then(L) :- findall(N, ( t(N, X, X), terms_in ), L).
        :- dynamic(q/2).
        fill_q(0) :- !.
        fill_q(N) :- J is N mod 3, assertz(q(N, J)), N1 is N - 1, fill_q(N1).
        touch_q :- assertz(q(0, 0)), retract(q(0, 0)).
        get_q(N, J) :- q(N, J).
        look_q(0) :- !.
        look_q(N) :- q(N, _), N1 is N - 1, look_q(N1).
        rule_in :- done, !.
        rule_in :- assertz(done), assertz((q(N, late) :- N < 100)).
        every_then(L) :- findall(N-J, ( q(N, J), rule_in ), L).
        same_q(L) :- findall(A, q(A, A), L).
        pairs_q(L) :- findall(A-B, q(A, B), L).
        by_j(J, L) :- findall(N, q(N, J), L).
        tie(X, X).
        tied_q(L) :- findall(A, ( tie(A, B), q(A, B) ), L).
        all_q(N, L) :- findall(J, q(N, J), L).
        """;

    private static (PrologEngine Plain, PrologEngine Tiered) Both()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        // The host answers until it has built the table: look/3 calls past that.
        const string fill = "fill(1000), look(1000, 0, S), S =:= 24500.";
        Assert.True(plain.Query(fill).Success, "Tier-0");
        Assert.True(tiered.Query(fill).Success, "the tier");
        return (plain, tiered);
    }

    // Twice: the host builds the hash a call keys by at the first, and the
    // modules take the calls of the second, and `rows` solutions past the
    // first of a call.
    private static void TakenInModule(PrologEngine plain, PrologEngine tiered, string goal, int calls, int rows = 0)
    {
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        TakenOnce(tiered, goal, calls, rows);
    }

    // For a goal that changes the table: once on the tier, the hashes it
    // keys by built before.
    private static void TakenOnce(PrologEngine tiered, string goal, int calls, int rows)
    {
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal((calls, rows), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("t", 3)), "t/3 ran as a snapshot: the table was not asked");
    }

    // Both engines with the hash of the second argument built: a call keyed
    // by it alone has twenty rows.
    private static (PrologEngine Plain, PrologEngine Tiered) BothKeyedBySecond()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("first_of(7, _), first_of(8, _).").Success);
        return (plain, tiered);
    }

    [Fact]
    public void ACallOfATableFilledInItsQuery_IsAnsweredInsideTheModule()
    {
        var (_, tiered) = Both();
        // Of the thousand calls of look/3, the ones after the host built the table and its hash.
        Assert.True(tiered.FactCallsInModule >= 400,
            $"{tiered.FactCallsInModule} calls answered inside the modules, {tiered.FactCallsAnswered} in all, of 1000");
    }

    [Theory]
    // A call in the last place of its clause, and one with a goal after it.
    [InlineData("in_last(57, K), K == 7.", 1)]
    [InlineData("mid(57, K, V), K == 7, V == v.", 1)]
    [InlineData(@"\+ in_last(57, 8), \+ in_last(4000, _), \+ mid(57, _, w).", 3)]
    // A binding the call made is undone with it.
    [InlineData("undone(57, K), var(K).", 1)]
    // An argument bound through a variable is the term it is bound to.
    [InlineData("through(K), K == 7.", 1)]
    // What is no atom and no integer matches no row.
    [InlineData(@"\+ in_last(1.5, _), \+ in_last(f(x), _), \+ in_last(57, ""7""), \+ in_last(100000000000000000000000, _).", 4)]
    public void TheModulesAnswers_AreTierZeros(string goal, int inModule)
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, goal, inModule);
    }

    // One variable in two arguments: the second is bound by the first.
    [Fact]
    public void AVariableInTwoArguments_IsOneTerm()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(3000, same, same)), assertz(t(3001, same, other)).").Success);
        TakenInModule(plain, tiered, @"twice(3000, X), X == same, \+ twice(3001, _), \+ twice(57, _).", 3);
    }

    // A call with several rows: the first from the helper, the ones a
    // failure comes back for from the resolver, each counted.
    [Theory]
    // Down the rows of a key to the one that passes; to none; over every row.
    [InlineData("pick(7, N, 100), N == 57.", 1, 18)]
    [InlineData("none_of(7).", 1, 19)]
    [InlineData("scan(N, 3), N == 3.", 1, 997)]
    [InlineData("by_second(7, L), length(L, 20), sum_list(L, 9640), L = [957, 907|_].", 1, 19)]
    // From a call in the last place of its clause.
    [InlineData("none_in_last(7).", 1, 19)]
    // The choice point cut, and left behind by a query that takes one solution.
    [InlineData("first_of(7, N), N == 957.", 1, 0)]
    [InlineData("in_last(N, K), N == 1000, K == 0.", 1, 0)]
    // A variable bound after the call, older than its choice point and
    // younger than the one before, is unbound again for the next row.
    [InlineData("younger(L), length(L, 20).", 1, 19)]
    // And one older than both, bound by the last row, for the choice point before.
    [InlineData("older(L), L == [7, 8].", 2, 38)]
    // One older than the call's choice point, bound after the first row.
    [InlineData("rebound(N), N == 7.", 1, 19)]
    // After the last row the choice point before is the newest again: a
    // variable younger than it is bound with no trail entry.
    [InlineData("after_last(D), D =:= 0.", 1, 19)]
    public void TheRowsAfterTheFirst_AreTakenInsideTheModule(string goal, int calls, int rows)
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, goal, calls, rows);
    }

    // Three rows under two keys, and one variable in two arguments whose
    // first row binds it to what its second cell is not.
    [Fact]
    public void RowsUnderTwoKeys_AreFollowedByTheKeyWithFewer()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(57, 7, a)), assertz(t(57, 7, b)), assertz(t(3000, same, other)), assertz(t(3000, same, same)).").Success);
        TakenInModule(plain, tiered, "pair(57, 7, V), V == b.", 1, 2);
        TakenInModule(plain, tiered, "twice(3000, X), X == same.", 1, 1);
    }

    // Rows under the key followed that are not under the call's other key
    // are none of its rows: the last that is one drops the choice point.
    [Fact]
    public void ARowUnderOneKeyOfTwo_IsNoRowOfTheCall()
    {
        var (plain, tiered) = BothKeyedBySecond();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(3001, 7, w)), assertz(t(3002, 7, w)).").Success);
        TakenInModule(plain, tiered, "both(7, v, L), length(L, 20), sum_list(L, 9640).", 1, 19);
    }

    // One variable in two arguments, over every row: a row whose cells
    // differ is no solution, at the first or after.
    [Fact]
    public void ARowAVariableInTwoArgumentsDoesNotFit_IsPassedOver()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(2001, e, e)), assertz(t(2002, e, f)), assertz(t(2003, g, g)).").Success);
        TakenInModule(plain, tiered, "same(L), L == [2001, 2003].", 1, 1002);
    }

    // A choice point dropped at the last row gives its cells back: calls
    // nested this deep stay inside the modules, where a stack that filled
    // would send them to the host.
    [Fact]
    public void TheLastRow_GivesTheChoicePointsCellsBack()
    {
        var (plain, tiered) = BothKeyedBySecond();
        TakenInModule(plain, tiered, "nest(60000).", 60000, 60000 * 19);
    }

    // A row retracted before a call is no row of it, at its first or after.
    [Fact]
    public void ARowRetractedBeforeTheCall_IsNoneOfItsRows()
    {
        var (plain, tiered) = BothKeyedBySecond();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("retract(t(907, 7, v)), retract(t(7, 7, v)).").Success);
        TakenInModule(plain, tiered, "by_second(7, L), length(L, 18), sum_list(L, 8726).", 1, 17);
    }

    // The logical update view: a call goes on over the rows it began with.
    [Fact]
    public void ACallGoesOnOverTheRowsItBeganWith()
    {
        var (plain, tiered) = BothKeyedBySecond();
        // A row each solution, under the key the call follows.
        Assert.True(plain.Query("grow(7).").Success, "Tier-0");
        TakenOnce(tiered, "grow(7).", 1, 19);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("findall(N, t(N, 7, w), L), length(L, 20), sum_list(L, 209640).").Success, "one row a solution");
        // Every row of the key retracted at the first solution.
        Assert.True(plain.Query("shrink(8, L), length(L, 20), sum_list(L, 9660).").Success, "Tier-0");
        TakenOnce(tiered, "shrink(8, L), length(L, 20), sum_list(L, 9660).", 1, 19);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query(@"\+ t(_, 8, _).").Success, "retracted");
    }

    // A solution the host fails, in a builtin: the host goes on along the
    // chain and moves the choice point on, which is then no row's the
    // cursor knows. The rest of the call is the host's.
    [Fact]
    public void ACallTheHostWentOnWith_StaysTheHosts()
    {
        var (plain, tiered) = BothKeyedBySecond();
        TakenInModule(plain, tiered, "host_step(7, L), L == [57].", 1, 0);
        // Along the chain to a row added after the table was first read.
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(60001, 61, v)), assertz(t(62, 61, v)).").Success);
        TakenInModule(plain, tiered, "host_step(61, L), L == [62].", 1, 0);
    }

    // The table dropped and built again with the call open, the row the call
    // is at in the same place of the new one and its key hashed again: its
    // rows are no longer the call's, which goes on along the chain. The calls
    // after it are answered from the new table.
    [Fact]
    public void ATableBuiltAgainWithTheCallOpen_IsNotTheCalls()
    {
        var (plain, tiered) = BothKeyedBySecond();
        const string goal = "replaced(L), length(L, 20), sum_list(L, 9640).";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        long calls = tiered.FactCallsInModule, rows = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, "the tier");
        Assert.True(tiered.FactCallsInModule - calls >= 100, "the new table took no call inside the modules");
        Assert.Equal(rows, tiered.FactRowsResumedInModule);
        TakenInModule(plain, tiered, "by_second(7, M), length(M, 19).", 1, 18);
    }

    // The hash the call follows its rows by dropped with the call open: the
    // table grew past what the hash was built for.
    [Fact]
    public void AHashDroppedWithTheCallOpen_SendsTheCallToTheHost()
    {
        var (plain, tiered) = BothKeyedBySecond();
        const string goal = "rehashed(L), length(L, 20), sum_list(L, 9640).";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        TakenOnce(tiered, goal, 1, 0);
    }

    // What a restore steps aside for: a goal woken by a binding the failure
    // undoes, and an entry of the other trail that is no cell put back.
    [Theory]
    [InlineData("pend(A), A == 1.")]
    [InlineData("extra(X), X == 0.")]
    public void ARestoreTheModuleDoesNotMake_IsTheHosts(string goal)
    {
        var (plain, tiered) = BothKeyedBySecond();
        TakenInModule(plain, tiered, goal, 1, 0);
    }

    // A choice point a call, none dropped: the stack fills, and the module
    // leaves for the host to grow it. Its own engines: a stack once grown
    // stays grown.
    [Fact]
    public void CallsThatFillTheStack_LeaveForTheHost()
    {
        var (plain, tiered) = BothKeyedBySecond();
        const string goal = "( stacked(30000), fail ; true ), look(1000, 0, S), S =:= 24500.";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(goal).Success, "the tier");
        long inModule = tiered.FactCallsInModule - before;
        Assert.True(inModule is >= 30000 and < 31000, $"{inModule} calls answered inside the modules, of 31000");
    }

    // An attributed variable among the arguments: its binding wakes a goal, which is the host's.
    [Fact]
    public void ACallWithAnAttributedVariable_IsTheHosts()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "frozen(57, K, W), K == 7, W == woken.", 0);
    }

    // A row retracted is no row of the calls after it: the one row left
    // under its key is the call's, where there were two.
    [Fact]
    public void ARetractedRow_IsNotAnsweredInsideTheModule()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("retract(t(57, 7, v)).").Success);
        TakenInModule(plain, tiered, @"\+ in_last(57, _).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(2000, 7, w)), retract(t(2000, 7, w)), assertz(t(2000, 8, x)).").Success);
        TakenInModule(plain, tiered, @"\+ in_last(2000, 7), in_last(2000, K), K == 8.", 2);
    }

    // A row added is a row of the calls after it, in a table that grows too.
    [Fact]
    public void ARowAdded_IsAnsweredInsideTheModule()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        Assert.True(plain.Query("added(5001), added(5002).").Success);
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("added(5001), added(5002).").Success, "a row added was not found");
        // Each counted once, with the module left and entered again between them.
        Assert.Equal(2, tiered.FactCallsInModule - before);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill(400), look(1000, 0, S), S =:= 24500, in_last(5002, 1).").Success);
    }

    // A fact with a structure waits for a heap to be laid on: the table is
    // not the module's until it has its place.
    [Fact]
    public void ARowWaitingForItsPlace_IsTheHosts()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
        {
            engine.ConsultString("t(6001, g(y), v).");
            Assert.True(engine.Query("in_last(6001, K), K == g(y), in_last(57, 7).").Success, "a fact read after the table was built");
            Assert.True(engine.Query("assertz(t(6000, f(x), v)), in_last(6000, K), K == f(x), in_last(57, 7).").Success);
        }
    }

    // A call bound to a structure with a variable in it, a thousand times
    // in a loop that leaves no choice point: the variable is bound by the
    // module's unifier, and no entry of the trail is left for it.
    [Fact]
    public void ATermWithAVariable_IsUnifiedInsideTheModule()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_u(1000), look_u(1000), look_u(1000).").Success);
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("look_u(1000).").Success);
        long first = tiered.FactCallsInModule - before;
        Assert.True(tiered.Query("look_u(1000).").Success);
        // The host lays a chain that grew this much out again, and its table
        // with it, at the calls of the query after: the one after that has it.
        Assert.True(first >= 400, $"{first} calls answered inside the modules, of 1000");
        Assert.Equal(1000L, tiered.FactCallsInModule - before - first);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("trail_kept(D), D =:= 0.").Success, "the trail grew");
    }

    // s/3 holds structures and floats: s(N, p(N mod 50, q(N)), N / 2).
    private static (PrologEngine Plain, PrologEngine Tiered) BothWithTerms()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        const string fill = "fill_s(200), look_s(200, 0, S), S =:= 14950.0.";
        Assert.True(plain.Query(fill).Success, "Tier-0");
        Assert.True(tiered.Query(fill).Success, "the tier");
        return (plain, tiered);
    }

    private static void TermsTakenInModule(PrologEngine plain, PrologEngine tiered, string goal, int calls, int rows = 0)
    {
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal((calls, rows), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("s", 3)), "s/3 ran as a snapshot: the table was not asked");
    }

    // A call the modules leave to the host, at its first: the host counts
    // it toward a snapshot, which would answer the ones after it.
    private static void TermsLeftToTheHost(PrologEngine plain, PrologEngine tiered, string goal)
    {
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("s", 3)), "s/3 runs as a snapshot: the table is not asked");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal(before, tiered.FactCallsInModule);
    }

    // A variable of the call takes a copy of the row's term: a structure, a
    // float, a list, a float inside a structure, and a copy a call.
    [Theory]
    [InlineData("look_s(200, 0, S), S =:= 14950.0.", 200, 0)]
    [InlineData("term_of(57, T, W), T == p(7, q(57)), W =:= 28.5, float(W).", 1, 0)]
    [InlineData("term_of(57, T1, _), term_of(57, T2, _), T1 == T2, T1 = p(_, q(X)), X == 57.", 2, 0)]
    [InlineData("term_of(301, T, W), T == w(1.5, [a, 2.5], []), W =:= 3.25.", 1, 0)]
    [InlineData("term_of(302, T, W), T == [a, [b, c], 7], W == done.", 1, 0)]
    // Over every row, each solution with its terms.
    [InlineData("all_s(L), length(L, 202), L = [p(0, q(200))-100.0, p(49, q(199))-99.5|_], last(L, [a, [b, c], 7]-done).", 1, 201)]
    public void ARowsTerms_AreCopiedForTheCallsVariables(string goal, int calls, int rows)
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(301, w(1.5, [a, 2.5], []), 3.25)), assertz(s(302, [a, [b, c], 7], done)).").Success);
        TermsTakenInModule(plain, tiered, goal, calls, rows);
    }

    // A table with terms is asked for the hashes the host builds: none of
    // an argument after a key that has one row.
    [Fact]
    public void ASecondKeyAfterOneWithARow_NeedsNoHash()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_s2(200), look_s2(200).").Success);
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(@"two_keys(57, 7, T), T == k(57), \+ two_keys(57, 8, _).").Success);
        Assert.Equal(2, tiered.FactCallsInModule - before);
        // A variable, a key, a variable: the rows of the key, each with its
        // term. The host builds the key's hash in a goal that changes the
        // table, whose calls are not counted toward a snapshot.
        const string rows = "by_k(7, L), L == [157-k(157), 107-k(107), 57-k(57), 7-k(7)].";
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s2(0, 0, k(0))), retract(s2(0, 0, k(0))), " + rows).Success);
        before = tiered.FactCallsInModule;
        long resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(rows).Success);
        Assert.Equal((1L, 3L), (tiered.FactCallsInModule - before, tiered.FactRowsResumedInModule - resumed));
    }

    // The terms of a row need room on the heap: a call with none is the
    // host's, which grows it, and so is a row after the first with none.
    // Each goal changes its table first: a call the host takes of a table
    // the query did not change would be counted toward a snapshot.
    [Fact]
    public void ARowWithNoRoomForItsTerms_IsTheHosts()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_big(20), hog(100, _), fill_zr(0, 40), scan_zr(100, _).").Success);
        const string calls = "assertz(big(0, [])), retract(big(0, [])), hog(20000, Ls), sums(Ls, 0, S), S =:= 9510000.";
        Assert.True(plain.Query(calls).Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(calls).Success, "the tier");
        long inModule = tiered.FactCallsInModule - before;
        Assert.True(inModule is > 10000 and < 20000, $"{inModule} calls answered inside the modules, of 20000");

        const string rows = "assertz(zr(0, [])), retract(zr(0, [])), scan_zr(4000, Ls), sums(Ls, 0, S), S =:= 51520000.";
        Assert.True(plain.Query(rows).Success, "Tier-0");
        long resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(rows).Success, "the tier");
        long taken = tiered.FactRowsResumedInModule - resumed;
        Assert.True(taken is > 78000 and < 156000, $"{taken} rows taken inside the modules, of 156000");
    }

    // A call that began in a table of atoms and integers goes on after a
    // row with a term came into it: its rows are cells, and one variable
    // in two arguments still meets the cell it took.
    [Fact]
    public void ACallOpenWhenTheTableTookATerm_GoesOnOverItsCells()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(2001, e, e)), assertz(t(2002, e, f)), assertz(t(2003, g, g)).").Success);
        const string goal = "same_then(L), L == [2001, 2003].";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        TakenOnce(tiered, goal, 1, 1002);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("t(9001, T, _), T == k(1).").Success);
    }

    // A table that grew past the rows it had when a module first read it.
    [Fact]
    public void ATableWithTermsThatGrew_IsReadWhereItIs()
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_from(200, 500), term_of(450, T, W), T == p(0, q(450)), W =:= 225.0.").Success);
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("s", 3)), "s/3 runs as a snapshot: the table is not asked");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("term_of(450, T, W), T == p(0, q(450)), W =:= 225.0, term_of(57, U, _), U == p(7, q(57)).").Success);
        Assert.Equal(2, tiered.FactCallsInModule - before);
    }

    // Arguments bound to terms, after a key that has one row: a structure
    // with variables, a ground one, ones that differ in a functor, an
    // argument or a kind; a float, one that differs, an integer; a list
    // with a variable; a float inside a term; one variable in two
    // arguments.
    [Theory]
    [InlineData("with_term(57, p(K, _)), K == 7.", 1)]
    [InlineData("with_term(57, p(7, q(57))).", 1)]
    [InlineData(@"\+ with_term(57, p(8, _)), \+ with_term(57, q(_)), \+ with_term(57, [a]), \+ with_term(57, p(7, q(57), _)).", 4)]
    [InlineData(@"with_float(57, 28.5), \+ with_float(57, 28.25), \+ with_float(57, 28), \+ with_float(57, p(_, _)).", 4)]
    [InlineData("with_term(302, [a, [B|_], 7]), B == b.", 1)]
    [InlineData(@"with_term(301, w(1.5, [a, 2.5], [])), \+ with_term(301, w(1.5, [a, 2.25], [])), with_term(301, w(X, [_, Y], _)), X + Y =:= 4.0.", 3)]
    [InlineData(@"\+ same_s(57, _), same_s(303, X), X == k(1), \+ same_s(304, _).", 3)]
    // One variable in two terms of the call, and a float that differs in its sign.
    [InlineData(@"two_terms(303, X), X == 1, \+ two_terms(304, _).", 2)]
    [InlineData(@"with_float(308, -28.5), \+ with_float(57, -28.5), \+ with_float(308, 28.5).", 3)]
    // A float against a list, and a list against a structure.
    [InlineData(@"with_float(309, 0.0), \+ with_float(309, [0|_]), \+ with_term(302, p(_)).", 3)]
    public void ACallBoundToATerm_IsAnsweredInsideTheModule(string goal, int calls)
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(301, w(1.5, [a, 2.5], []), 3.25)), assertz(s(302, [a, [b, c], 7], done)), "
                + "assertz(s(303, k(1), k(1))), assertz(s(304, k(1), k(2))), assertz(s(308, neg, -28.5)), assertz(s(309, zero, 0.0)).").Success);
        TermsTakenInModule(plain, tiered, goal, calls);
    }

    // A term is the call's only key: a ground one is looked up by its
    // hash, one with a variable by its functor and its first argument when
    // that is an atom or an integer (bound when the term was built or
    // after) and by its functor alone when it is not, and a float keys
    // nothing, so every row is compared. The host builds each hash in a
    // goal that changes the table, whose calls are not counted toward a
    // snapshot.
    [Theory]
    [InlineData("by_term(p(7, q(57)), N), N == 57.", 1, 0)]
    [InlineData(@"\+ by_term(p(7, q(58)), _), \+ by_term(p(7), _).", 2, 0)]
    [InlineData("terms_of(p(7, _), L), L == [157, 107, 57, 7].", 1, 3)]
    [InlineData("pairs_of(7, L), L == [157-157, 107-107, 57-57, 7-7].", 1, 3)]
    [InlineData("terms_of([a|_], L), L == [302].", 1, 0)]
    [InlineData("T = p(X, _), X = 7, terms_of(T, L), L == [157, 107, 57, 7].", 1, 3)]
    [InlineData("terms_of(p(_, q(57)), L), L == [57].", 1, 0)]
    [InlineData(@"\+ terms_of(p(77, _), [_|_]).", 1, 0)]
    [InlineData("by_term([a, [b, c], 7], N), N == 302.", 1, 0)]
    // A term deeper than the host hashes keys by its functor.
    [InlineData(@"\+ by_nested(70, _).", 1, 0)]
    [InlineData(@"\+ by_nested_list(70, _).", 1, 0)]
    [InlineData("by_float(28.5, L), L == [57].", 1, 0)]
    public void ATermAsTheOnlyKey_IsLookedUpInsideTheModule(string goal, int calls, int rows)
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(302, [a, [b, c], 7], done)), " + goal).Success, goal);
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("s", 3)), "s/3 runs as a snapshot: the table is not asked");
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal((calls, rows), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
    }

    // A row whose own first argument is a variable is a candidate of every
    // call keyed by the functor and the first argument, in its place in
    // clause order.
    [Fact]
    public void ARowWithAVariableForAFirstArgument_IsACandidateOfTheKey()
    {
        var (plain, tiered) = BothWithTerms();
        const string goal = "terms_of(p(7, _), L), L == [157, 107, 57, 7, 900].";
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(900, p(_, q(900)), 1.0)), " + goal).Success, goal);
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal((1, 4), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
    }

    // The image over the tables' own arrays, as the page reads it, has a
    // place for every hash of an argument: by the whole term, by the
    // functor, and by the functor and the first argument.
    [Fact]
    public void ThePinnedImage_HoldsEveryHashOfAnArgument()
    {
        var (_, tiered) = BothWithTerms();
        Assert.True(tiered.Query("assertz(s(900, p(_, q(900)), 1.0)).").Success);
        foreach (string goal in new[]
                 {
                     "by_term(p(7, q(57)), N), N == 57.",
                     "terms_of(p(_, q(57)), L), L == [57].",
                     "terms_of(p(7, _), L), L == [157, 107, 57, 7, 900].",
                 })
            for (int i = 0; i < 2; i++) Assert.True(tiered.Query(goal).Success, goal);
        Assert.True(Pinned(tiered, "s", 3), "s/3 has no table in the image");

        // And a copy of the image, for a world with a memory of its own,
        // takes the bytes the image says and none past them.
        var image = tiered.DynChains.FactImage;
        int bytes = image.ImageBytes;
        const int guard = 4096;
        System.IntPtr area = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes + guard);
        try
        {
            for (int i = 0; i < guard; i++) System.Runtime.InteropServices.Marshal.WriteByte(area, bytes + i, 0xAB);
            image.CopyImage(area, 0x10000, out _, out _);
            for (int i = 0; i < guard; i++)
                Assert.True(System.Runtime.InteropServices.Marshal.ReadByte(area, bytes + i) == 0xAB,
                    $"the copy wrote {i} bytes past the {bytes} the image says");
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(area); }
    }

    // A ground term of the call that a row's term is: nothing is copied,
    // and the heap grows by what the caller builds, as in Tier-0.
    [Fact]
    public void AGroundTermOfTheCall_CopiesNothing()
    {
        var (plain, tiered) = BothWithTerms();
        const string goal = "assertz(s(0, x, y)), retract(s(0, x, y)), heap_kept(D).";
        Assert.True(tiered.Query(goal).Success, "the tier");
        long before = tiered.FactCallsInModule;
        var grown = tiered.Query(goal);
        Assert.Equal(200, tiered.FactCallsInModule - before);
        Assert.Equal(plain.Query(goal).Bindings["D"].ToString(), grown.Bindings["D"].ToString());
    }

    // An attributed variable inside a term of the call: its binding wakes
    // a goal, which is the host's.
    [Fact]
    public void ATermWithAnAttributedVariable_IsTheHosts()
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        const string goal = "assertz(s(0, x, y)), retract(s(0, x, y)), frozen_in(57, K, W), K == 7, W == woken.";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(goal).Success, "the tier");
        Assert.Equal(before, tiered.FactCallsInModule);
    }

    // The last row of a call bound to a term with a variable, in a loop
    // that leaves no choice point: the variable is bound under the mark
    // the choice point saved, and no entry of the trail is left for it.
    // Three thousand of them would fill the trail, and a row with no room
    // there is the host's.
    [Fact]
    public void AVariableBoundAtTheLastRow_LeavesNoTrailEntry()
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(0, x, y)), retract(s(0, x, y)), last_of_p(3).").Success);
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(0, x, y)), retract(s(0, x, y)), last_of_p(3000).").Success);
        Assert.Equal((3000L, 9000L), (tiered.FactCallsInModule - before, tiered.FactRowsResumedInModule - resumed));
    }

    // A term of the call with fifteen hundred variables, more than the
    // trail has room for. Younger than every choice point, none is
    // trailed and the module binds them. Older than one, each is: with no
    // room the call is the host's, nothing bound, which grows the trail,
    // and the same call after it in the query has the room. Each goal
    // changes the table first, so the call the host takes is not counted
    // toward a snapshot.
    [Fact]
    public void VariablesWithNoRoomOnTheTrail_AreTheHosts()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_wide, wide(2, [a]).").Success);
        const string young = "assertz(wide(0, [])), retract(wide(0, [])), open_wide(1, L), sum_list(L, S), S =:= 1125750.";
        Assert.True(plain.Query(young).Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(young).Success, "the tier");
        Assert.Equal(before + 1, tiered.FactCallsInModule);

        const string once = @"\+ \+ ( open_old(1, L), sum_list(L, S), S =:= 1125750 )";
        const string old = "assertz(wide(0, [])), retract(wide(0, [])), " + once + ", " + once + ".";
        Assert.True(plain.Query(old).Success, "Tier-0");
        before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(old).Success, "the tier");
        Assert.Equal(before + 1, tiered.FactCallsInModule);
    }

    // A row no module reads is the host's, and the table's other rows stay
    // the modules': a rule, a term with a variable that two arguments
    // share. A call that comes to that row first is the host's; one that
    // comes to it after others goes on in the host from there, in clause
    // order.
    [Theory]
    [InlineData("X = f(a, _), assertz(s(400, X, k(X))).", "all_s(L), length(L, 201), last(L, f(a, V)-k(f(a, W))), V == W.")]
    [InlineData("assertz((s(400, x, y) :- fail)).", "all_s(L), length(L, 200).")]
    public void ARowNoModuleReads_IsTheHostsAlone(string add, string every)
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query(add).Success, add);

        void Once(string goal, int calls, int rows)
        {
            Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
            long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
            Assert.True(tiered.Query(goal).Success, goal + " on the tier");
            Assert.Equal((calls, rows), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        }
        Once("term_of(57, T, _), T == p(7, q(57)).", 1, 0);
        // The 200 rows before it inside the modules, then the host.
        Once(every, 1, 199);
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("s", 3)), "s/3 ran as a snapshot: the table was not asked");
        Once(@"\+ \+ term_of(400, _, _) ; \+ term_of(400, _, _).", 0, 0);
    }

    // A row with a variable in a term, among rows with terms: read with them.
    [Fact]
    public void ARowWithAVariableAmongRowsWithTerms_IsReadToo()
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(400, v(_), 1.0)).").Success);
        TermsTakenInModule(plain, tiered, "all_s(L), length(L, 201), last(L, v(V)-1.0), var(V).", 1, 200);
        TermsTakenInModule(plain, tiered, "term_of(400, T, W), T = v(V), var(V), W =:= 1.0.", 1);
    }

    // A row with a string beside a float, among rows with terms: read with them.
    [Fact]
    public void ARowWithAStringAmongRowsWithTerms_IsReadToo()
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query(@"assertz(s(400, ""text"", 1.0)).").Success);
        TermsTakenInModule(plain, tiered, @"all_s(L), length(L, 201), last(L, ""text""-1.0).", 1, 200);
        TermsTakenInModule(plain, tiered, @"term_of(400, T, W), T == ""text"", W =:= 1.0.", 1);
    }

    // A term two arguments of the row share: the row is copied whole, once,
    // and each argument is its part of the copy, whatever the call binds.
    [Fact]
    public void ARowWhoseArgumentsShareATerm_IsCopiedWhole()
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("X = f(a, [b, 1.5]), assertz(s(400, X, k(X, X))).").Success);
        TermsTakenInModule(plain, tiered, "term_of(400, T, W), T == f(a, [b, 1.5]), W == k(T, T).", 1);
        TermsTakenInModule(plain, tiered, "all_s(L), length(L, 201), last(L, f(a, [b, 1.5])-k(F, F)), F == f(a, [b, 1.5]).", 1, 200);
        // Bound to a term with variables there: compared, then bound to the copy.
        TermsTakenInModule(plain, tiered, "with_term(400, f(A, [B|_])), A == a, B == b.", 1);
        TermsTakenInModule(plain, tiered, "term_of(400, f(A, _), k(P, Q)), A == a, P == Q, P = f(_, [_, Z]), Z =:= 1.5.", 1);
        TermsTakenInModule(plain, tiered, @"\+ with_term(400, f(z, _)), \+ term_of(400, _, k(_, f(_, [c|_]))).", 2);
        // One variable of the call in both arguments.
        TermsTakenInModule(plain, tiered, @"\+ same_s(400, _).", 1);
        // One copy of the row for both of its terms, as the host makes one.
        const string heap = "assertz(s(0, x, y)), retract(s(0, x, y)), heap_whole(D).";
        Assert.True(tiered.Query(heap).Success, "the tier");
        Assert.Equal(plain.Query(heap).Bindings["D"].ToString(), tiered.Query(heap).Bindings["D"].ToString());
    }

    // A term one argument holds twice: a part of the argument is no block of
    // its own, so the row is copied whole here too.
    [Fact]
    public void ARowWithAnArgumentThatHoldsATermTwice_IsCopiedWhole()
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("X = g(1, [b, 1.5]), assertz(s(400, f(X, h(X, a)), 1.0)).").Success);
        TermsTakenInModule(plain, tiered, "term_of(400, f(_, P), _), P == h(g(1, [b, 1.5]), a).", 1);
        TermsTakenInModule(plain, tiered, "term_of(400, f(Q, h(P, _)), _), P == g(1, [b, 1.5]), Q == P.", 1);
        TermsTakenInModule(plain, tiered, "all_s(L), length(L, 201), last(L, f(_, P)-_), P == h(g(1, [b, 1.5]), a).", 1, 200);
    }

    // A term deeper than the comparison follows: the host's row.
    [Fact]
    public void ARowDeeperThanTheComparisonGoes_IsTheHosts()
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("nested(70, T), assertz(s(401, T, 1.0)).").Success);
        TermsLeftToTheHost(plain, tiered, "term_of(401, T, _), nonvar(T).");
    }

    // A fact with an integer past a cell is a row of no table: the host
    // keeps none of its predicate, and no module asks.
    [Fact]
    public void ATableTheHostDoesNotKeep_IsNotRead()
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(400, big, 100000000000000000000000)).").Success);
        TermsLeftToTheHost(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).");
    }

    // q/2 holds twenty facts q(N, N mod 3), the largest N first, and what
    // each test adds; look_q/1 calls it past what the host waits for before
    // it builds the table. Every goal mutates q/2 first, so no snapshot of
    // it is made and its table is asked.
    private static (PrologEngine Plain, PrologEngine Tiered) BothWithRules(string add)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        foreach (var engine in new[] { plain, tiered })
        {
            Assert.True(engine.Query("fill_q(20), look_q(20), look_q(20), get_q(5, J), J == 2.").Success);
            Assert.True(engine.Query(add).Success, add);
        }
        return (plain, tiered);
    }

    private static void RulesTaken(PrologEngine plain, PrologEngine tiered, string goal, int calls, int rows)
    {
        goal = "touch_q, " + goal;
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        Assert.Equal((calls, rows), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("q", 2)), "q/2 ran as a snapshot: the table was not asked");
    }

    // Facts beside a rule: a call whose first clause is a fact is answered
    // inside the module, and the rule is the host's when the call comes to
    // it. A call whose first clause is the rule is the host's.
    [Fact]
    public void AFactBeforeARule_IsAnsweredInsideTheModule()
    {
        var (plain, tiered) = BothWithRules("assertz((q(N, J) :- N > 100, J is N * 2)).");
        RulesTaken(plain, tiered, "get_q(5, J), J == 2.", 1, 0);
        RulesTaken(plain, tiered, "all_q(5, L), L == [2].", 1, 0);
        RulesTaken(plain, tiered, "all_q(200, L), L == [400].", 0, 0);
    }

    // The rule is the predicate's first clause, and may match any call: no
    // call has a fact before it.
    [Fact]
    public void ARuleBeforeEveryFact_LeavesTheTableToTheHost()
    {
        var (plain, tiered) = BothWithRules("asserta((q(N, J) :- N > 100, J is N * 2)).");
        RulesTaken(plain, tiered, "get_q(5, J), J == 2.", 0, 0);
        RulesTaken(plain, tiered, "all_q(200, L), L == [400].", 0, 0);
    }

    // The rule has no key in the argument the call is keyed by, so it is a
    // candidate of every key, in its place in clause order: the facts
    // before it are the module's, and the host goes on from the rule.
    [Fact]
    public void ARuleBetweenFacts_KeepsItsPlace()
    {
        var (plain, tiered) = BothWithRules("assertz(q(5, first)), assertz((q(N, mid) :- N < 10)), assertz(q(5, last)).");
        RulesTaken(plain, tiered, "all_q(5, L), L == [2, first, mid, last].", 1, 1);
        RulesTaken(plain, tiered, "all_q(7, L), L == [1, mid].", 1, 0);
    }

    // The table takes its first rule while a call is open over its rows:
    // the call goes on over the rows it began with, inside the module, and
    // does not see the rule.
    [Fact]
    public void ACallOpenWhenTheTableTookARule_GoesOnOverItsRows()
    {
        var (plain, tiered) = BothWithRules("true.");
        const string goal = "touch_q, every_then(L), length(L, 20).";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, "the tier");
        Assert.Equal((1, 19), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        RulesTaken(plain, tiered, "all_q(5, L), L == [2, late].", 1, 0);
    }

    // A row with a variable is read inside the module: it has no key in
    // that argument, so it is a candidate of every key there, in its place
    // in clause order, and its variable takes the call's term.
    [Fact]
    public void ARowWithAVariable_IsReadInsideTheModule()
    {
        var (plain, tiered) = BothWithRules("assertz(q(_, any)), assertz(q(5, last)).");
        RulesTaken(plain, tiered, "all_q(5, L), L == [2, any, last].", 1, 2);
        RulesTaken(plain, tiered, "all_q(77, L), L == [any].", 1, 0);
        // Keyed by its second argument alone, which the row has: the first
        // is the row's variable.
        RulesTaken(plain, tiered, "get_q(77, any).", 1, 0);
        // The call's own variable there stays unbound and its own, and a
        // term of the call there binds nothing.
        RulesTaken(plain, tiered, @"get_q(N, any), get_q(M, any), var(N), N \== M.", 2, 0);
        RulesTaken(plain, tiered, "all_q(k(9), L), L == [any].", 1, 0);
    }

    // Two rows with no key between the rows of the key: a call goes on
    // past each once, the choice point keeping its place among them.
    [Fact]
    public void RowsWithNoKey_AreEachTakenOnce()
    {
        var (plain, tiered) = BothWithRules("assertz(q(_, w1)), assertz(q(5, b)), assertz(q(_, w2)).");
        RulesTaken(plain, tiered, "all_q(5, L), L == [2, w1, b, w2].", 1, 3);
    }

    // A variable inside a term of the row: a variable of the call's term
    // takes it as a new variable, a ground term of the call binds nothing,
    // and a call that leaves the argument unbound takes a copy of the term.
    [Fact]
    public void ATermOfARowWithAVariable_IsUnifiedInsideTheModule()
    {
        var (plain, tiered) = BothWithRules("assertz(q(k(_), in(_))), assertz(q(k(1), one)).");
        RulesTaken(plain, tiered, "get_q(k(Z), V), var(Z), V = in(W), var(W).", 1, 0);
        RulesTaken(plain, tiered, "all_q(k(1), L), L = [in(A), one], var(A).", 1, 1);
        RulesTaken(plain, tiered, "all_q(k(2), L), L = [in(A)], var(A).", 1, 0);
    }

    // One variable of the call in two arguments, and a row whose first
    // term has a variable where the second has an integer: what the
    // call's variable took from the first is unified with the second.
    [Fact]
    public void AVariableOfTheCallTwice_UnifiesTwoTermsOfARow()
    {
        var (plain, tiered) = BothWithRules("assertz(q(p(_), p(1))), assertz(q(p(_, 2), p(3, 4))).");
        RulesTaken(plain, tiered, "same_q(L), L == [2, 1, p(1)].", 1, 21);
    }

    // A variable twice in a row is the host's: the two terms a call has
    // there are unified with each other, which no module does.
    [Fact]
    public void ARowWithAVariableTwice_IsTheHosts()
    {
        var (plain, tiered) = BothWithRules("assertz(q(x(S), y(S))).");
        RulesTaken(plain, tiered, "all_q(x(1), L), L == [y(1)].", 0, 0);
        RulesTaken(plain, tiered, "get_q(5, J), J == 2.", 1, 0);
    }

    // A row with a string is read by a call that compares no string: each
    // of its arguments an atom, an integer or a variable of its own. A
    // variable takes a copy of the string, and no atom of the call is it.
    // A call bound there to a string or to a term is the host's.
    [Fact]
    public void AStringOfARow_IsTakenByAVariable()
    {
        var (plain, tiered) = BothWithRules(@"assertz(q(100, ""text"")), assertz(q(101, ""more"")), assertz(q(102, """")).");
        // The empty string is the empty list, an atom.
        RulesTaken(plain, tiered, "get_q(102, []).", 1, 0);
        RulesTaken(plain, tiered, @"get_q(100, S), S == ""text"".", 1, 0);
        RulesTaken(plain, tiered, @"get_q(101, S), length(S, 4), get_q(100, T), S \== T.", 2, 0);
        RulesTaken(plain, tiered, @"\+ get_q(100, foo), \+ get_q(100, 7).", 2, 0);
        RulesTaken(plain, tiered, @"get_q(100, ""text""), \+ get_q(100, ""other"").", 0, 0);
        RulesTaken(plain, tiered, @"get_q(100, [t|_]).", 0, 0);
    }

    // Strings in a row of any shape: two of them, one inside a term, one
    // beside a list and a float. Every row is read by a call with a
    // variable of its own in each argument.
    [Fact]
    public void RowsWithStringsOfAnyShape_AreReadBySimpleCalls()
    {
        var (plain, tiered) = BothWithRules(
            @"assertz(q(""dup"", ""dip"")), assertz(q(k(""in""), [x, ""y""])), assertz(q(103, p(""z"", 1.5))).");
        RulesTaken(plain, tiered, @"pairs_q(L), length(L, 23), last(L, 103-p(Z, F)), Z == ""z"", F =:= 1.5.", 1, 22);
        RulesTaken(plain, tiered, @"get_q(103, V), V = p(S, _), S == ""z"".", 1, 0);
        // Bound to a term there, the call compares: the host's.
        RulesTaken(plain, tiered, @"get_q(103, p(S, _)), S == ""z"".", 0, 0);
        RulesTaken(plain, tiered, @"get_q(k(S), _), S == ""in"".", 0, 0);
    }

    // One variable of the call in both arguments: it would take a string
    // and then meet a second term, which the host compares. The rows with
    // a string are the host's for that call, from the first of them on.
    [Fact]
    public void ARepeatedVariable_LeavesTheRowsWithStringsToTheHost()
    {
        var (plain, tiered) = BothWithRules(
            @"assertz(q(""abc"", foo)), assertz(q(""dup"", ""dip"")), assertz(q(""dup"", ""dup"")), assertz(q(bar, bar)).");
        RulesTaken(plain, tiered, @"same_q(L), L == [2, 1, ""dup"", bar].", 1, 19);
        // The same variable reached through another: one variable still.
        RulesTaken(plain, tiered, @"tied_q(L), L == [2, 1, ""dup"", bar].", 1, 19);
    }

    // A predicate of facts whose table the modules read has no snapshot. A
    // call the modules leave to the host in a query that changes nothing
    // (here the first by the second argument, whose hash the host builds
    // answering it) is not counted toward one, and the calls after it are
    // answered from the table.
    [Fact]
    public void APredicateOfFactsTheModulesRead_HasNoSnapshot()
    {
        var (plain, tiered) = BothWithRules("true.");
        const string goal = "by_j(2, L), length(L, 7).";
        Assert.True(plain.Query(goal).Success, "Tier-0");
        Assert.True(tiered.Query(goal).Success, "the tier");
        long before = tiered.FactCallsInModule, resumed = tiered.FactRowsResumedInModule;
        Assert.True(tiered.Query(goal).Success, "the tier");
        Assert.Equal((1, 6), ((int)(tiered.FactCallsInModule - before), (int)(tiered.FactRowsResumedInModule - resumed)));
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("q", 2)), "q/2 has a snapshot");
    }

    // The host has not built the table yet: the calls it answers meanwhile
    // are not counted toward a snapshot either, and the table takes the
    // calls after them.
    [Fact]
    public void ATableTheHostHasNotBuiltYet_IsWaitedFor()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        foreach (var engine in new[] { plain, tiered })
        {
            Assert.True(engine.Query("fill_q(20).").Success);
            Assert.True(engine.Query("look_q(20), look_q(20).").Success);
        }
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("look_q(20).").Success);
        Assert.Equal(20, tiered.FactCallsInModule - before);
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("q", 2)), "q/2 has a snapshot");
    }

    // A goal that loads a file again gives its dynamic predicate another
    // chain, and another table with it. A module reads that one, in the goal
    // and after it; over the tables' own arrays, as the page reads them, the
    // old chain leaves the directory at once and the new one takes the place
    // it had in the image. A goal that consults clauses for another module's
    // predicate adds them to the chain it has, and the table takes them.
    [Theory]
    [InlineData("reconsult", "kept.pl", true)]
    [InlineData("consult", "more.pl", false)]
    public void AfterALoad_AModuleReadsTheTableOfThePredicatesChain(string load, string loaded, bool replaces)
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "shumway-facts-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        string At(string file) => System.IO.Path.Combine(dir, file).Replace('\\', '/');
        System.IO.File.WriteAllText(At("kept.pl"),
            ":- module(kept, [held/1, hold/1]).\n:- dynamic item/1.\nitem(1).\nitem(2).\n"
            + "held(X) :- item(X).\nhold(0) :- !.\nhold(N) :- item(2), N1 is N - 1, hold(N1).\n");
        System.IO.File.WriteAllText(At("more.pl"), "kept:item(3).\n");
        try
        {
            var plain = new PrologEngine();
            plain.IlPromotion.Threshold = 0;
            var (tiered, _) = TieredEngine.Build("");
            foreach (var engine in new[] { plain, tiered })
            {
                engine.ConsultFile(At("kept.pl"));
                Assert.True(engine.Query("hold(20), hold(20).").Success);
            }
            Assert.True(Pinned(tiered, "kept$item", 1), "kept:item/1 had no table in the image: the test proves nothing");
            int places = tiered.DynChains.FactImage.Places;
            string goal = $"{load}('{At(loaded)}'), findall(X, held(X), L).";
            if (replaces)
                System.IO.File.WriteAllText(At("kept.pl"), System.IO.File.ReadAllText(At("kept.pl")).Replace("item(2).\nheld", "item(2).\nitem(7).\nheld"));
            for (int round = 0; round < 3; round++)
            {
                string expected = plain.Query(goal).Bindings["L"].ToString()!;
                Assert.True(plain.Query($"findall(X, held(X), [1,2{(replaces ? ",7" : string.Concat(System.Linq.Enumerable.Repeat(",3", round + 1)))}]).").Success, expected);
                Assert.Equal(expected, tiered.Query(goal).Bindings["L"].ToString());
                Assert.True(Pinned(tiered, "kept$item", 1) != replaces, "the image has the table of the chain the load replaced, or lost the one it left");
                Assert.True(tiered.Query("hold(20), hold(20).").Success);
                Assert.True(Pinned(tiered, "kept$item", 1), "the table of the predicate's chain is not in the image");
                Assert.Equal(expected, tiered.Query("findall(X, held(X), L).").Bindings["L"].ToString());
            }
            Assert.Equal(places, tiered.DynChains.FactImage.Places);
        }
        finally { System.IO.Directory.Delete(dir, recursive: true); }
    }

    // Whether a predicate's table is in the directory of the image a world
    // that shares the engine's memory reads. The addresses in it are that
    // world's, of 32 bits: nothing past the directory is read here.
    private static bool Pinned(PrologEngine engine, string name, int arity)
    {
        engine.DynChains.FactImage.PinImage(out long directory, out int mask);
        if (directory == 0) return false;
        int marker = Activation.EncodeResumeMarker(Fid(name, arity), 0);
        for (int row = 0; row <= mask; row++)
            if (System.Runtime.InteropServices.Marshal.ReadInt32((System.IntPtr)(directory + row * 8)) == marker)
                return true;
        return false;
    }

    // A predicate of facts alone has its table read by the modules or its
    // snapshot, whatever its shape: never neither, which would send every
    // call to the host.
    [Theory]
    [InlineData("one(1).", "one(1)", 0)]
    [InlineData("flag.", "flag", 0)]
    [InlineData("wide(1, a). wide(2, b). wide(3, c).", "wide(2, _)", 0)]
    [InlineData("big(1, 123456789012345678901234567890). big(2, 5).", "big(2, _)", 0)]
    [InlineData("twice(1, X, X). twice(2, a, b).", "twice(2, _, _)", 0)]
    [InlineData("later(0).", "later(3)", 3)]
    public void APredicateOfFacts_HasItsTableOrItsSnapshot(string facts, string call, int asserted)
    {
        string name = call.Split('(')[0];
        int arity = call.Contains('(') ? call.Split(',').Length : 0;
        string corpus = $":- dynamic({name}/{arity}).\n{facts}\n"
            + $"loop(0) :- !.\nloop(N) :- {call}, N1 is N - 1, loop(N1).\n"
            + $"grow(0) :- !.\ngrow(N) :- assertz({name}(N)), N1 is N - 1, grow(N1).\n";
        var (tiered, _) = TieredEngine.Build(corpus);
        if (asserted > 0) Assert.True(tiered.Query($"grow({asserted}).").Success);
        for (int i = 0; i < 3; i++)
            Assert.True(tiered.Query("loop(30).").Success);
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("loop(30).").Success);
        bool table = tiered.FactCallsInModule - before == 30;
        bool snapshot = tiered.IlPromotion.Wasm!.HasShadow(Fid(name, arity));
        Assert.True(table != snapshot, $"{name}/{arity}: table {table}, snapshot {snapshot}");
    }

    // A table with a row that is the host's alone leaves the predicate its
    // snapshot, once the host has built it and seen the row. A rule among
    // the facts does from the first call the host answers in a query that
    // changes nothing, with no table to wait for.
    [Theory]
    [InlineData("look_q(20), look_q(20), assertz(q(x(S), y(S))).", "all_q(x(1), L), L == [y(1)].")]
    [InlineData("assertz((q(N, J) :- N > 100, J is N * 2)).", "all_q(200, L), L == [400].")]
    public void ATableWithARowOfTheHosts_LeavesThePredicateItsSnapshot(string add, string goal)
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        foreach (var engine in new[] { plain, tiered })
        {
            Assert.True(engine.Query("fill_q(20), " + add).Success);
            Assert.True(engine.Query(goal).Success, goal);
            Assert.True(engine.Query(goal).Success, goal);
        }
        Assert.True(tiered.IlPromotion.Wasm!.HasShadow(Fid("q", 2)), "q/2 has no snapshot");
    }

    // A rule whose head has another atom than the call's in a bound
    // argument is no candidate, though it is the first clause and has no
    // key in the argument the call is keyed by.
    [Fact]
    public void ARuleOfAnotherKey_IsNoCandidate()
    {
        var (plain, tiered) = BothWithRules("asserta((q(X, 9) :- X > 100)).");
        RulesTaken(plain, tiered, "get_q(5, 2).", 1, 0);
        RulesTaken(plain, tiered, "get_q(200, 9).", 0, 0);
    }

    [Fact]
    public void APredicateWithDeterministicModes_IsTheHosts()
    {
        var (plain, tiered) = Both();
        long before = tiered.FactCallsInModule;
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_m(1000), look_m(1000), look_m(1000).").Success);
        Assert.Equal(before, tiered.FactCallsInModule);
    }

    [Fact]
    public void ATableEmptied_AnswersNoCall()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
        {
            Assert.True(engine.Query(@"retractall(t(_, _, _)), \+ in_last(57, _), \+ in_last(_, 7).").Success, "after retractall/1");
            Assert.True(engine.Query(@"fill(100), look(100, 0, _), in_last(57, 7), \+ in_last(500, _).").Success, "filled again");
        }
    }

    // Two bindings a call, each of a variable older than the one choice
    // point under them all, and no frame left on the stack: the trail fills
    // alone, and the module leaves for the host to grow it. Undone
    // afterwards, down to the first.
    [Fact]
    public void CallsThatFillTheTrail_LeaveForTheHost()
    {
        var (plain, tiered) = Both();
        Assert.True(plain.Query("fills_the_trail(1000).").Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("fills_the_trail(1000).").Success, "the tier");
        long inModule = tiered.FactCallsInModule - before;
        Assert.True(inModule >= 900, $"{inModule} calls answered inside the modules, of 1000");
    }

    // One module of the world holds the code that reads a table, and the
    // mailbox says where it sits in the function table: here, past entries
    // of another's, where no slot left at zero names it.
    [Fact]
    public void TheFactModule_IsReachedWhereTheTableHasIt()
    {
        using var space = new DesktopWasmSpace();
        space.Functions.Grow(3);
        var (tiered, _, _) = TieredEngine.BuildWithWorld(Corpus, wasmThreshold: 1, new DesktopWasmWorld(space));
        Assert.True(tiered.Query("fill(1000), look(1000, 0, S), S =:= 24500.").Success);
        Assert.True(tiered.Query("first_of(7, _), first_of(8, _).").Success);
        TakenOnce(tiered, "in_last(57, K), K == 7.", 1, 0);
        TakenOnce(tiered, "by_second(7, L), length(L, 20).", 1, 19);
    }

    // A module baked into a bundle holds none of that code either: it
    // reaches the fact module of the world it is installed in.
    [Fact]
    public void ABakedModule_ReadsATableThroughTheWorldsFactModule()
    {
        const string library = """
            :- module(stock, [stock_fill/1, stock_look/3, stock_each/2]).
            :- dynamic(item/2).
            stock_fill(0) :- !.
            stock_fill(N) :- K is N mod 50, assertz(item(N, K)), N1 is N - 1, stock_fill(N1).
            stock_look(0, S, S) :- !.
            stock_look(N, S0, S) :- item(N, K), S1 is S0 + K, N1 is N - 1, stock_look(N1, S1, S).
            stock_each(K, L) :- findall(N, item(N, K), L).
            """;
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(library, "stock") },
            Library = true,
            WasmBaker = b => WasmBundleTier.Bake(b, stdlib: false),
        });
        Assert.True(link.Success, string.Join(", ", link.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(link.Bytes!);
        Assert.NotEmpty(bundle.WasmModules);

        // No promotion of its own: the bundle's modules are the only wasm it gets.
        var engine = new PrologEngine();
        var store = engine.IlPromotion;
        store.Threshold = 0;
        using var world = new DesktopWasmWorld();
        store.Wasm = new WasmPromotionStore(store)
        {
            Threshold = int.MaxValue,
            BundleInstaller = (eng, bytes, linked) => WasmBundleTier.Install(eng, world, bytes, linked),
            StaleEvicted = world.Evict,
        };
        engine.LoadBundle(bundle);

        Assert.True(engine.Query("stock:stock_fill(1000), stock:stock_look(1000, 0, S), S =:= 24500.").Success);
        Assert.True(engine.FactCallsInModule >= 400, $"{engine.FactCallsInModule} calls answered inside the modules, of 1000");
        const string each = "stock:stock_each(7, L), length(L, 20).";
        Assert.True(engine.Query(each).Success);
        long resumed = engine.FactRowsResumedInModule;
        Assert.True(engine.Query(each).Success);
        Assert.Equal(19, engine.FactRowsResumedInModule - resumed);
    }

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
}
