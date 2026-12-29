using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A goal delayed on a variable runs in the middle of the clause that
/// binds it. When it changes the predicate that clause belongs to, the compiled
/// code of the predicate is retired, and the clause still goes on in it.</summary>
public sealed class RetiredUnderNestedRunTests
{
    [Theory]
    [InlineData("asserta(p(5, 5))", "p(2, _) :- !, m(_), fail.", "p(X, Y)", "0-b")]
    [InlineData("assertz(p(5, 5))", "p(2, _) :- !, m(_), fail.", "p(X, Y)", "0-b")]
    [InlineData("retract(p(0, _))", "p(2, _) :- !, m(_), fail.", "p(X, Y)", "0-b")]
    [InlineData("asserta(p(5, 5))", "p(2, _) :- !, m(_), m(_), fail.", "p(X, Y)", "0-b")]
    [InlineData("asserta(p(5, 5))", "p(X, _) :- X = 2, !, m(_), fail.", "p(X, Y)", "0-b")]
    [InlineData("asserta(p(5, 5))", "p(2, Y) :- !, m(Y), n(Y).", "p(X, Y)", "0-b 2-b")]
    [InlineData("asserta(p(5, 5))", "p(2, Y) :- ( m(Y) -> n(b) ; true ), m(Y).", "p(X, Y)", "0-b 2-a")]
    [InlineData("asserta(p(5, 5))", "p(2, Y) :- !, m(Y).", "p(X, Y)", "0-b 2-a 2-b")]
    public void TheClauseGoesOn(string delayed, string last, string goal, string expected)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var w = new StringWriter();
            var e = new PrologEngine { Out = w };
            e.IlPromotion.Threshold = threshold;
            e.ConsultString($$"""
                :- use_module(library(coroutining)).
                :- dynamic(p/2).
                p(0, b).
                {{last}}
                m(a). m(b).
                n(b).
                warm(0) :- !.
                warm(N) :- ( p(q, _), fail ; true ), N1 is N - 1, warm(N1).
                t :- freeze(X, ({{delayed}})), ( {{goal}}, write(X-Y), write(' '), fail ; true ).
                """);
            for (int round = 0; round < 3; round++)
            {
                Assert.True(e.Query("retractall(p(5, 5)), ( p(0, _) -> true ; asserta(p(0, b)) ).").Success);
                Assert.True(e.Query("warm(300).").Success);
                e.IlPromotion.WaitForPendingPromotions(60_000);
                w.GetStringBuilder().Clear();
                Assert.True(e.Query("t.").Success);
                Assert.Equal(expected, w.ToString().Trim());
            }
        }
    }
}
