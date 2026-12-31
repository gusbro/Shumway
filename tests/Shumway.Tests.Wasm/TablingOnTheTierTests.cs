using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-077 with every predicate a wasm module at its first call:
/// the clauses of a tabled predicate are ordinary clauses of the tier, and
/// the evaluation is the host's.</summary>
public sealed class TablingOnTheTierTests
{
    private const string Corpus = """
        :- dynamic edge/2.
        :- table path/2, a/1, b/1, c/1, d/1, len/2, c1/1, ag/1, el/1.
        :- table p/0, q/0, win/1, good/1, bad/1, k1/0, k2/0, h1/0, h2/0.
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
        len(0,0).
        len(N,L) :- N > 0, M is N-1, len(M,K), L is K+1.
        c1(X) :- c1(Y), !, X is Y + 1, X < 3.
        c1(0).
        ag(N) :- findall(X, el(X), L), length(L, N).
        el(1).
        el(X) :- ag(N), N < 3, X is N + 1.
        p :- \+ q.
        q :- \+ p.
        move(a, b).  move(b, a).  move(c, d).
        win(X) :- move(X, Y), \+ win(Y).
        num(1).  num(2).  num(3).
        bad(2).
        good(X) :- num(X), \+ bad(X).
        k1 :- nk(k2).
        k2 :- nk(k1).
        nk(G) :- tnot(G).
        h1 :- nh(h2).
        h2 :- nh(h1).
        nh(G) :- \+ G.
        :- dynamic dt/1.
        :- table dt/1.
        dt(1).
        dt(X) :- dt(Y), X is Y * 2, X < 20.
        r(Goal, R) :- catch(( Goal -> R = yes ; R = no ), error(E, _), R = E).
        s(Goal, S) :- well_founded(Goal, S).
        """;

    [Theory]
    [InlineData("findall(Y, path(a,Y), L), msort(L, S), S == [a,b,c,d]")]
    [InlineData("findall(X, a(X), L), L == [1,2,3]")]
    [InlineData("findall(X, c(X), L), L == [3]")]
    [InlineData("len(300, K), K == 300")]
    [InlineData("r(c1(_), R), R == permission_error(cut, incomplete_table, c1/1)")]
    [InlineData("r(ag(_), R), R == permission_error(aggregate, incomplete_table, ag/1-el/1)")]
    [InlineData("s(p, S1), s(q, S2), S1-S2 == undefined-undefined")]
    [InlineData("s(win(a), A), s(win(c), C), s(win(d), D), [A,C,D] == [undefined,true,false]")]
    [InlineData("findall(X, good(X), L), L == [1,3]")]
    [InlineData("s(k1, S), S == undefined")]
    [InlineData("r(s(h1, _), R), R == permission_error(cut, incomplete_table, h2/0)")]
    [InlineData("assertz(edge(d, e)), findall(Y, path(a,Y), L), msort(L, S), S == [a,b,c,d,e]")]
    [InlineData("findall(X, dt(X), L), msort(L, S), S == [1,2,4,8,16]")]
    [InlineData("assertz(dt(3)), findall(X, dt(X), L), msort(L, S), S == [1,2,3,4,6,8,12,16], retract(dt(3))")]
    public void TheAnswerIsTheSameOnTheTier(string goal)
    {
        var (engine, members) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 3; round++)
            Assert.True(engine.Query(goal + ".").Success, $"{goal}, round {round}");
        Assert.NotEmpty(members);
    }
}
