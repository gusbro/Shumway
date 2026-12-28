using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// A clause that starts with <c>==/2</c> or <c>\\==/2</c> between two of its
/// variables compares them after the goals its head woke, compiled as
/// interpreted.
/// </summary>
public sealed class IdentityAfterAWakeTests
{
    private const string Corpus = @"
        :- use_module(library(coroutining)).
        nop(_).
        eq(f(1), X, Z) :- X == Z, nop(X), nop(Z).
        ne(f(1), X, Z) :- X \== Z, nop(X), nop(Z).
        guard(f(1), X, Z, R) :- X == Z, !, nop(X), nop(Z), R = same(X).
        guard(_, X, Z, R) :- nop(X), nop(Z), R = other.
        twice(f(1), X, Y, Z) :- X == Z, X \== Y, nop(X), nop(Y), nop(Z).
        later(F, X, Z) :- nop(F), F = f(1), X == Z, nop(X), nop(Z).
        t_eq(R) :- freeze(F, X = Z), ( eq(F, X, Z) -> R = yes ; R = no ).
        t_ne(R) :- freeze(F, X = Z), ( ne(F, X, Z) -> R = yes ; R = no ).
        t_guard(R) :- freeze(F, (X = Z, X = 1)), guard(F, X, Z, R).
        t_twice(R) :- freeze(F, (X = Z, Y = 2)), ( twice(F, X, Y, Z) -> R = yes ; R = no ).
        t_later(R) :- freeze(F, X = Z), ( later(F, X, Z) -> R = yes ; R = no ).
        t_fails(R) :- freeze(F, fail), ( ne(F, a, b) -> R = yes ; R = no ).
        t_throws(R) :- freeze(F, throw(woken)), catch((ne(F, a, b), R = yes), E, R = E).
        t_twoways(R) :- freeze(F, (X = Z ; X = 1)), findall(X-Z, (freeze(F, true), eq(F, X, Z)), L), length(L, R).
        t_retries(R) :- freeze(F, member(X, [1, 2, 3])), findall(X, ne(F, X, 2), R).
        t_idle(R) :- findall(X-Z, (member(X, [a, b]), member(Z, [a, b]), eq(f(1), X, Z)), R).
        warm(0) :- !.
        warm(N) :- eq(f(1), a, a), \+ ne(f(1), b, b), guard(f(1), a, b, _), twice(f(1), a, b, a),
            later(_, a, a), N1 is N - 1, warm(N1).
        ";

    private static readonly (string Goal, string Answer)[] Goals =
    {
        ("t_eq", "yes"), ("t_ne", "no"), ("t_guard", "same(1)"), ("t_twice", "yes"), ("t_later", "yes"),
        ("t_fails", "no"), ("t_throws", "woken"), ("t_twoways", "1"), ("t_retries", "[1,3]"), ("t_idle", "[a-a,b-b]"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeesWhatTheWokenGoalsBound(bool compiled)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        engine.ConsultString(Corpus);
        for (int round = 0; round < 4; round++)
        {
            Assert.True(engine.Query("warm(20).").Success);
            foreach (var (goal, expected) in Goals)
            {
                var answer = engine.Query(goal + "(R), with_output_to(atom(A), writeq(R)).");
                Assert.True(answer.Success, goal);
                Assert.Equal((goal, expected), (goal, answer.Bindings["A"].ToString()!.Trim('\'')));
            }
        }
    }
}
