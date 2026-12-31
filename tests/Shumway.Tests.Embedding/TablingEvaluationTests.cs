using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-077: a tabled call sees a table that is complete wherever the
/// call is written; a cut and an aggregate over a table that is not are
/// errors; a negation the compiler marks, or written <c>tnot/1</c>, gets its
/// well-founded value; an answer keeps its constraints; a table follows the
/// dynamic predicates its clauses reach. Each case runs interpreted and
/// compiled at the first call.</summary>
public sealed class TablingEvaluationTests
{
    private const string Report = @"
        t(Goal) :- ( catch(Goal, error(E, _), (write(E), true)) -> true ; write(fails) ).
        wf(G) :- well_founded(G, S), write(S).
        all(T, G) :- findall(T, G, L), write(L).
        ";

    private static void Writes(string program, string goal, string written, int rounds = 2)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var output = new StringWriter();
            var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(program + Report);
            for (int round = 0; round < rounds; round++)
            {
                output.GetStringBuilder().Clear();
                Assert.True(engine.Query($"t(({goal})).").Success);
                Assert.Equal(written, output.ToString());
            }
        }
    }

    // ----- a table is complete for whoever calls it -----

    private const string Complete = @"
        :- table path/2, a/1, b/1, c/1, d/1, g/1, fact/2, len/2, ev/1, od/1, ng/2.
        edge(a,b). edge(b,c). edge(c,a). edge(c,d).
        path(X,Y) :- path(X,Z), edge(Z,Y).
        path(X,Y) :- edge(X,Y).
        a(X) :- helper(X).
        helper(X) :- b(X).
        b(X) :- b(Y), X is Y+1, X < 4.
        b(1).
        c(X) :- findall(Y, d(Y), L), length(L, X).
        d(X) :- d(Y), X is Y+1, X < 4.
        d(1).
        g(X) :- call(h, X).
        h(X) :- g(Y), X is Y+1, X < 4.
        h(1).
        fact(0,1) :- !.
        fact(N,F) :- N1 is N-1, fact(N1,F1), F is N*F1.
        len(0,0).
        len(N,L) :- N > 0, M is N-1, len(M,K), L is K+1.
        ev(0).
        ev(N) :- N > 0, M is N-1, od(M).
        od(N) :- N > 0, M is N-1, ev(M).
        ng(_, 0).
        ng(f(X), N) :- ng(X, M), M < 3, N is M+1.
        ";

    // The answers are those a reference system that has tabling gives.
    [Theory]
    [InlineData("findall(Y, path(a,Y), L), msort(L, S), write(S)", "[a,b,c,d]")]
    [InlineData("findall(X-Y, path(X,Y), L), length(L, N), write(N)", "12")]
    [InlineData("all(X, a(X))", "[1,2,3]")]
    [InlineData("all(X, c(X))", "[3]")]
    [InlineData("all(X, g(X))", "[1,2,3]")]
    [InlineData("all(F, fact(5,F))", "[120]")]
    [InlineData("len(2000, K), write(K)", "2000")]
    [InlineData("( ev(100) -> write(yes) ; write(no) )", "yes")]
    [InlineData("findall(N, ng(_, N), L), write(L)", "[0,1,2,3]")]
    public void ACall_SeesItsTableComplete(string goal, string written)
        => Writes(Complete, goal, written);

    // ----- a cut, an aggregate -----

    private const string Cuts = @"
        :- table c1/1, c2/1, c3/1, d/1, ag/1, el/1, cnt/1.
        c1(X) :- c1(Y), !, X is Y + 1, X < 3.
        c1(0).
        c2(X) :- once(c2(Y)), X is Y + 1, X < 3.
        c2(0).
        c3(X) :- ( c3(Y) -> X is Y + 1, X < 3 ; fail ).
        c3(0).
        d(1). d(2). d(3).
        first(X) :- d(X), !.
        ag(N) :- findall(X, el(X), L), length(L, N).
        el(1).
        el(X) :- ag(N), N < 3, X is N + 1.
        cnt(N) :- findall(X, d(X), L), length(L, N).
        ";

    [Theory]
    [InlineData("all(X, c1(X))", "permission_error(cut,incomplete_table,c1/1)")]
    [InlineData("all(X, c2(X))", "permission_error(cut,incomplete_table,c2/1)")]
    [InlineData("all(X, c3(X))", "permission_error(cut,incomplete_table,c3/1)")]
    [InlineData("first(X), write(X)", "1")]
    [InlineData("all(X, ag(X))", "permission_error(aggregate,incomplete_table,ag/1-el/1)")]
    [InlineData("cnt(N), write(N)", "3")]
    public void ACutOrAnAggregate_OverATableThatIsNotComplete_IsAnError(string goal, string written)
        => Writes(Cuts, goal, written);

    // ----- negation -----

    private const string Negation = @"
        :- table p/0, q/0, s/0, a/0, b/0, win/1, good/1, bad/1.
        p :- \+ q.
        q :- \+ p.
        s :- \+ s.
        base.
        a :- base.
        a :- \+ b.
        b :- \+ a.
        move(a, b).  move(b, a).  move(c, d).
        win(X) :- move(X, Y), \+ win(Y).
        num(1).  num(2).  num(3).
        bad(2).
        good(X) :- num(X), \+ bad(X).
        % a negation in a predicate that names no tabled one
        :- table h1/0, h2/0, k1/0, k2/0.
        h1 :- nh(h2).
        h2 :- nh(h1).
        nh(G) :- \+ G.
        k1 :- nk(k2).
        k2 :- nk(k1).
        nk(G) :- tnot(G).
        :- table ok/1, lp/1, dn/0, e0/0, e1/0, u/1, cu/1, l1/1, l2/1, l3/1.
        child(r, a). child(r, b). child(a, c).
        ok(c). ok(b).
        ok(N) :- child(N, _), forall(child(N, C), ok(C)).
        arc(x, y). arc(y, x).
        lp(N) :- forall(arc(N, M), lp(M)).
        dn :- \+ \+ dn.
        e0.
        e1 :- \+ \+ e0.
        u(1).
        u(2) :- \+ u(2).
        cu(N) :- findall(X, u(X), L), length(L, N).
        n(1). n(2). n(3). n(4).
        l3(X) :- n(X), X > 2.
        l2(X) :- n(X), \+ l3(X).
        l1(X) :- n(X), \+ l2(X).
        ";

    [Theory]
    [InlineData("wf(p), wf(q), wf(s)", "undefinedundefinedundefined")]
    [InlineData("wf(a), wf(b)", "truefalse")]
    [InlineData("wf(win(a)), wf(win(b)), wf(win(c)), wf(win(d))", "undefinedundefinedtruefalse")]
    [InlineData("( p -> write(yes) ; write(no) )", "no")]
    [InlineData("all(X, win(X))", "[c]")]
    [InlineData("all(X, good(X))", "[1,3]")]
    [InlineData("wf(good(1)), wf(good(2))", "truefalse")]
    [InlineData("wf(h1)", "permission_error(cut,incomplete_table,h2/0)")]
    [InlineData("wf(k1), wf(k2)", "undefinedundefined")]
    [InlineData("all(X, ok(X))", "[c,b,r,a]")]
    [InlineData("wf(lp(x))", "undefined")]
    [InlineData("wf(dn), wf(e1)", "undefinedtrue")]
    [InlineData("wf(u(1)), wf(u(2)), wf(u(3))", "trueundefinedfalse")]
    [InlineData("cu(N), write(N)", "permission_error(aggregate,undefined_table,cu/1-u/1)")]
    [InlineData("all(X, l1(X)), all(X, l2(X))", "[3,4][1,2]")]
    public void ANegation_GetsItsWellFoundedValue(string goal, string written)
        => Writes(Negation.Replace(@"\\+", @"\+"), goal, written);

    // ----- constraints -----

    private const string Constraints = @"
        :- use_module(library(dif)).
        :- use_module(library(freeze)).
        :- use_module(library(clpfd)).
        :- table pd/1, pc/1, pf/1, nums/1, mixed/1.
        pd(X) :- dif(X, a).
        pc(X) :- X #> 3, X #< 7.
        pf(X) :- freeze(X, write(woke)).
        nums(1). nums(2). nums(3).
        mixed(1).
        mixed(X) :- dif(X, 1).
        ";

    [Theory]
    [InlineData("pd(X), X = b, write(yes)", "yes")]
    [InlineData("pd(X), X = a, write(wrong)", "fails")]
    [InlineData("pc(X), X = 5, write(yes)", "yes")]
    [InlineData("pc(X), X = 9, write(wrong)", "fails")]
    [InlineData("all(X, (pc(X), label([X])))", "[4,5,6]")]
    [InlineData("pf(X), X = 1", "woke")]
    // The caller's constraints act as it reads, and the table is whole after.
    [InlineData("all(X, (dif(X, 2), nums(X))), all(Y, nums(Y))", "[1,3][1,2,3]")]
    [InlineData("all(X, (X #> 1, nums(X))), all(Y, nums(Y))", "[2,3][1,2,3]")]
    [InlineData("all(X, (mixed(X), X = 1)), all(Y, (mixed(Y), Y = 2))", "[1][2]")]
    public void AnAnswer_KeepsItsConstraints(string goal, string written)
        => Writes(Constraints, goal, written);

    // ----- clauses that change -----

    private const string Changing = @"
        :- dynamic edge/2, other/1, rule/2.
        :- table reach/2, up/1, quiet/1.
        edge(a, b).
        reach(X, Y) :- hop(X, Y).
        reach(X, Y) :- reach(X, Z), hop(Z, Y).
        hop(X, Y) :- edge(X, Y).
        hop(X, Y) :- rule(X, Y).
        up(X) :- reach(a, X).
        quiet(X) :- member(X, [1,2]), write(ran).
        ";

    [Fact]
    public void ATable_FollowsTheDynamicPredicatesItsClausesReach()
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var output = new StringWriter();
            var engine = new PrologEngine { Out = output, Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(Changing + Report);
            string Run(string goal)
            {
                output.GetStringBuilder().Clear();
                Assert.True(engine.Query(goal + ".").Success, goal);
                return output.ToString();
            }
            Assert.Equal("[b]", Run("all(X, reach(a, X))"));
            Assert.Equal("ranran[1,2]", Run("all(X, quiet(X))"));
            // Through a helper, and through the table that calls it.
            Assert.Equal("[b,c][b,c]", Run("assertz(edge(b, c)), all(X, reach(a, X)), all(Y, up(Y))"));
            Assert.Equal("[b]", Run("retract(edge(b, c)), all(X, reach(a, X))"));
            // A clause added to a dynamic predicate brings what it calls.
            Assert.Equal("[b]", Run("assertz((rule(X, z) :- other(X))), all(Y, reach(a, Y))"));
            Assert.Equal("[b,z]", Run("assertz(other(a)), all(Y, reach(a, Y))"));
            Assert.Equal("[z]", Run("retractall(edge(_, _)), all(Y, reach(a, Y))"));
            // A table that reaches none of them was not computed again.
            Assert.Equal("[1,2]", Run("all(X, quiet(X))"));
        }
    }

    // ----- the clauses stay as written -----

    [Theory]
    // A grammar rule, a single-sided rule, a cut in a clause.
    [InlineData(@":- table expr//1.
                  expr(X) --> expr(Y), [+], num(Z), { X is Y + Z }.
                  expr(X) --> num(X).
                  num(1) --> [1].
                  num(2) --> [2].",
                "phrase(expr(V), [1,+,2,+,1]), write(V)", "4")]
    [InlineData(@":- table size/2.
                  size([], N) => N = 0.
                  size([_|T], N) => size(T, M), N is M + 1.",
                "size([a,b,c], N), write(N)", "3")]
    [InlineData(@":- table kind/2.
                  kind(X, small) :- X < 10, !.
                  kind(_, big).",
                "all(K, kind(3, K)), all(K2, kind(30, K2))", "[small][big]")]
    public void TheClausesOfATabledPredicate_MeanWhatTheyMeanUntabled(string program, string goal, string written)
        => Writes(program, goal, written);

    [Fact]
    public void TwoModules_EachHaveTheirOwnPrivateTabledPredicate()
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = new PrologEngine { Error = TextWriter.Null };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(@"
                :- module(one, [first/1]).
                :- table inner/1.
                inner(1).
                inner(X) :- inner(Y), X is Y + 1, X < 3.
                first(L) :- findall(X, inner(X), L).");
            engine.ConsultString(@"
                :- module(two, [second/1]).
                :- table inner/1.
                inner(a).
                second(L) :- findall(X, inner(X), L).");
            for (int round = 0; round < 2; round++)
            {
                Assert.True(engine.Query("first(L), L == [1,2].").Success);
                Assert.True(engine.Query("second(L), L == [a].").Success);
            }
        }
    }

    [Fact]
    public void ASecondText_AddsClauses_AndAReloadReplacesThem()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shumway-tabling-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, "first.pl").Replace('\\', '/');
            string second = Path.Combine(dir, "second.pl").Replace('\\', '/');
            File.WriteAllText(first, ":- table r/1.\nr(1).\nr(X) :- r(Y), X is Y + 1, X < 3.\n");
            File.WriteAllText(second, "r(10).\n");
            var engine = new PrologEngine { Error = TextWriter.Null };
            Assert.True(engine.Query($"consult('{first}'), findall(X, r(X), L), L == [1,2].").Success);
            Assert.True(engine.Query($"consult('{second}'), findall(X, r(X), L), L == [1,2,10].").Success);
            Assert.True(engine.Query($"reconsult('{first}'), findall(X, r(X), L), L == [1,2].").Success);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ----- cost, as runs of a clause -----

    private const string Counted = @"
        :- dynamic runs/1.
        runs(0).
        ran :- retract(runs(N)), M is N + 1, assertz(runs(M)).
        :- table down/1, left/2, right/2.
        down(0) :- ran.
        down(N) :- N > 0, ran, M is N - 1, down(M).
        link(N, M) :- N < 50, M is N + 1.
        left(X, Y) :- left(X, Z), link(Z, Y), ran.
        left(X, Y) :- link(X, Y), ran.
        right(X, Y) :- link(X, Y), ran.
        right(X, Y) :- link(X, Z), right(Z, Y), ran.
        ";

    private static long RunsOf(PrologEngine engine, string goal)
    {
        Assert.True(engine.Query("retractall(runs(_)), assertz(runs(0)).").Success);
        Assert.True(engine.Query(goal + ".").Success, goal);
        var answer = engine.Query("runs(N).");
        Assert.True(answer.Success);
        return long.Parse(answer.Bindings["N"].ToString()!);
    }

    [Fact]
    public void ARecursionWithNoLoop_RunsEachSubgoalOnce_AndACompleteTableRunsNothing()
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.ConsultString(Counted);
        // The counter is a dynamic predicate no table reaches by a name the
        // clauses of ran/0 do not hide: it is called through ran/0, which
        // the tables reach, so each count below starts from tables emptied.
        Assert.Equal(1001, RunsOf(engine, "down(1000)"));
    }

    [Fact]
    public void ALeftRecursionOverAChain_TakesAFixedNumberOfRounds()
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.ConsultString(Counted);
        // 50 answers from one subgoal: each round runs the two clauses over
        // the answers there are. Three rounds at most, not one per answer.
        long runs = RunsOf(engine, "findall(Y, left(0, Y), L), length(L, 50)");
        Assert.InRange(runs, 50, 3 * 51);
    }

    [Fact]
    public void ARightRecursionOverAChain_RunsEachSubgoalOnce()
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.ConsultString(Counted);
        // 51 subgoals, each its own component: one round each. The subgoal of
        // N has 50 - N answers, each derived once.
        long runs = RunsOf(engine, "findall(Y, right(0, Y), L), length(L, 50)");
        Assert.Equal(50 * 51 / 2, runs);
    }
}
