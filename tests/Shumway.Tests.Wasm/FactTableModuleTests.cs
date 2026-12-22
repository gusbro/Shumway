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

    [Fact]
    public void ATableWithStructures_IsTheHosts()
    {
        var (plain, tiered) = Both();
        long before = tiered.FactCallsInModule;
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_u(1000), look_u(1000), look_u(1000).").Success);
        Assert.Equal(before, tiered.FactCallsInModule);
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

    // An argument bound to a structure or to a float, and one variable in
    // two arguments, are the host's calls.
    [Theory]
    [InlineData("with_term(57, p(K, _)), K == 7.")]
    [InlineData("with_float(57, 28.5).")]
    [InlineData(@"\+ same_s(57, _), same_s(303, X), X == k(1).")]
    public void ACallBoundToATerm_IsTheHosts(string goal)
    {
        var (plain, tiered) = BothWithTerms();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(s(303, k(1), k(1))).").Success);
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        TermsLeftToTheHost(plain, tiered, goal);
    }

    // A row no module reads makes the table the host's: a string, a
    // variable, a term two arguments share, an integer past a cell, a rule.
    [Theory]
    [InlineData(@"assertz(s(400, ""text"", 1.0)).")]
    [InlineData("assertz(s(400, v(_), 1.0)).")]
    [InlineData("X = f(a, b), assertz(s(400, X, k(X))).")]
    [InlineData("assertz(s(400, big, 100000000000000000000000)).")]
    [InlineData("assertz((s(400, x, y) :- fail)).")]
    public void ATableWithARowNoModuleReads_IsTheHosts(string add)
    {
        var (plain, tiered) = BothWithTerms();
        TermsTakenInModule(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query(add).Success, add);
        TermsLeftToTheHost(plain, tiered, "term_of(57, T, _), T == p(7, q(57)).");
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

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
}
