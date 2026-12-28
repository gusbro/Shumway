using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// An attributed variable stays one variable where compiled code stores it in
/// a term: its cell exists at its home only, and a copy of it elsewhere would be
/// a second variable with no constraint.
/// </summary>
public sealed class AttributedVariableInATermTests
{
    private const string Corpus = @"
        :- use_module(library(coroutining)).
        :- use_module(library(clpfd)).
        bar(_). bar(_).
        pair(X, Y, X-Y).
        swap(X, Y, Y-X).
        cons(X, T, [X|T]).
        open(X, [X|T]) :- bar(T).
        deep(X, Y, f(g(X), [Y|_], X)).
        same(X, X).
        ap(A, B, C) :- append(A, B, C).
        so(L, S) :- sort(L, S).
        un(T, L) :- T =.. L.
        fa(X, L) :- findall(X, true, L).
        run(G) :- call(G).
        woke(V, S, R) :- ( var(V) -> R = unbound(S) ; R = V ).
        warm(0) :- !.
        warm(N) :- run(pair(a, 1, _)), run(swap(a, 1, _)), run(cons(a, [], _)), run(open(a, _)),
            run(deep(a, b, _)), run(same(a, _)), N1 is N - 1, warm(N1).
        domain(R) :- X in 1..3, G = pair(X, 1, P), call(G), P = A-_, ( A = 7 -> R = accepted ; R = refused ).
        dom_swap(R) :- G = swap(1, X, P), X in 1..3, run(G), P = A-_, ( A = 7 -> R = accepted ; R = refused ).
        dom_first(R) :- G = pair(X, 1, P), X in 1..3, run(G), P = A-_, ( A = 7 -> R = accepted ; R = refused ).
        dom_cons(R) :- G = cons(X, [], L), X in 1..3, run(G), L = [A|_], ( A = 7 -> R = accepted ; R = refused ).
        dom_tail(R) :- G = cons(1, X, L), freeze(X, true), run(G), term_variables(L-X, Vs), length(Vs, R).
        wakes(R) :- G = open(X, L), freeze(X, Z = X), run(G), L = [Y|_], Y = 1, R = X-Z.
        wakes_deep(R) :- G = deep(X, Y, T), freeze(X, true), freeze(Y, true), run(G), term_variables(T-X-Y, Vs), length(Vs, R).
        named(R) :- G = pair(X, 1, P), put_attr(X, k, 7), run(G), P = A-_, get_attr(A, k, R).
        sums(R) :- length(L, 2), L ins 0..9, ap(L, [X], All), X in 0..9, sum(All, #=, 27), R = All.
        labels(R) :- length(L, 2), L ins 1..2, ap(L, [3], All), all_different(All), label(L), R = L-All.
        dif_all(R) :- L = [V, b], dif(V, a), ap(L, [z], S), ( copy_term([a, b, z], S) -> R = accepted ; R = refused ).
        appended(R) :- L = [V, b], freeze(V, true), ap(L, [z], S), copy_term([1, b, z], S), woke(V, S, R).
        tail(R) :- G = ap([a], T, L), freeze(T, true), call(G), term_variables(L-T, Vs), length(Vs, R).
        fresh(R) :- length(L, 2), each_frozen(L), ap(L, [z], S), term_variables(S-L, Vs), length(Vs, R).
        order(R) :- L = [V, b], put_attr(V, k, 7), ap(L, [z], S), compare(R, S, [V, b, z]).
        sorted(R) :- freeze(V, true), so([2, V, 1], S), copy_term([9, 1, 2], S), woke(V, S, R).
        sorted_attr(R) :- put_attr(V, k, 7), so([2, V, 1], S), S = [X|_], put_attr(X, k, 8), get_attr(V, k, R).
        sorted_vars(R) :- put_attr(V, k, 7), so([2, V, 1], S), term_variables(S-V, Vs), length(Vs, R).
        listed(R) :- T = f(V, b), put_attr(V, k, 7), un(T, L), term_variables(L-V, Vs), length(Vs, R).
        each_frozen([]).
        each_frozen([V|Vs]) :- freeze(V, true), each_frozen(Vs).
        ";

    private static readonly (string Goal, string Answer)[] Goals =
    {
        ("domain", "refused"),
        ("dom_swap", "refused"),
        ("dom_first", "refused"),
        ("dom_cons", "refused"),
        ("dom_tail", "1"),
        ("wakes", "1-1"),
        ("wakes_deep", "3"),
        ("named", "7"),
        ("sums", "[9,9,9]"),
        ("labels", "[1,2]-[1,2,3]"),
        ("dif_all", "refused"),
        ("appended", "1"),
        ("tail", "1"),
        ("fresh", "2"),
        ("order", "="),
        ("sorted", "9"),
        ("sorted_attr", "8"),
        ("sorted_vars", "1"),
        ("listed", "1"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsTheSameVariable(bool compiled)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        engine.ConsultString(Corpus);
        Assert.True(engine.Query("warm(20).").Success);
        for (int round = 0; round < 3; round++)
            foreach (var (goal, answer) in Goals)
                Assert.Equal((goal, answer), (goal, Answer(engine, goal)));
    }

    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query("run(" + goal + "(R)), with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return answer.Bindings["A"].ToString()!.Trim('\'');
    }
}
